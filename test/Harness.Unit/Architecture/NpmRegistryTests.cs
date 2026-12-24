using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The npm registry client (TASK-0287): .npmrc precedence, variables, scoped registries, every credential form and
/// npm's URL walk-up; that a credential and a package name only go where they belong, redirects included; the cache
/// with its TTL, a registry without advisories, and the doctor check. Every request goes to a fake handler.
/// </summary>
public sealed class NpmRegistryTests : IDisposable
{
    private const string Secret = "s3cr3t-token-value";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-npm-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _registry = new();
    private readonly HttpClient _http;
    private DateTimeOffset _now = new(2026, 12, 23, 8, 0, 0, TimeSpan.Zero);

    public NpmRegistryTests()
    {
        Directory.CreateDirectory(_root);
        _http = new(_registry, false);
    }

    public void Dispose()
    {
        _http.Dispose();
        _registry.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Dictionary<string, string> Environment(params (string Name, string Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);

    private NpmMetadata Metadata(Func<NpmCredential, HttpClient>? certificates = null) =>
        new(new NpmMetadataCache(Path.Combine(_root, "cache", "npm")), _http, () => _now, certificates);

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Document(
        string name,
        string latest,
        params (string Version, string? Deprecated)[] versions
    ) =>
        "{\"name\":\""
        + name
        + "\",\"dist-tags\":{\"latest\":\""
        + latest
        + "\",\"next\":\"9.0.0-rc.1\"},\"modified\":\"2026-12-01T00:00:00Z\",\"versions\":{"
        + string.Join(
            ",",
            versions.Select(version =>
                "\""
                + version.Version
                + "\":{\"name\":\""
                + name
                + "\",\"version\":\""
                + version.Version
                + "\",\"dependencies\":{\"x\":\"^1.0.0\"},\"dist\":{\"tarball\":\"https://t/x.tgz\"}"
                + (version.Deprecated is null ? "" : ",\"deprecated\":\"" + version.Deprecated + "\"")
                + "}"
            )
        )
        + "}}";

    [Fact]
    public void SettingsTakeTheEnvironmentThenTheProjectThenTheUserThenTheGlobalFile()
    {
        Write("app/package.json", "{}");
        Write("app/.npmrc", "registry=https://project.test/\n@a:registry=https://project-a.test/\n");
        var user = Write(
            "home/.npmrc",
            "registry=https://user.test/\n@a:registry=https://user-a.test/\n@b:registry=https://user-b.test/\n"
        );
        var global = Write(
            "global/npmrc",
            "registry=https://global.test/\n@b:registry=https://global-b.test/\n@c:registry=https://global-c.test/"
        );

        var settings = NpmSettings.Load(
            Path.Combine(_root, "app", "src"),
            user,
            global,
            Environment(("npm_config_@c:registry", "https://env-c.test"))
        );

        settings.Registry.Location.Should().Be("https://project.test/");
        settings.RegistryFor("@a/x").Location.Should().Be("https://project-a.test/");
        settings.RegistryFor("@b/x").Location.Should().Be("https://user-b.test/");
        settings.RegistryFor("@c/x").Location.Should().Be("https://env-c.test/");
        settings.RegistryFor("@d/x").Location.Should().Be("https://project.test/");
        settings.RegistryFor("plain").Location.Should().Be("https://project.test/");
        settings.Files.Should().Equal(Path.Combine(_root, "app", ".npmrc"), user, global);

        var environment = NpmSettings.Load(
            Path.Combine(_root, "app"),
            user,
            global,
            Environment(("NPM_CONFIG_REGISTRY", "https://env.test/"))
        );
        environment.Registry.Location.Should().Be("https://env.test/");
        environment.Registry.Origin.Should().Contain("NPM_CONFIG_REGISTRY");

        NpmSettings.Load(_root, "", "", Environment()).Registry.Location.Should().Be(NpmSettings.DefaultRegistry);
    }

    [Fact]
    public void VariablesAreExpandedInKeysAndValuesAsNpmDoes()
    {
        var settings = NpmSettings.Parse(
            """
            ; a comment
            # another
            registry = "https://${HOST}/npm/"
            @opt:registry=https://opt.test/${MISSING?}
            //${HOST}/npm/:_authToken=${TOKEN}
            //literal.test/:_authToken=\${TOKEN}
            //unset.test/:_authToken=${UNSET}
            [section]
            registry=https://ignored.test/
            """,
            Environment(("HOST", "reg.test"), ("TOKEN", Secret))
        );

        settings.Registry.Location.Should().Be("https://reg.test/npm/");
        settings.RegistryFor("@opt/x").Location.Should().Be("https://opt.test/");
        settings.CredentialFor(new Uri("https://reg.test/npm/left-pad"))!.Kind.Should().Be("token");
        settings.CredentialFor(new Uri("https://literal.test/x"))!.Problem.Should().BeEmpty();
        var unset = settings.CredentialFor(new Uri("https://unset.test/x"))!;
        unset.Problem.Should().Contain("UNSET").And.Contain("not set");
        settings.Errors.Should().ContainSingle(error => error.Contains("UNSET", StringComparison.Ordinal));
        settings.Errors.Should().NotContain(error => error.Contains("MISSING", StringComparison.Ordinal));
        string.Join("\n", settings.Errors).Should().NotContain(Secret);
        settings.CredentialFor(new Uri("https://reg.test/npm/x"))!.ToString().Should().NotContain(Secret);
    }

    [Fact]
    public async Task EveryCredentialFormIsSentToItsOwnHostAlone()
    {
        var password = Convert.ToBase64String(Encoding.UTF8.GetBytes("pa:ss"));
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("bob:" + Secret));
        var settings = NpmSettings.Parse(
            $"""
            registry=https://token.test/
            @basic:registry=https://basic.test/
            @user:registry=https://user.test/
            @open:registry=https://open.test/
            //token.test/:_authToken={Secret}
            //basic.test/:_auth={auth}
            //user.test/:username=alice
            //user.test/:_password={password}
            """,
            Environment()
        );
        foreach (var name in new[] { "left-pad", "@basic/x", "@user/x", "@open/x" })
        {
            _registry.Answer(
                NpmRegistry.PackageLocation(settings.RegistryFor(name).Location, name),
                Document(name, "1.0.0", ("1.0.0", null))
            );
        }

        var lookup = await Metadata()
            .LookupAsync(
                settings,
                [("left-pad", "1.0.0"), ("@basic/x", "1.0.0"), ("@user/x", "1.0.0"), ("@open/x", "1.0.0")],
                PackageLookupMode.Network,
                Token
            );

        lookup.Packages.Should().HaveCount(4);
        _registry.AuthorizationOf("https://token.test/left-pad").Should().Be("Bearer " + Secret);
        _registry.AuthorizationOf("https://basic.test/@basic%2Fx").Should().Be("Basic " + auth);
        _registry
            .AuthorizationOf("https://user.test/@user%2Fx")
            .Should()
            .Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("alice:pa:ss")));
        _registry.AuthorizationOf("https://open.test/@open%2Fx").Should().BeEmpty();
        _registry
            .Requests.Where(request => !request.Url.StartsWith("https://token.test/", StringComparison.Ordinal))
            .Should()
            .OnlyContain(request => !request.Authorization.Contains(Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AClientCertificateIsPresentedOnlyToItsHost()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=harness-test",
            key,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1
        );
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        var certFile = Write("certs/client.pem", certificate.ExportCertificatePem());
        var keyFile = Write("certs/client.key", key.ExportPkcs8PrivateKeyPem());
        var settings = NpmSettings.Parse(
            $"""
            registry=https://mtls.test/
            @other:registry=https://other.test/
            //mtls.test/:certfile={certFile}
            //mtls.test/:keyfile={keyFile}
            """,
            Environment()
        );
        _registry.Answer("https://mtls.test/left-pad", Document("left-pad", "1.0.0", ("1.0.0", null)));
        _registry.Answer("https://other.test/@other%2Fx", Document("@other/x", "1.0.0", ("1.0.0", null)));
        List<NpmCredential> presented = [];

        await Metadata(credential =>
            {
                presented.Add(credential);
                return _http;
            })
            .LookupAsync(settings, [("left-pad", "1.0.0"), ("@other/x", "1.0.0")], PackageLookupMode.Network, Token);

        presented.Should().NotBeEmpty().And.OnlyContain(credential => credential.Scope == "//mtls.test/");
        presented[0].CertificateFile.Should().Be(Path.GetFullPath(certFile));
        presented[0].KeyFile.Should().Be(Path.GetFullPath(keyFile));
        presented[0].ToString().Should().NotContain("PRIVATE");
    }

    [Fact]
    public void TheCredentialIsFoundByWalkingUpTheRequestPath()
    {
        var settings = NpmSettings.Parse(
            """
            //reg.test/:_authToken=host
            //reg.test/api/npm/:_authToken=npm
            //reg.test/api/other/:_authToken=other
            //reg.test:8443/:_authToken=port
            """,
            Environment()
        );

        Token(settings, "https://reg.test/api/npm/repo/@s%2Fpkg").Should().Be("npm");
        Token(settings, "https://reg.test/api/npm/pkg").Should().Be("npm");
        Token(settings, "https://reg.test/api/pkg").Should().Be("host");
        Token(settings, "https://REG.test/pkg").Should().Be("host");
        Token(settings, "https://reg.test:8443/pkg").Should().Be("port");
        settings.CredentialFor(new Uri("https://reg.test.evil.test/api/npm/pkg")).Should().BeNull();
        settings.CredentialFor(new Uri("https://evil.test/reg.test/api/npm/pkg")).Should().BeNull();
        NpmSettings.NerfDart(new Uri("https://reg.test/api/npm/pkg?x=1")).Should().Be("//reg.test/api/npm/");

        static string Token(NpmSettings settings, string url) => settings.CredentialFor(new Uri(url))?.Token ?? "";
    }

    [Fact]
    public async Task ARedirectGetsTheCredentialOfItsOwnHostOrNone()
    {
        var settings = NpmSettings.Parse(
            $"""
            registry=https://reg.test/
            //reg.test/:_authToken={Secret}
            """,
            Environment()
        );
        _registry.Redirect("https://reg.test/left-pad", "https://cdn.test/docs/left-pad");
        _registry.Answer("https://cdn.test/docs/left-pad", Document("left-pad", "1.0.0", ("1.0.0", null)));
        _registry.Redirect("https://reg.test/insecure", "http://reg.test/insecure");

        var packument = await Metadata().PackumentAsync(settings, "left-pad", PackageLookupMode.Network, Token);

        packument!.Versions.Should().Equal("1.0.0");
        _registry.AuthorizationOf("https://reg.test/left-pad").Should().Be("Bearer " + Secret);
        _registry.AuthorizationOf("https://cdn.test/docs/left-pad").Should().BeEmpty();

        var insecure = async () =>
            await Metadata().PackumentAsync(settings, "insecure", PackageLookupMode.Network, Token);
        (await insecure.Should().ThrowAsync<PackageSourceException>()).Which.Message.Should().Contain("insecure");
        _registry.Requests.Should().NotContain(request => request.Url.StartsWith("http://", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, "GET")]
    [InlineData(HttpStatusCode.Found, "GET")]
    [InlineData(HttpStatusCode.SeeOther, "GET")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "POST")]
    [InlineData(HttpStatusCode.PermanentRedirect, "POST")]
    public async Task ARedirectedPostKeepsItsMethodAndBodyOnlyWhereTheStatusSaysSo(HttpStatusCode status, string method)
    {
        var settings = NpmSettings.Parse("//reg.test/:_authToken=t", Environment());
        _registry.Redirect("https://reg.test/-/npm/v1/security/advisories/bulk", "/moved", status);
        _registry.Answer("https://reg.test/moved", "{}");
        var versions = new Dictionary<string, IReadOnlyList<string>> { ["a"] = ["1.0.0"] };

        var advisories = await new NpmRegistry(_http).AdvisoriesAsync(
            settings,
            "https://reg.test/",
            versions,
            TestContext.Current.CancellationToken
        );

        advisories.Offered.Should().BeTrue();
        var followed = _registry.Requests.Single(request => request.Url == "https://reg.test/moved");
        followed.Method.Should().Be(method);
        followed.Body.Should().Be(method == "GET" ? "" : NpmRegistry.BulkBody(versions));
        followed.Authorization.Should().Be("Bearer t");
        followed.Accept.Should().Be("application/json");
    }

    [Fact]
    public async Task RedirectsStopAfterFiveAndOnlyGoToHttpOrHttps()
    {
        var settings = NpmSettings.Parse("", Environment());
        for (var hop = 0; hop < 6; hop++)
        {
            _registry.Redirect($"https://reg.test/{hop}/a", $"https://reg.test/{hop + 1}/a");
        }

        _registry.Answer("https://reg.test/6/a", Document("a", "1.0.0", ("1.0.0", null)));
        _registry.Redirect("https://reg.test/ftp/a", "ftp://reg.test/a");
        var registry = new NpmRegistry(_http);
        var token = TestContext.Current.CancellationToken;

        (await registry.PackumentAsync(settings, "https://reg.test/1/", "a", token)).Should().NotBeNull();
        var endless = async () => await registry.PackumentAsync(settings, "https://reg.test/0/", "a", token);
        (await endless.Should().ThrowAsync<PackageSourceException>())
            .Which.Message.Should()
            .Contain("more than 5 redirects");
        var other = async () => await registry.PackumentAsync(settings, "https://reg.test/ftp/", "a", token);
        (await other.Should().ThrowAsync<PackageSourceException>()).Which.Message.Should().Contain("insecure URL");
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "", "(no credential for //reg.test/)")]
    [InlineData(HttpStatusCode.Forbidden, "//reg.test/:_authToken=${GONE}\n//reg.test/:_auth=YTpi", "GONE in")]
    [InlineData(HttpStatusCode.Unauthorized, "//reg.test/:_authToken=t", "401")]
    public async Task ARefusedRequestSaysWhatWasWrongWithItsCredential(
        HttpStatusCode status,
        string npmrc,
        string expected
    )
    {
        var settings = NpmSettings.Parse(npmrc, Environment());
        _registry.Answer("https://reg.test/a", "", status);

        var refused = async () =>
            await new NpmRegistry(_http).PackumentAsync(
                settings,
                "https://reg.test/",
                "a",
                TestContext.Current.CancellationToken
            );

        var error = (await refused.Should().ThrowAsync<PackageSourceException>()).Which;
        error.Kind.Should().Be("unauthorized");
        error.Message.Should().Contain(expected);
        if (npmrc.EndsWith("=t", StringComparison.Ordinal))
        {
            error.Message.Should().NotContain("credential");
        }
        else
        {
            _registry.AuthorizationOf("https://reg.test/a").Should().BeEmpty("a credential with a problem is not sent");
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.NotImplemented)]
    public async Task AnUnofferedEndpointIsAnAnswerForAdvisoriesAlone(HttpStatusCode status)
    {
        var settings = NpmSettings.Parse("", Environment());
        _registry.Answer("https://reg.test/-/npm/v1/security/advisories/bulk", "", status);
        _registry.Answer("https://reg.test/a", "", status);
        _registry.Answer("https://reg.test/b", "", HttpStatusCode.NotFound);
        _registry.Answer("https://reg.test/c", "", HttpStatusCode.Found);
        var registry = new NpmRegistry(_http);
        var token = TestContext.Current.CancellationToken;

        var versions = new Dictionary<string, IReadOnlyList<string>>();
        (await registry.AdvisoriesAsync(settings, "https://reg.test/", versions, token)).Offered.Should().BeFalse();
        (await registry.PackumentAsync(settings, "https://reg.test/", "b", token)).Should().BeNull();
        foreach (var name in new[] { "a", "c" })
        {
            var refused = async () => await registry.PackumentAsync(settings, "https://reg.test/", name, token);
            await refused.Should().ThrowAsync<PackageSourceException>();
        }
    }

    [Theory]
    [InlineData("_authToken= t \n_auth=YTpi\nusername=u", "token", "t", "")]
    [InlineData("_auth=YTpi\nusername=u\n_password=cA==", "basic", "YTpi", "")]
    [InlineData("username=u\n_password=cA==", "basic", "dTpw", "")]
    [InlineData("username=u\n_password=!!", "none", "", "//reg.test/:_password is not base64, as npm expects it")]
    [InlineData("username=u", "none", "", "//reg.test/ has username without _password")]
    [InlineData("_password=cA==", "none", "", "//reg.test/ has _password without username")]
    [InlineData("certfile=a.pem", "none", "", "//reg.test/ has certfile without keyfile")]
    [InlineData("keyfile=a.key", "none", "", "//reg.test/ has keyfile without certfile")]
    [InlineData(
        "certfile=absent.pem\nkeyfile=absent.key",
        "none",
        "",
        "//reg.test/:certfile or keyfile names a file that does not exist"
    )]
    [InlineData(
        "_authToken=${A}\nusername=u\nkeyfile=${B}",
        "none",
        "",
        "A in //reg.test/:_authToken is not set; B in //reg.test/:keyfile is not set; "
            + "//reg.test/ has username without _password"
    )]
    public void ACredentialTakesOneFormAndSaysWhatIsWrongWithIt(string keys, string kind, string value, string problem)
    {
        var npmrc = string.Join('\n', keys.Split('\n').Select(line => "//reg.test/:" + line));

        var credential = NpmSettings.Parse(npmrc, Environment()).CredentialFor(new Uri("https://reg.test/a"))!;

        credential.Kind.Should().Be(kind);
        (credential.Token + credential.Basic).Should().Be(value);
        credential.Problem.Should().Be(problem);
    }

    [Fact]
    public void KeysWithNothingInThemAreNoCredential() =>
        NpmSettings
            .Parse("//reg.test/:_authToken=\n//reg.test/:username=", Environment())
            .CredentialFor(new Uri("https://reg.test/a"))
            .Should()
            .BeNull();

    [Fact]
    public async Task APackageOfAScopedOrReplacedRegistryIsNeverNamedToNpmjs()
    {
        var settings = NpmSettings.Parse(
            """
            registry=https://private.test/npm/
            @corp:registry=https://corp.test/
            """,
            Environment()
        );
        _registry.Answer("https://private.test/npm/left-pad", Document("left-pad", "1.0.0", ("1.0.0", null)));
        _registry.Answer("https://corp.test/@corp%2Fwidget", Document("@corp/widget", "2.0.0", ("2.0.0", null)));
        _registry.Advisories("https://private.test/npm/", "{}");
        _registry.Advisories("https://corp.test/", "{}");

        await Metadata()
            .LookupAsync(
                settings,
                [("left-pad", "1.0.0"), ("@corp/widget", "2.0.0"), ("@other/thing", "1.0.0")],
                PackageLookupMode.Network,
                Token
            );
        await Metadata().SearchAsync(settings, "@corp/wid", 5, PackageLookupMode.Network, Token);

        _registry.Requests.Should().NotBeEmpty();
        _registry
            .Requests.Should()
            .NotContain(request => request.Url.Contains("registry.npmjs.org", StringComparison.Ordinal));
        _registry
            .Requests.Where(request =>
                request.Url.Contains("corp", StringComparison.Ordinal)
                && !request.Url.StartsWith("https://corp.test/", StringComparison.Ordinal)
            )
            .Should()
            .BeEmpty();
        _registry
            .Requests.Where(request => request.Body.Contains("@corp/widget", StringComparison.Ordinal))
            .Should()
            .OnlyContain(request => request.Url.StartsWith("https://corp.test/", StringComparison.Ordinal));
        _registry
            .Requests.Where(request => request.Body.Contains("left-pad", StringComparison.Ordinal))
            .Should()
            .OnlyContain(request => request.Url.StartsWith("https://private.test/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LookupGivesNewerStableVersionsDeprecationsAndAdvisories()
    {
        var settings = NpmSettings.Parse("registry=https://reg.test/", Environment());
        _registry.Answer(
            "https://reg.test/left-pad",
            Document(
                "left-pad",
                "1.3.0",
                ("1.0.0", "use String.prototype.padStart()"),
                ("1.2.0", null),
                ("1.3.0", null),
                ("2.0.0", null),
                ("9.0.0-rc.1", null)
            )
        );
        _registry.Advisories(
            "https://reg.test/",
            """
            {"left-pad":[{"id":1,"url":"https://github.com/advisories/GHSA-lp","title":"Bad padding","severity":"high","vulnerable_versions":"<1.2.0","cwe":[]}]}
            """
        );

        var lookup = await Metadata()
            .LookupAsync(settings, [("left-pad", "1.0.0"), ("left-pad", "^1.0.0")], PackageLookupMode.Network, Token);

        var status = lookup.Packages.Should().ContainSingle().Which.Value;
        status.Key.Should().Be("npm:left-pad@1.0.0");
        status.Ecosystem.Should().BeSameAs(PackageEcosystem.Npm);
        status.Latest.Should().Be("1.3.0", "a version above dist-tags.latest is not what npm installs");
        status.Deprecation.Should().Be("use String.prototype.padStart()");
        status
            .Vulnerabilities.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new PackageVulnerability("high", "https://github.com/advisories/GHSA-lp", "<1.2.0", "1.2.0"));
        _registry.Requests.Single(request => request.Method == "POST").Body.Should().Be("""{"left-pad":["1.0.0"]}""");
        _registry
            .Requests.Single(request => request.Method == "GET")
            .Accept.Should()
            .StartWith("application/vnd.npm.install-v1+json");
        lookup.Problems.Should().BeEmpty();
        lookup.Notes.Should().BeEmpty();
    }

    [Fact]
    public async Task ARegistryWithoutAdvisoriesStillGivesNewerVersionsAndANote()
    {
        var settings = NpmSettings.Parse("registry=https://mirror.test/", Environment());
        _registry.Answer(
            "https://mirror.test/left-pad",
            Document("left-pad", "1.3.0", ("1.0.0", null), ("1.3.0", null))
        );

        var lookup = await Metadata().LookupAsync(settings, [("left-pad", "1.0.0")], PackageLookupMode.Network, Token);

        lookup.Packages["npm:left-pad@1.0.0"].Latest.Should().Be("1.3.0");
        lookup.Packages["npm:left-pad@1.0.0"].Vulnerabilities.Should().BeEmpty();
        lookup.Notes.Should().ContainSingle().Which.Should().Contain("mirror.test").And.Contain("advisories");
        lookup.Problems.Should().BeEmpty();
        _registry
            .Requests.Should()
            .OnlyContain(request => request.Url.StartsWith("https://mirror.test/", StringComparison.Ordinal));

        // the answer is kept: a later lookup does not ask again, and still notes it
        _registry.Requests.Clear();
        (await Metadata().LookupAsync(settings, [("left-pad", "1.0.0")], PackageLookupMode.Network, Token))
            .Notes.Should()
            .ContainSingle();
        _registry.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnswersAreCachedADayAndACacheOnlyLookupUsesThemForAWeek()
    {
        var settings = NpmSettings.Parse("registry=https://reg.test/", Environment());
        _registry.Answer("https://reg.test/@s%2Fpkg", Document("@s/pkg", "2.0.0", ("1.0.0", null), ("2.0.0", null)));
        _registry.Advisories("https://reg.test/", "{}");
        (await Metadata().LookupAsync(settings, [("@s/pkg", "1.0.0")], PackageLookupMode.Network, Token))
            .Packages["npm:@s/pkg@1.0.0"]
            .Latest.Should()
            .Be("2.0.0");
        var asked = _registry.Requests.Count;
        Directory
            .EnumerateFiles(Path.Combine(_root, "cache", "npm"), "*.json", SearchOption.AllDirectories)
            .Should()
            .Contain(file => file.Contains("packuments", StringComparison.Ordinal))
            .And.Contain(file => file.Contains("advisories", StringComparison.Ordinal))
            .And.OnlyContain(file => !File.ReadAllText(file).Contains("tarball", StringComparison.Ordinal));

        _now += TimeSpan.FromHours(23);
        await Metadata().LookupAsync(settings, [("@s/pkg", "1.0.0")], PackageLookupMode.Network, Token);
        _registry.Requests.Should().HaveCount(asked, "answers are fresh for 24 h");

        _now += TimeSpan.FromDays(5);
        _registry.Requests.Clear();
        (await Metadata().LookupAsync(settings, [("@s/pkg", "1.0.0")], PackageLookupMode.CacheOnly, Token))
            .Packages.Should()
            .ContainKey("npm:@s/pkg@1.0.0");
        _registry.Requests.Should().BeEmpty("a cache-only lookup never reads a registry");

        _now += TimeSpan.FromDays(2);
        (await Metadata().LookupAsync(settings, [("@s/pkg", "1.0.0")], PackageLookupMode.CacheOnly, Token))
            .Packages.Should()
            .BeEmpty("answers older than a week are not used");

        await Metadata().LookupAsync(settings, [("@s/pkg", "1.0.0")], PackageLookupMode.Network, Token);
        _registry.Requests.Should().Contain(request => request.Url == "https://reg.test/@s%2Fpkg");
    }

    [Fact]
    public async Task AnUnreachableRegistryIsOneProblem()
    {
        var settings = NpmSettings.Parse("registry=https://down.test/", Environment());
        _registry.Fail("https://down.test/a");
        _registry.Fail("https://down.test/b");

        var lookup = await Metadata()
            .LookupAsync(settings, [("a", "1.0.0"), ("b", "1.0.0")], PackageLookupMode.Network, Token);

        lookup.Packages.Should().BeEmpty();
        lookup.Problems.Should().ContainSingle().Which.Kind.Should().Be("unreachable");
    }

    [Fact]
    public async Task ThePackageDocumentIsReadAsAStreamAcrossBufferBoundaries()
    {
        var versions = Enumerable
            .Range(0, 4000)
            .Select(index => ($"1.{index}.0", index % 1000 is 7 ? "old " + new string('x', 70_000) : null))
            .ToArray();
        var json = Encoding.UTF8.GetBytes(Document("big", "1.3999.0", versions));
        await using var stream = new TrickleStream(json, 7_919);

        var packument = await NpmRegistry.ParsePackumentAsync(stream, Token);

        packument.Name.Should().Be("big");
        packument.Versions.Should().HaveCount(4000);
        packument.Latest.Should().Be("1.3999.0");
        packument.Tags.Should().ContainKey("next");
        packument.Deprecations.Should().HaveCount(4).And.ContainKey("1.7.0");
        packument.Deprecations["1.7.0"].Should().HaveLength(70_004);
    }

    [Fact]
    public async Task SearchAndManifestAreReadFromTheRegistryThatServesThem()
    {
        var settings = NpmSettings.Parse("registry=https://reg.test/\n@s:registry=https://scoped.test/", Environment());
        _registry.Answer(
            "https://reg.test/-/v1/search?text=left%20pad&size=2",
            """{"objects":[{"package":{"name":"left-pad","version":"1.3.0","description":"pads","date":"2018-04-09T00:00:00Z"}}],"total":1}"""
        );
        _registry.Answer(
            "https://scoped.test/@s%2Fpkg/1.0.0",
            """{"name":"@s/pkg","version":"1.0.0","description":"d","license":{"type":"MIT"},"deprecated":"gone","dependencies":{"a":"^1"}}"""
        );

        var hits = await Metadata().SearchAsync(settings, "left pad", 2, PackageLookupMode.Network, Token);
        var manifest = await Metadata().ManifestAsync(settings, "@s/pkg", "1.0.0", PackageLookupMode.Network, Token);

        hits.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new NpmSearchHit("left-pad", "1.3.0", "pads", "2018-04-09T00:00:00Z"));
        manifest!.License.Should().Be("MIT");
        manifest.Deprecated.Should().Be("gone");
        manifest.Dependencies.Should().ContainKey("a");

        _registry.Requests.Clear();
        (await Metadata().SearchAsync(settings, "left pad", 2, PackageLookupMode.CacheOnly, Token))
            .Should()
            .HaveCount(1);
        (await Metadata().ManifestAsync(settings, "@s/pkg", "1.0.0", PackageLookupMode.CacheOnly, Token))!
            .Version.Should()
            .Be("1.0.0");
        _registry.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task DoctorReportsAnUnreadableRegistryWithTheFixAndNoCredential()
    {
        var project = Path.Combine(_root, "repo");
        Write("repo/package.json", """{"workspaces":["packages/*"]}""");
        Write("repo/packages/web/package.json", "{}");
        Write("repo/node_modules/dep/package.json", "{}");
        Write(
            "repo/.npmrc",
            $$"""
            registry=https://private.test/
            @corp:registry=https://corp.test/
            //private.test/:_authToken={{Secret}}
            //corp.test/:_authToken=${CORP_TOKEN}
            """
        );
        _registry.Answer("https://private.test/-/ping", "{}", HttpStatusCode.Unauthorized);
        _registry.Answer("https://corp.test/-/ping", "{}");
        _registry.Answer("https://corp.test/-/npm/v1/security/advisories/bulk", "", HttpStatusCode.NotFound);
        var global = Path.Combine(_root, "global", "config.toml");

        var check = await NpmRegistriesCheck.CheckAsync(project, global, "", "", _http, Token, Environment());

        check!.Name.Should().Be("npm-registries");
        check.Level.Should().Be("warn");
        check.Detail.Should().Contain("https://private.test/ (registry): unauthorized");
        check.Detail.Should().Contain("CORP_TOKEN").And.Contain("no vulnerabilities from https://corp.test/");
        check.Fix.Should().Contain("_authToken=${NPM_TOKEN}").And.Contain("npm login --registry=https://private.test/");
        (check.Detail + check.Fix).Should().NotContain(Secret);
        _registry.Requests.Should().OnlyContain(request => request.Body == "" || request.Body == "{}");
        _registry
            .Requests.Where(request => request.Url.EndsWith("/-/ping", StringComparison.Ordinal))
            .Should()
            .HaveCount(2);

        Write("repo/.harness/config.toml", "[architecture.packages]\nenabled = false\n");
        _registry.Requests.Clear();
        (await NpmRegistriesCheck.CheckAsync(project, global, "", "", _http, Token, Environment())).Should().BeNull();
        _registry.Requests.Should().BeEmpty();
    }

    /// <summary>A stream that hands out at most a few bytes per read.</summary>
    private sealed class TrickleStream(byte[] data, int most) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, most)], cancellationToken);
    }

    private sealed record Seen(string Method, string Url, string Authorization, string Accept, string Body);

    /// <summary>Answers bodies by URL (404 otherwise), redirects and failures; records every request.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body, string? Location)> _answers = new(
            StringComparer.Ordinal
        );
        private readonly HashSet<string> _failing = new(StringComparer.Ordinal);

        public List<Seen> Requests { get; } = [];

        public void Answer(string url, string body, HttpStatusCode status = HttpStatusCode.OK) =>
            _answers[url] = (status, body, null);

        public void Advisories(string registry, string body) =>
            Answer(registry + "-/npm/v1/security/advisories/bulk", body);

        public void Redirect(string url, string location, HttpStatusCode status = HttpStatusCode.Found) =>
            _answers[url] = (status, "", location);

        public void Fail(string url) => _failing.Add(url);

        public string AuthorizationOf(string url)
        {
            lock (Requests)
            {
                return Requests.First(request => request.Url == url).Authorization;
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.OriginalString;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(
                    new(
                        request.Method.Method,
                        url,
                        request.Headers.Authorization?.ToString() ?? "",
                        request.Headers.Accept.ToString(),
                        body
                    )
                );
            }

            if (_failing.Contains(url))
            {
                throw new HttpRequestException("No such host is known.");
            }

            var (status, text, location) = _answers.TryGetValue(url, out var answer)
                ? answer
                : (HttpStatusCode.NotFound, "", null);
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(text, Encoding.UTF8, "application/json"),
            };
            if (location is not null)
            {
                response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            }

            return response;
        }
    }
}
