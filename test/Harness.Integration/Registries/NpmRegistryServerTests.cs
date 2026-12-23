using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>
/// The npm registry client against a registry on a localhost port (TASK-0287): versions, deprecations, advisories
/// and search for unscoped and scoped packages, a scope's registry that wants a token on its path, a mirror without
/// the advisories endpoint, and a document of several MB read as a stream over a real socket.
/// </summary>
public sealed class NpmRegistryServerTests : IAsyncLifetime
{
    private const string CorpToken = "corp-token-value";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-npm-it-" + Guid.NewGuid().ToString("N"));
    private NpmRegistryServer _server = null!;
    private readonly SocketsHttpHandler _handler = new() { UseProxy = false };
    private HttpClient _http = null!;

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _server = new NpmRegistryServer(CorpToken);
        _http = NpmRegistry.Create(_handler);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        _handler.Dispose();
        await _server.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private NpmMetadata Metadata() => new(new NpmMetadataCache(Path.Combine(_root, "cache", "npm")), _http);

    private NpmSettings Settings(string extra = "") =>
        NpmSettings.Parse(
            $$"""
            registry={{_server.Url}}/public/
            @corp:registry={{_server.Url}}/corp/
            @mirror:registry={{_server.Url}}/mirror/
            {{NpmSettings.NerfDart(new Uri(_server.Url + "/corp/"))}}:_authToken=${CORP_TOKEN}
            {{extra}}
            """,
            new Dictionary<string, string> { ["CORP_TOKEN"] = CorpToken }
        );

    [Fact]
    public async Task VersionsDeprecationsAndAdvisoriesOfUnscopedAndScopedPackages()
    {
        var lookup = await Metadata()
            .LookupAsync(
                Settings(),
                [("left-pad", "1.0.0"), ("@corp/widget", "2.0.0"), ("@mirror/tool", "1.0.0"), ("absent", "1.0.0")],
                PackageLookupMode.Network,
                Token
            );

        var leftPad = lookup.Packages["npm:left-pad@1.0.0"];
        leftPad.Latest.Should().Be("1.3.0");
        leftPad.Deprecation.Should().Be("use String.prototype.padStart()");
        leftPad.Vulnerabilities.Should().ContainSingle().Which.Severity.Should().Be("high");

        var widget = lookup.Packages["npm:@corp/widget@2.0.0"];
        widget.Latest.Should().Be("2.1.0");
        widget.Deprecation.Should().BeNull();
        widget
            .Vulnerabilities.Should()
            .ContainSingle()
            .Which.Should()
            .Be(
                new PackageVulnerability(
                    "critical",
                    "https://github.com/advisories/GHSA-corp",
                    ">=2.0.0 <2.0.5",
                    "2.1.0"
                )
            );

        var tool = lookup.Packages["npm:@mirror/tool@1.0.0"];
        tool.Latest.Should().Be("1.1.0");
        tool.Vulnerabilities.Should().BeEmpty();
        lookup.Notes.Should().ContainSingle().Which.Should().Contain("/mirror/").And.Contain("advisories");
        lookup.Packages.Should().NotContainKey("npm:absent@1.0.0");
        lookup.Problems.Should().BeEmpty();

        var corp = _server.Requests.Where(request => request.Path.StartsWith("/corp/", StringComparison.Ordinal));
        corp.Should().NotBeEmpty().And.OnlyContain(request => request.Authorization == "Bearer " + CorpToken);
        _server
            .Requests.Where(request => !request.Path.StartsWith("/corp/", StringComparison.Ordinal))
            .Should()
            .OnlyContain(request => request.Authorization.Length == 0);
        _server.Requests.Should().Contain(request => request.Path == "/corp/@corp%2Fwidget");
        _server
            .Requests.Single(request => request.Path == "/public/-/npm/v1/security/advisories/bulk")
            .Body.Should()
            .Be("""{"absent":["1.0.0"],"left-pad":["1.0.0"]}""");
    }

    [Fact]
    public async Task SearchAndAWrongTokenAnswerFromTheRegistryThatServesThem()
    {
        var hits = await Metadata().SearchAsync(Settings(), "pad", 5, PackageLookupMode.Network, Token);
        var scoped = await Metadata().SearchAsync(Settings(), "@corp/wid", 5, PackageLookupMode.Network, Token);

        hits.Should().ContainSingle().Which.Name.Should().Be("left-pad");
        scoped.Should().ContainSingle().Which.Name.Should().Be("@corp/widget");
        _server.Requests.Should().Contain(request => request.Path == "/public/-/v1/search");
        _server.Requests.Should().Contain(request => request.Path == "/corp/-/v1/search");

        var wrong = NpmSettings.Parse(
            $"""
            @corp:registry={_server.Url}/corp/
            {NpmSettings.NerfDart(new Uri(_server.Url + "/corp/"))}:_authToken=wrong
            """,
            new Dictionary<string, string>()
        );
        var lookup = await Metadata().LookupAsync(wrong, [("@corp/widget", "2.0.0")], PackageLookupMode.Network, Token);
        lookup.Problems.Should().ContainSingle().Which.Kind.Should().Be("unauthorized");
        lookup.Problems[0].Detail.Should().NotContain("wrong");
    }

    [Fact]
    public async Task ALargeDocumentIsReadAsAStreamAndOnlyItsVersionsAreCached()
    {
        var packument = await Metadata().PackumentAsync(Settings(), "typescript", PackageLookupMode.Network, Token);

        packument!.Versions.Should().HaveCount(NpmRegistryServer.LargeVersions);
        packument.Latest.Should().Be("5.9.3");
        var cached = Directory.GetFiles(
            Path.Combine(_root, "cache", "npm"),
            "typescript-*.json",
            SearchOption.AllDirectories
        );
        new FileInfo(cached.Should().ContainSingle().Which).Length.Should().BeLessThan(_server.LargeSize / 20);
    }

    [Fact]
    public async Task AClientCertificateFromPemFilesIsLoaded()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=harness-it", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(1)
        );
        var certFile = Path.Combine(_root, "client.pem");
        var keyFile = Path.Combine(_root, "client.key");
        await File.WriteAllTextAsync(certFile, certificate.ExportCertificatePem(), Token);
        await File.WriteAllTextAsync(keyFile, key.ExportPkcs8PrivateKeyPem(), Token);
        var prefix = NpmSettings.NerfDart(new Uri(_server.Url + "/public/"));

        var packument = await Metadata()
            .PackumentAsync(
                Settings($"{prefix}:certfile={certFile}\n{prefix}:keyfile={keyFile}"),
                "left-pad",
                PackageLookupMode.Network,
                Token
            );

        packument!.Versions.Should().Contain("1.3.0");
    }

    /// <summary>
    /// An npm registry on a localhost port with three registries under paths: /public/ (left-pad, typescript),
    /// /corp/ (@corp/widget, a bearer token required) and /mirror/ (@mirror/tool, no advisories endpoint).
    /// </summary>
    private sealed class NpmRegistryServer : IAsyncDisposable
    {
        public const int LargeVersions = 3000;

        private readonly HttpListener _listener;
        private readonly Task _serving;
        private readonly string _token;
        private readonly byte[] _large;

        public NpmRegistryServer(string token)
        {
            _token = token;
            _large = Encoding.UTF8.GetBytes(Large());
            (_listener, Port) = Listen();
            _serving = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public int LargeSize => _large.Length;

        public string Url => $"http://{Host}:{Port}";

        public ConcurrentQueue<(string Method, string Path, string Authorization, string Body)> Requests { get; } =
            new();

        private static string Host => OperatingSystem.IsWindows() ? "localhost" : "127.0.0.1";

        private static (HttpListener Listener, int Port) Listen()
        {
            var attempt = 0;
            while (true)
            {
                attempt++;
                int port;
                using (var probe = new TcpListener(IPAddress.Loopback, 0))
                {
                    probe.Start();
                    port = ((IPEndPoint)probe.LocalEndpoint).Port;
                    probe.Stop();
                }

                var listener = new HttpListener();
                listener.Prefixes.Add($"http://{Host}:{port}/");
                try
                {
                    listener.Start();
                    return (listener, port);
                }
                catch (HttpListenerException) when (attempt < 10)
                {
                    listener.Close();
                }
            }
        }

        private static string Large()
        {
            var versions = Enumerable
                .Range(0, LargeVersions)
                .Select(index =>
                    $"\"5.{index / 10}.{index % 10}-dev.{index}\":{{\"name\":\"typescript\",\"version\":\"5.{index / 10}.{index % 10}-dev.{index}\","
                    + "\"dependencies\":{},\"devDependencies\":{\"a\":\"1\"},\"dist\":{\"tarball\":\"https://x/typescript.tgz\","
                    + "\"integrity\":\""
                    + new string('a', 2000)
                    + "\"}}"
                );
            return "{\"name\":\"typescript\",\"dist-tags\":{\"latest\":\"5.9.3\"},\"versions\":{"
                + string.Join(",", versions)
                + "}}";
        }

        private static string Document(
            string name,
            string latest,
            params (string Version, string? Deprecated)[] versions
        ) =>
            JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    ["name"] = name,
                    ["dist-tags"] = new Dictionary<string, string> { ["latest"] = latest },
                    ["versions"] = versions.ToDictionary(
                        version => version.Version,
                        version =>
                            version.Deprecated is null
                                ? new Dictionary<string, string> { ["version"] = version.Version }
                                : new Dictionary<string, string>
                                {
                                    ["version"] = version.Version,
                                    ["deprecated"] = version.Deprecated,
                                }
                    ),
                }
            );

        private static string Search(string name, string version) =>
            "{\"objects\":[{\"package\":{\"name\":\""
            + name
            + "\",\"version\":\""
            + version
            + "\",\"description\":\"d\",\"date\":\"2026-01-01T00:00:00Z\"}}],\"total\":1}";

        private static string Bulk(string body, Dictionary<string, string> advisories)
        {
            using var asked = JsonDocument.Parse(body);
            return "{"
                + string.Join(
                    ",",
                    asked
                        .RootElement.EnumerateObject()
                        .Where(package => advisories.ContainsKey(package.Name))
                        .Select(package => JsonSerializer.Serialize(package.Name) + ":" + advisories[package.Name])
                )
                + "}";
        }

        private (int Status, byte[] Body) Answer(string method, string path, string authorization, string body)
        {
            if (path.StartsWith("/corp/", StringComparison.Ordinal) && authorization != "Bearer " + _token)
            {
                return (401, Encoding.UTF8.GetBytes("""{"error":"unauthorized"}"""));
            }

            string? text = (method, path) switch
            {
                ("GET", "/public/left-pad") => Document(
                    "left-pad",
                    "1.3.0",
                    ("1.0.0", "use String.prototype.padStart()"),
                    ("1.1.0", null),
                    ("1.3.0", null),
                    ("2.0.0-beta.1", null)
                ),
                ("GET", "/public/typescript") => null,
                ("GET", "/corp/@corp%2Fwidget") => Document("@corp/widget", "2.1.0", ("2.0.0", null), ("2.1.0", null)),
                ("GET", "/mirror/@mirror%2Ftool") => Document(
                    "@mirror/tool",
                    "1.1.0",
                    ("1.0.0", null),
                    ("1.1.0", null)
                ),
                ("POST", "/public/-/npm/v1/security/advisories/bulk") => Bulk(
                    body,
                    new()
                    {
                        ["left-pad"] =
                            """[{"id":1,"url":"https://github.com/advisories/GHSA-lp","title":"t","severity":"high","vulnerable_versions":"<1.1.0"}]""",
                    }
                ),
                ("POST", "/corp/-/npm/v1/security/advisories/bulk") => Bulk(
                    body,
                    new()
                    {
                        ["@corp/widget"] =
                            """[{"id":2,"url":"https://github.com/advisories/GHSA-corp","title":"t","severity":"critical","vulnerable_versions":">=2.0.0 <2.0.5"}]""",
                    }
                ),
                ("GET", "/public/-/v1/search") => Search("left-pad", "1.3.0"),
                ("GET", "/corp/-/v1/search") => Search("@corp/widget", "2.1.0"),
                _ => "",
            };
            if (path == "/public/typescript")
            {
                return (200, _large);
            }

            return text!.Length is 0
                ? (404, Encoding.UTF8.GetBytes("""{"error":"not found"}"""))
                : (200, Encoding.UTF8.GetBytes(text));
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                var request = context.Request;
                var path = (request.RawUrl ?? "/").Split('?', 2)[0];
                string body;
                using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                {
                    body = await reader.ReadToEndAsync();
                }

                var authorization = request.Headers["Authorization"] ?? "";
                Requests.Enqueue((request.HttpMethod, path, authorization, body));
                var (status, answer) = Answer(request.HttpMethod, path, authorization, body);
                context.Response.StatusCode = status;
                context.Response.ContentType = "application/json";
                if (answer.Length > 100_000)
                {
                    context.Response.SendChunked = true;
                }
                else
                {
                    context.Response.ContentLength64 = answer.Length;
                }
                try
                {
                    await context.Response.OutputStream.WriteAsync(answer);
                    context.Response.Close();
                }
                catch (HttpListenerException)
                {
                    // the client went away
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            try
            {
                _listener.Close();
            }
            catch (HttpListenerException)
            {
                // the listener has stopped serving
            }

            await _serving;
        }
    }
}
