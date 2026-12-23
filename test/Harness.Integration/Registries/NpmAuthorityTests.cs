using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>
/// The CAs of ca and cafile in .npmrc (TASK-0293), against HTTPS servers on the loopback address: they make a
/// registry with a private CA readable, for npm and for the registry they are named for alone, and take no other
/// check away. Every certificate is made in memory for the test, no trust store is changed, and only .npmrc files of
/// the test's own folder are read.
/// </summary>
public sealed class NpmAuthorityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-ca-" + Guid.NewGuid().ToString("N"));
    private readonly TestAuthority _authority = new();
    private int _caches;

    public NpmAuthorityTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _authority.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Origin => Path.Combine(_root, ".npmrc");

    /// <summary>Metadata over harness's own clients, with an empty cache each time.</summary>
    private NpmMetadata Metadata(HttpClient? http = null) =>
        NpmMetadata.For(Path.Combine(_root, "global" + ++_caches, "config.toml"), http);

    private NpmSettings Settings(params string[] lines)
    {
        File.WriteAllText(Path.Combine(_root, "package.json"), "{}");
        File.WriteAllLines(Origin, lines);
        return NpmSettings.Load(_root, "", "", new Dictionary<string, string>());
    }

    private string Write(string name, params string[] pems)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, string.Join('\n', pems));
        return path;
    }

    private static string Quoted(string pem) => "\"" + pem.ReplaceLineEndings("\\n") + "\"";

    private static string Scoped(TlsPackageServer server) => $"//127.0.0.1:{server.Port}/:cafile";

    private async Task<PackageSourceProblem> ProblemAsync(NpmSettings settings, string package = "left-pad")
    {
        var lookup = await Metadata().LookupAsync(settings, [(package, "1.0.0")], PackageLookupMode.Network, Token);
        lookup.Packages.Should().BeEmpty();
        return lookup.Problems.Should().ContainSingle().Subject;
    }

    private async Task ReadsAsync(NpmSettings settings)
    {
        var lookup = await Metadata().LookupAsync(settings, [("left-pad", "1.0.0")], PackageLookupMode.Network, Token);
        lookup.Problems.Should().BeEmpty();
        var status = lookup.Packages.Values.Should().ContainSingle().Subject;
        status.Latest.Should().Be("1.3.0");
        status.Vulnerabilities.Should().ContainSingle().Which.Severity.Should().Be("high");

        var hits = await Metadata().SearchAsync(settings, "pad", 5, PackageLookupMode.Network, Token);
        hits.Should().ContainSingle().Which.Name.Should().Be("left-pad");
    }

    [Theory]
    [InlineData("ca")]
    [InlineData("ca unquoted")]
    [InlineData("ca[]")]
    [InlineData("cafile")]
    [InlineData("cafile of several")]
    [InlineData("scoped cafile")]
    public async Task ARegistryWithAPrivateCaIsReadOnceItsCaIsNamed(string setting)
    {
        await using var server = new TlsPackageServer(authority: _authority);
        using var other = new TestAuthority("Another CA");
        var registry = "registry=" + server.Url;
        string[] named = setting switch
        {
            "ca" => ["ca=" + Quoted(_authority.Pem)],
            "ca unquoted" => ["ca=" + _authority.Pem.ReplaceLineEndings("\\n")],
            "ca[]" => ["ca[]=" + Quoted(other.Pem), "ca[]=" + Quoted(_authority.Pem)],
            "cafile" => ["cafile=" + Write("ca.pem", _authority.Pem)],
            "cafile of several" => ["cafile=" + Write("ca.pem", "# corporate CAs", other.Pem, _authority.Pem)],
            _ => [Scoped(server) + "=" + Write("ca.pem", _authority.Pem)],
        };

        var settings = Settings([registry, .. named]);
        settings.Errors.Should().BeEmpty();
        await ReadsAsync(settings);

        // the same process and server without the setting: no connection or TLS session of before is used
        var served = server.Requests;
        var problem = await ProblemAsync(Settings(registry));
        problem.Reason.Should().Contain("the certificate's issuer is not trusted").And.NotContain("nor among");
        problem.Fix.Should().Contain("trust store").And.Contain("cafile=<ca.pem>").And.Contain(Scoped(server));
        await FluentActions
            .Awaiting(() => Metadata().SearchAsync(Settings(registry), "pad", 5, PackageLookupMode.Network, Token))
            .Should()
            .ThrowAsync<PackageSourceException>();
        server.Requests.Should().Be(served);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateForAnotherHostIsStillRefused(bool strictSslOff)
    {
        await using var server = new TlsPackageServer(name: "packages.other.test", authority: _authority);
        var problem = await ProblemAsync(Settings(Lines(server, strictSslOff)));

        problem.Kind.Should().Be("tls");
        problem.Reason.Should().Be("TLS failed, the certificate is for packages.other.test, not for 127.0.0.1");
        server.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExpiredCertificateIsStillRefused(bool strictSslOff)
    {
        await using var server = new TlsPackageServer(expired: true, authority: _authority);
        var problem = await ProblemAsync(Settings(Lines(server, strictSslOff)));

        problem.Reason.Should().StartWith("TLS failed, the certificate of 127.0.0.1 expired on ");
        problem.Reason.Should().NotContain("not trusted");
        server.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateOfAnotherCaIsStillRefusedEvenUnderTheSameName(bool strictSslOff)
    {
        using var impostor = new TestAuthority();
        impostor.Certificate.Subject.Should().Be(_authority.Certificate.Subject);
        await using var server = new TlsPackageServer(authority: impostor);
        var problem = await ProblemAsync(Settings(Lines(server, strictSslOff)));

        problem.Kind.Should().Be("tls");
        problem
            .Reason.Should()
            .EndWith("which is not in this computer's trust store, nor among the CAs the npm configuration names");
        problem.Fix.Should().Contain("trust store").And.Contain("add it to the PEM file that cafile names");
        server.Requests.Should().Be(0);
    }

    [Fact]
    public async Task StrictSslOffDoesNotSwitchValidationOff()
    {
        await using var server = new TlsPackageServer(authority: _authority);

        (await ProblemAsync(Settings("registry=" + server.Url, "strict-ssl=false"))).Kind.Should().Be("tls");
        server.Requests.Should().Be(0);
    }

    private string[] Lines(TlsPackageServer server, bool strictSslOff) =>
        [
            "registry=" + server.Url,
            "cafile=" + Write("ca.pem", _authority.Pem),
            .. strictSslOff ? new[] { "strict-ssl=false" } : [],
        ];

    /// <summary>
    /// A public registry without the internet: the platform's own validation is given the public CA as its trust
    /// store, through the handler harness configures, so the callback sees exactly what a CA of the system's store
    /// gives. The npm configuration names another CA, whose registry the same client reads as well.
    /// </summary>
    [Fact]
    public async Task ARegistryThePlatformTrustsIsStillReadWhileACaIsNamed()
    {
        await using var trusted = new TlsPackageServer();
        await using var named = new TlsPackageServer(authority: _authority);
        await using var neither = new TlsPackageServer();
        var settings = Settings("registry=" + trusted.Url, "cafile=" + Write("ca.pem", _authority.Pem));
        using var handler = trusted.Trusting();
        using var http = NpmRegistry.Create(handler, settings.AuthoritiesFor(new Uri(trusted.Url)));

        (await http.GetStringAsync(new Uri(trusted.Url + "left-pad"), Token)).Should().Contain("1.3.0");
        (await http.GetStringAsync(new Uri(named.Url + "left-pad"), Token)).Should().Contain("1.3.0");
        await FluentActions
            .Awaiting(() => http.GetStringAsync(new Uri(neither.Url + "left-pad"), Token))
            .Should()
            .ThrowAsync<HttpRequestException>();
        neither.Requests.Should().Be(0);
    }

    [Fact]
    public async Task AScopedCafileCountsForItsRegistryAloneRedirectsIncluded()
    {
        // both registries have the same CA, named for the first alone
        await using var second = new TlsPackageServer(authority: _authority);
        await using var redirecting = new TlsPackageServer(authority: _authority, redirect: second.Url);
        await using var first = new TlsPackageServer(authority: _authority);
        var file = Write("ca.pem", _authority.Pem);
        var settings = Settings(
            "registry=" + first.Url,
            "@second:registry=" + second.Url,
            "@moved:registry=" + redirecting.Url,
            Scoped(first) + "=" + file,
            Scoped(redirecting) + "=" + file
        );

        await ReadsAsync(settings);
        (await ProblemAsync(settings, "@second/x")).Reason.Should().Contain("issuer is not trusted");
        (await ProblemAsync(settings, "@moved/x")).Reason.Should().Contain("issuer is not trusted");
        redirecting.Requests.Should().BePositive("the redirect itself came over a trusted connection");
        second.Requests.Should().Be(0);

        // a redirect to a registry with a cafile of its own is followed
        var both = Settings(
            "registry=" + redirecting.Url,
            Scoped(redirecting) + "=" + file,
            Scoped(second) + "=" + file
        );
        await ReadsAsync(both);
    }

    [Fact]
    public async Task AScopedCafileCountsBelowItsPathAlone()
    {
        await using var server = new TlsPackageServer(authority: _authority);
        var scoped = $"//127.0.0.1:{server.Port}/npm/:cafile=" + Write("ca.pem", _authority.Pem);

        var inside = await Metadata()
            .PackumentAsync(
                Settings($"registry={server.Url}npm/", scoped),
                "left-pad",
                PackageLookupMode.Network,
                Token
            );
        inside!.Versions.Should().Contain("1.3.0");

        (await ProblemAsync(Settings($"registry={server.Url}", scoped))).Kind.Should().Be("tls");
    }

    [Fact]
    public async Task AScopedCafileReplacesTheGeneralOneEvenWhenItCannotBeRead()
    {
        await using var server = new TlsPackageServer(authority: _authority);
        var general = "cafile=" + Write("ca.pem", _authority.Pem);
        var absent = Path.Combine(_root, "absent.pem");

        var settings = Settings("registry=" + server.Url, general, Scoped(server) + "=" + absent);

        settings.Errors.Should().ContainSingle().Which.Should().Contain(absent).And.Contain(Scoped(server));
        (await ProblemAsync(settings)).Kind.Should().Be("tls");
    }

    [Fact]
    public async Task NuGetNeverUsesNpmsCas()
    {
        await using var server = new TlsPackageServer(authority: _authority);
        var settings = Settings(
            "registry=" + server.Url,
            "cafile=" + Write("ca.pem", _authority.Pem),
            "ca=" + Quoted(_authority.Pem)
        );
        await File.WriteAllTextAsync(
            Path.Combine(_root, "nuget.config"),
            $"""
            <configuration>
              <packageSources><clear /><add key="feed" value="{server.Url}index.json" /></packageSources>
              <packageSourceMapping><clear /></packageSourceMapping>
            </configuration>
            """,
            Token
        );

        // npm first: the registry's client and its connections exist when NuGet asks the same server
        await ReadsAsync(settings);
        var served = server.Requests;
        var lookup = await PackageMetadata
            .For(Path.Combine(_root, "nuget", "config.toml"))
            .LookupAsync(NuGetSettings.Load(_root, ""), [("Acme", "1.0.0")], PackageLookupMode.Network, Token);

        var problem = lookup.Problems.Should().ContainSingle().Subject;
        problem.Kind.Should().Be("tls");
        problem.Reason.Should().NotContain("npm");
        problem.Fix.Should().Contain("trust store").And.NotContain("cafile");
        server.Requests.Should().Be(served);
    }

    [Theory]
    [InlineData("absent", "does not exist")]
    [InlineData("folder", "cannot be read")]
    [InlineData("empty", "holds no certificate in PEM form")]
    [InlineData("text", "holds no certificate in PEM form")]
    [InlineData("damaged", "holds a damaged certificate")]
    [InlineData("cut", "holds a damaged certificate")]
    [InlineData("server", "holds no root CA certificate")]
    [InlineData("intermediate", "holds no root CA certificate")]
    public async Task ACafileThatCannotBeUsedIsReportedAndTrustsNothing(string kind, string reason)
    {
        using var intermediate = _authority.Intermediate();
        await using var server = new TlsPackageServer(authority: _authority);
        await using var trusted = new TlsPackageServer();
        using var issued = _authority.Issue();
        var file = Path.Combine(_root, "ca.pem");
        switch (kind)
        {
            case "absent":
                break;
            case "folder":
                Directory.CreateDirectory(file);
                break;
            default:
                Write(
                    "ca.pem",
                    kind switch
                    {
                        "empty" => "",
                        "text" => "no certificate",
                        "damaged" => _authority.Pem
                            + "\n-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n",
                        "cut" => _authority.Pem + "\n" + _authority.Pem[..200],
                        "server" => issued.ExportCertificatePem(),
                        _ => intermediate.Pem,
                    }
                );
                break;
        }

        // the default registry needs the CA; the scope's is one the platform trusts
        var settings = Settings("registry=" + server.Url, "@ok:registry=" + trusted.Url, "cafile=ca.pem");

        settings.Errors.Should().ContainSingle();
        settings
            .Errors[0]
            .Should()
            .StartWith($"cafile in {Origin} names {file}, which {reason}")
            .And.EndWith("it adds no trusted CA");
        using var handler = trusted.Trusting();
        using var http = NpmRegistry.Create(handler);
        var states = await Metadata(http).CheckRegistriesAsync(settings, Token);
        states.Select(state => state.Problem?.Kind).Should().Equal("tls", null);
        server.Requests.Should().Be(0);

        var check = await NpmRegistriesCheck.CheckAsync(
            _root,
            Path.Combine(_root, "doctor", "config.toml"),
            "",
            "",
            http,
            Token,
            new Dictionary<string, string>()
        );
        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain(settings.Errors[0]);

        // every registry readable: the setting is still reported, with what to do
        var health = NpmRegistriesCheck.Health([states[1]], settings.Errors);
        health.Level.Should().Be("warn");
        health.Detail.Should().Contain(file).And.Contain(Origin);
        health.Fix.Should().Contain("cafile");
    }

    [Fact]
    public async Task AChangedCafileIsReadAgain()
    {
        await using var server = new TlsPackageServer(authority: _authority);
        using var other = new TestAuthority("Another CA");
        string[] lines = ["registry=" + server.Url, "cafile=ca.pem"];

        Write("ca.pem", _authority.Pem);
        await ReadsAsync(Settings(lines));
        Write("ca.pem", other.Pem);
        (await ProblemAsync(Settings(lines))).Kind.Should().Be("tls");
        Write("ca.pem", other.Pem, _authority.Pem);
        await ReadsAsync(Settings(lines));
    }

    [Fact]
    public async Task AClientCertificateIsPresentedToARegistryWithACafile()
    {
        await using var server = new TlsPackageServer(authority: _authority, clientCertificate: true);
        using var client = _authority.Issue("client.test", use: TestAuthority.ClientUse);
        using var key = client.GetRSAPrivateKey()!;
        var prefix = $"//127.0.0.1:{server.Port}/";
        string[] certificate =
        [
            "registry=" + server.Url,
            $"{prefix}:certfile=" + Write("client.pem", client.ExportCertificatePem()),
            $"{prefix}:keyfile=" + Write("client.key", ExportKey(key)),
        ];
        string[] cafile = ["cafile=" + Write("ca.pem", _authority.Pem)];

        await ReadsAsync(Settings([.. certificate, .. cafile]));

        // each alone is not enough
        var served = server.Requests;
        (await ProblemAsync(Settings(certificate))).Reason.Should().Contain("issuer is not trusted");
        await ProblemAsync(Settings(["registry=" + server.Url, .. cafile]));
        server.Requests.Should().Be(served);
    }

    /// <summary>The key of a certificate loaded from PKCS#12, which Windows exports encrypted alone.</summary>
    private static string ExportKey(RSA key)
    {
        const string Password = "test";
        var encrypted = key.ExportEncryptedPkcs8PrivateKey(
            Password,
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)
        );
        using var plain = RSA.Create();
        plain.ImportEncryptedPkcs8PrivateKey(Password, encrypted, out _);
        return plain.ExportPkcs8PrivateKeyPem();
    }

    [Fact]
    public async Task ASelfSignedServerCertificateInCafileCountsForThatServerAlone()
    {
        using var listed = TestAuthority.SelfSigned();
        var line = "cafile=" + Write("server.pem", listed.ExportCertificatePem());
        await using var other = new TlsPackageServer(certificate: TestAuthority.SelfSigned());
        await using var issued = new TlsPackageServer(certificate: TestAuthority.IssuedBy(listed));
        await using var server = new TlsPackageServer(
            certificate: X509CertificateLoader.LoadPkcs12(listed.Export(X509ContentType.Pkcs12), null)
        );

        var settings = Settings("registry=" + server.Url, line);
        settings.Errors.Should().BeEmpty();
        await ReadsAsync(settings);

        // no anchor for another certificate, not even one its key signed
        (await ProblemAsync(Settings("registry=" + other.Url, line)))
            .Kind.Should()
            .Be("tls");
        (await ProblemAsync(Settings("registry=" + issued.Url, line))).Kind.Should().Be("tls");
        (other.Requests, issued.Requests).Should().Be((0, 0));

        // nor for another host name
        using var named = TestAuthority.SelfSigned("packages.other.test");
        var elsewhere = "cafile=" + Write("named.pem", named.ExportCertificatePem());
        await using var wrong = new TlsPackageServer(
            certificate: X509CertificateLoader.LoadPkcs12(named.Export(X509ContentType.Pkcs12), null)
        );
        (await ProblemAsync(Settings("registry=" + wrong.Url, elsewhere))).Reason.Should().Contain("not for 127.0.0.1");
        wrong.Requests.Should().Be(0);
    }

    [Fact]
    public async Task AnIntermediateCaInCafileCompletesTheChainOfAServerThatLeavesItOut()
    {
        using var intermediate = _authority.Intermediate();
        await using var server = new TlsPackageServer(authority: intermediate);
        var registry = "registry=" + server.Url;

        await ReadsAsync(Settings(registry, "cafile=" + Write("both.pem", intermediate.Pem, _authority.Pem)));
        (await ProblemAsync(Settings(registry, "cafile=" + Write("root.pem", _authority.Pem)))).Kind.Should().Be("tls");
    }

    [Fact]
    public async Task AnIntermediateCaTheServerSendsIsUsed()
    {
        Assert.SkipWhen(
            OperatingSystem.IsWindows(),
            "a Windows server can only send an intermediate certificate that is in a certificate store, which no test "
                + "changes; TheCallbackKeepsEveryOtherCheck covers it there"
        );
        using var intermediate = _authority.Intermediate();
        await using var server = new TlsPackageServer(authority: intermediate, intermediate: intermediate.Certificate);

        await ReadsAsync(Settings("registry=" + server.Url, "cafile=" + Write("root.pem", _authority.Pem)));
    }

    /// <summary>The callback itself, with the chain the platform built and what the server sent in its extra store.</summary>
    [Fact]
    public void TheCallbackKeepsEveryOtherCheck()
    {
        using var intermediate = _authority.Intermediate();
        using var leaf = intermediate.Issue();
        using var client = intermediate.Issue(use: TestAuthority.ClientUse);
        var authorities = Settings("cafile=" + Write("root.pem", _authority.Pem))
            .AuthoritiesFor(new Uri("https://any.test/"))!;

        Validates(leaf, SslPolicyErrors.RemoteCertificateChainErrors).Should().BeTrue();
        Validates(null, SslPolicyErrors.None).Should().BeTrue("the platform's own decision comes first");

        Refused(leaf, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch);
        Refused(leaf, SslPolicyErrors.RemoteCertificateNameMismatch);
        Refused(leaf, SslPolicyErrors.RemoteCertificateNotAvailable);
        Refused(null, SslPolicyErrors.RemoteCertificateChainErrors);
        Refused(client, SslPolicyErrors.RemoteCertificateChainErrors);

        bool Validates(X509Certificate2? certificate, SslPolicyErrors errors)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ExtraStore.Add(intermediate.Certificate);
            if (certificate is not null)
            {
                chain.Build(certificate).Should().BeFalse("no trust store holds the test's CA");
            }

            return PackageConnection.Validate(this, certificate, chain, errors, authorities);
        }

        void Refused(X509Certificate2? certificate, SslPolicyErrors errors) =>
            FluentActions
                .Invoking(() => Validates(certificate, errors))
                .Should()
                .Throw<CertificateRefusedException>($"{errors} was reported");
    }
}
