using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Projects;
using Harness.Integration.Sync;
using Harness.Mcp.Providers;
using Harness.Providers.Registry;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>
/// pub packages of a git repository against a local server in place of pub.dev, and against a handler that records
/// every request (TASK-0314): no name but those the repository takes from pub.dev leaves the machine, whether asked by
/// Architecture › Packages, a sync's findings or package_api, and to no registry at all.
/// </summary>
public sealed class PubDevTests
{
    /// <summary>Every way a pubspec names a package that is not pub.dev's, transitive ones of the lock file too.</summary>
    private static readonly string[] Private =
    [
        "acme_app",
        "acme_core",
        "acme_git",
        "acme_path",
        "acme_hosted",
        "acme_alias",
        "acme_real_name",
        "acme_swapped",
        "acme_deep",
        "flutter",
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Global(SyncFixture fixture) => Path.Combine(fixture.Global, "config.toml");

    internal static async Task<SyncFixture> AppAsync()
    {
        var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "pubspec.yaml",
            """
            name: acme_app
            environment:
              sdk: ^3.6.0
            workspace:
              - packages/core
            dependencies:
              flutter:
                sdk: flutter
              kit: ^1.0.0
              acme_core: ^1.0.0
              acme_git:
                git: https://git.example.test/acme.git
              acme_path:
                path: ../acme_path
              acme_hosted:
                hosted: https://pub.example.test
                version: ^1.0.0
              acme_alias:
                hosted:
                  name: acme_real_name
                  url: https://pub.example.test
                version: ^1.0.0
              acme_swapped: ^1.0.0
            dependency_overrides:
              acme_swapped:
                path: ../acme_swapped
            """
        );
        fixture.Write(
            "packages/core/pubspec.yaml",
            """
            name: acme_core
            version: 1.0.0
            environment:
              sdk: ^3.6.0
            resolution: workspace
            dependencies:
              kit: ^1.0.0
            """
        );
        fixture.Write(
            "pubspec.lock",
            """
            packages:
              kit:
                dependency: "direct main"
                description: {name: kit, url: "https://pub.dev"}
                source: hosted
                version: "1.0.0"
              public_deep:
                dependency: transitive
                description: {name: public_deep, url: "https://pub.dev"}
                source: hosted
                version: "1.0.0"
              flutter:
                dependency: "direct main"
                description: flutter
                source: sdk
                version: "0.0.0"
              acme_git:
                dependency: "direct main"
                description: {path: ".", ref: HEAD, resolved-ref: abc, url: "https://git.example.test/acme.git"}
                source: git
                version: "1.0.0"
              acme_path:
                dependency: "direct main"
                description: {path: "../acme_path", relative: true}
                source: path
                version: "1.0.0"
              acme_hosted:
                dependency: "direct main"
                description: {name: acme_hosted, url: "https://pub.example.test"}
                source: hosted
                version: "1.0.0"
              acme_alias:
                dependency: "direct main"
                description: {name: acme_real_name, url: "https://pub.example.test"}
                source: hosted
                version: "1.0.0"
              acme_swapped:
                dependency: "direct overridden"
                description: {path: "../acme_swapped", relative: true}
                source: path
                version: "1.0.0"
              acme_deep:
                dependency: transitive
                description: {name: acme_deep, url: "https://pub.example.test"}
                source: hosted
                version: "1.0.0"
            """
        );
        await fixture.CommitAsync("a Dart app");
        return fixture;
    }

    internal const string Kit = """
        {"name":"kit","isDiscontinued":true,"replacedBy":"better_kit","advisoriesUpdated":"2026-11-01T00:00:00Z","versions":[
          {"version":"1.0.0","retracted":true,"pubspec":{"name":"kit","description":"A kit"}},
          {"version":"1.1.0","pubspec":{"name":"kit"}},
          {"version":"1.2.0-dev","pubspec":{"name":"kit"}}]}
        """;

    internal const string KitAdvisories = """
        {"advisoriesUpdated":"2026-11-01T00:00:00Z","advisories":[{"id":"GHSA-kit","affected":[
          {"package":{"ecosystem":"Pub","name":"kit"},"versions":["1.0.0"],
           "ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"1.1.0"}]}]}],
          "database_specific":{"severity":"HIGH","pub_display_url":"https://github.com/advisories/GHSA-kit"}}]}
        """;

    /// <summary>pub.dev's answer for kit in the machine's cache, as a lookup leaves it.</summary>
    internal static async Task SeedAsync(string globalConfigurationPath)
    {
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        var lookup = await PubMetadata
            .For(globalConfigurationPath, http)
            .LookupAsync([("kit", "1.0.0")], PackageLookupMode.Network, Token);
        lookup.Packages.Should().ContainKey("pub:kit@1.0.0");
    }

    [Fact]
    public async Task ThePackagesPageAsksAboutPubDevsPackagesAloneWhateverItIsGiven()
    {
        using var fixture = await AppAsync();
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        var inventory = await RepositoryPackages.InventoryAsync(fixture.Root, Token);

        // the page's own packages, then a request naming every private one too, at a version
        foreach (
            var wanted in new IReadOnlyCollection<WantedPackage>?[]
            {
                null,
                [.. Private.Append("kit").Select(name => new WantedPackage(PackageEcosystem.Pub, name, "1.0.0"))],
            }
        )
        {
            handler.Urls.Clear();
            if (Directory.Exists(Path.Combine(fixture.Global, "cache")))
            {
                Directory.Delete(Path.Combine(fixture.Global, "cache"), recursive: true);
            }

            var lookup = await InventoryLookup.LookupAsync(
                fixture.Root,
                inventory,
                wanted,
                Global(fixture),
                "",
                PackageLookupMode.Network,
                PackageLookupMode.Network,
                PackageLookupMode.Network,
                Token,
                http
            );

            lookup.Packages.Keys.Should().Equal("pub:kit@1.0.0");
            handler
                .Urls.Should()
                .BeEquivalentTo("https://pub.dev/api/packages/kit", "https://pub.dev/api/packages/kit/advisories");
        }
    }

    [Fact]
    public async Task ASyncFindsAndUpdatesPubPackagesFromTheCacheWithoutARequest()
    {
        using var fixture = await AppAsync();
        await SeedAsync(Global(fixture));
        await File.AppendAllTextAsync(Global(fixture), "\n[architecture.packages]\noutdated = true\n", Token);

        // the lookup a sync makes, with a client that would record a request
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await InventoryLookup.LookupAsync(
            fixture.Root,
            await RepositoryPackages.InventoryAsync(fixture.Root, Token),
            null,
            Global(fixture),
            "",
            PackageLookupMode.CacheOnly,
            PackageLookupMode.CacheOnly,
            PackageLookupMode.CacheOnly,
            Token,
            http
        );
        handler.Urls.Should().BeEmpty();

        await fixture.RunAsync();

        using var database = fixture.Database();
        var findings = new FindingStore(database)
            .Current(Token)
            .Findings.Where(f => f.Status is not "gone" && f.Kind.EndsWith("-package", StringComparison.Ordinal))
            .ToArray();
        findings
            .Select(f => f.Key)
            .Should()
            .BeEquivalentTo(
                "vulnerable-package:pubspec.yaml|kit",
                "vulnerable-package:packages/core/pubspec.yaml|kit",
                "outdated-package:pubspec.yaml|kit",
                "outdated-package:packages/core/pubspec.yaml|kit"
            );
        findings.First(f => f.Kind == "vulnerable-package").Fix.Should().Be("Upgrade kit to 1.1.0 or later.");
        // a cache holds what was asked: the public package alone
        Directory
            .GetFiles(Path.Combine(fixture.Global, "cache", "pub"), "*", SearchOption.AllDirectories)
            .Should()
            .ContainSingle();
    }

    [Fact]
    public async Task PackageApiSendsNoPrivateNameToAnyRegistry()
    {
        using var fixture = await AppAsync();
        fixture.Write("web/package.json", """{"name":"web","dependencies":{"left-pad":"1.0.0","acme_npm":"1.0.0"}}""");
        await fixture.CommitAsync("a front end");
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        await using var registry = new ProviderRegistry();
        await using var nuget = new NuGetPackageProvider(
            "nuget",
            fixture.Root,
            new(Global(fixture), UserNuGetFile: "", Http: http)
        );
        await using var npm = new NpmPackageProvider(
            "npm",
            fixture.Root,
            new(
                Global(fixture),
                Http: http,
                UserFile: "",
                GlobalFile: "",
                Environment: new Dictionary<string, string>()
            )
        );
        await using var pub = new PubPackageProvider("pub", fixture.Root, new(Global(fixture), Http: http));
        registry.Register(nuget);
        registry.Register(npm);
        registry.Register(pub);
        await using var session = new HarnessStateSession(
            await fixture.Lifecycle.LocateAsync(fixture.Root, allowNonGit: false, Token),
            fixture.Lifecycle.Registry,
            new("test", "", "test", "test"),
            Global(fixture)
        );
        var tools = new ProviderTools(registry, session);
        async Task<string> CallAsync(string json)
        {
            handler.Urls.Clear();
            var answer = await tools.CallAsync(
                "package_api",
                JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json),
                Token
            );
            return JsonSerializer.SerializeToElement(answer).GetRawText();
        }

        foreach (var name in Private)
        {
            foreach (var ecosystem in new[] { "", ",\"ecosystem\":\"pub\"", ",\"ecosystem\":\"npm\"" })
            {
                foreach (var package in new[] { name, name.ToUpperInvariant(), name + "@1.0.0" })
                {
                    (await CallAsync($$"""{"action":"info","package":"{{package}}"{{ecosystem}}}"""))
                        .Should()
                        .Contain("its name is sent to no package registry");
                    handler.Urls.Should().BeEmpty(package + ecosystem);
                }
            }

            await CallAsync($$"""{"action":"types","package":"{{name}}"}""");
            handler.Urls.Should().BeEmpty(name);
            if (name is not "flutter")
            {
                (await CallAsync($$"""{"action":"search","query":" {{name}} "}"""))
                    .Should()
                    .Contain("its name is sent to no package registry");
                handler.Urls.Should().BeEmpty(name);
            }

            // the provider alone refuses too
            var refused = await pub.ExecuteAsync(new(Capabilities.PackageInfo, Package: name), Token);
            refused.Error.Should().NotBeNull();
            handler.Urls.Should().BeEmpty(name);
        }

        // the public one goes to pub.dev alone, since its manifests reference it; info shows the version in use
        (await CallAsync("""{"action":"info","package":"kit"}"""))
            .Should()
            .Contain("kit 1.0.0")
            .And.Contain("newer: 1.1.0")
            .And.Contain("the one packages/core/pubspec.yaml uses (pubspec.lock)")
            .And.Contain("replaced by better_kit");
        handler
            .Urls.Should()
            .BeEquivalentTo("https://pub.dev/api/packages/kit", "https://pub.dev/api/packages/kit/advisories");
        await CallAsync("""{"action":"info","package":"pub:public_deep"}""");
        handler.Urls.Should().Equal("https://pub.dev/api/packages/public_deep");

        // what only npm's manifests reference is not asked at pub.dev
        await CallAsync("""{"action":"info","package":"acme_npm"}""");
        handler.Urls.Should().NotBeEmpty().And.NotContain(url => url.Contains("pub.dev", StringComparison.Ordinal));
        // flutter is a public word in a search
        await CallAsync("""{"action":"search","query":"flutter","ecosystem":"pub"}""");
        handler.Urls.Should().Equal("https://pub.dev/api/search?q=flutter");
    }

    [Fact]
    public async Task APackageOfAnUnreadableRepositoryWithAPubspecIsNotAskedAbout()
    {
        var root = Directory.CreateTempSubdirectory("harness-pub-nogit-").FullName;
        try
        {
            (await RepositoryPackages.WithheldAsync(root, "kit", "", false, Token)).Should().BeEmpty();
            var dart = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
            await File.WriteAllTextAsync(Path.Combine(dart, "pubspec.yaml"), "name: app\n", Token);
            (await RepositoryPackages.WithheldAsync(dart, "kit", "", false, Token))
                .Should()
                .Contain("nothing was asked");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ALocalServerSpeakingPubsProtocolIsRead()
    {
        await using var server = new LocalPubServer();
        var directory = Directory.CreateTempSubdirectory("harness-pub-server-").FullName;
        try
        {
            using var handler = new SocketsHttpHandler { UseCookies = false };
            using var http = NpmRegistry.Create(handler);
            var metadata = new PubMetadata(
                PubMetadata.CacheFor(Path.Combine(directory, "config.toml")),
                http,
                location: server.Url
            );

            var lookup = await metadata.LookupAsync([("kit", "1.0.0")], PackageLookupMode.Network, Token);

            lookup.Problems.Should().BeEmpty();
            var kit = lookup.Packages["pub:kit@1.0.0"];
            (kit.Latest, kit.Retracted, kit.Deprecation, kit.Vulnerabilities.Single().Fixed)
                .Should()
                .Be(("1.1.0", true, "discontinued, replaced by better_kit", "1.1.0"));
            (await metadata.SearchAsync("kit", 5, PackageLookupMode.Network, Token)).Should().Equal("kit", "kit_two");
            (await metadata.CheckAsync(Token)).Should().BeNull();
            server
                .Requests.Should()
                .Equal(
                    "GET /api/packages/kit",
                    "GET /api/packages/kit/advisories",
                    "GET /api/search?q=kit",
                    "GET /api/search?q="
                );
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task DoctorChecksPubDevForProjectsThatUsePubWithoutNamingAPackage()
    {
        using var fixture = await SyncFixture.CreateAsync();
        using var handler = new Recorder();
        using var http = new HttpClient(handler);
        (await PubRegistryCheck.CheckAsync(fixture.Root, Global(fixture), http, Token)).Should().BeNull();

        using var app = await AppAsync();
        var check = await PubRegistryCheck.CheckAsync(app.Root, Global(app), http, Token);
        (check!.Name, check.Level).Should().Be(("pub-registry", "ok"));
        handler.Urls.Should().Equal("https://pub.dev/api/search?q=");

        handler.Fails = true;
        check = await PubRegistryCheck.CheckAsync(app.Root, Global(app), http, Token);
        check!.Level.Should().Be("warn");
        check.Detail.Should().Contain("https://pub.dev/");
        check.Fix.Should().NotBeEmpty();

        handler.Urls.Clear();
        await File.AppendAllTextAsync(Global(app), "\n[architecture.packages]\nenabled = false\n", Token);
        (await PubRegistryCheck.CheckAsync(app.Root, Global(app), http, Token)).Should().BeNull();
        handler.Urls.Should().BeEmpty();
    }

    /// <summary>Records every URL asked for, of any registry; answers kit's, any search and 404 for the rest.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public ConcurrentQueue<string> Urls { get; } = new();
        public bool Fails { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.AbsoluteUri;
            Urls.Enqueue(url);
            if (Fails)
            {
                throw new HttpRequestException("No such host is known.");
            }

            var (status, body) = Answer(request.RequestUri.PathAndQuery);
            return Task.FromResult(
                new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
            );
        }
    }

    private static (HttpStatusCode Status, string Body) Answer(string path) =>
        path switch
        {
            "/api/packages/kit" => (HttpStatusCode.OK, Kit),
            "/api/packages/kit/advisories" => (HttpStatusCode.OK, KitAdvisories),
            _ when path.StartsWith("/api/search?q=", StringComparison.Ordinal) => (
                HttpStatusCode.OK,
                """{"packages":[{"package":"kit"},{"package":"kit_two"}]}"""
            ),
            _ => (HttpStatusCode.NotFound, "<Error><Code>NoSuchKey</Code></Error>"),
        };

    /// <summary>A plain HTTP server on a free loopback port that answers as pub.dev does.</summary>
    private sealed class LocalPubServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public LocalPubServer()
        {
            _listener.Start();
            _serving = Task.Run(ServeAsync, CancellationToken.None);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";

        public ConcurrentQueue<string> Requests { get; } = new();

        private async Task ServeAsync()
        {
            while (true)
            {
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    await using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var parts = (await reader.ReadLineAsync(CancellationToken.None) ?? "").Split(' ');
                    while (await reader.ReadLineAsync(CancellationToken.None) is { Length: > 0 })
                    {
                        // the headers are not needed
                    }

                    if (parts.Length < 2)
                    {
                        continue;
                    }

                    Requests.Enqueue(parts[0] + " " + parts[1]);
                    var (status, text) = Answer(parts[1]);
                    var body = Encoding.UTF8.GetBytes(text);
                    var head =
                        $"HTTP/1.1 {(int)status} {status}\r\nContent-Type: application/json\r\n"
                        + $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(head), CancellationToken.None);
                    await stream.WriteAsync(body, CancellationToken.None);
                }
                catch (IOException)
                {
                    // a client that left; the next one is served
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();

            // the loop ends first: accepting on a stopped listener is an InvalidOperationException
            await _serving;
            _listener.Dispose();
            _stop.Dispose();
        }
    }
}
