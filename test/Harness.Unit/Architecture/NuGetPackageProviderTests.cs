using System.IO.Compression;
using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The built-in NuGet provider (TASK-0268) against recorded NuGet V3 answers from a fake handler, never the network:
/// search, info (metadata, dependencies per framework, deprecation and the advisory cache's vulnerabilities), types and
/// type_definition read from a .nupkg built here around a real assembly, the repository's nuget.config (&lt;clear/&gt;,
/// a private feed with credentials, package source mapping), a missing package and type, the cache-only and the
/// switched-off modes.
/// </summary>
public sealed class NuGetPackageProviderTests : IDisposable
{
    private const string Public = "https://feed.test/v3/index.json";
    private const string Private = "https://private.test/v3/index.json";

    private static readonly string ServiceIndex = Service("feed.test");

    /// <summary>A registration index whose page is inline, as nuget.org writes small packages.</summary>
    private const string Registration = """
        {"count":1,"items":[{"@id":"https://feed.test/registration/acme.widgets/index.json#page/1.0.0/2.0.0","lower":"1.0.0","upper":"2.0.0","items":[
          {"catalogEntry":{"id":"Acme.Widgets","version":"1.0.0","description":"Old widgets.","authors":"Acme","listed":true,"dependencyGroups":[]}},
          {"catalogEntry":{"id":"Acme.Widgets","version":"1.2.0","description":"Widgets for every\nscreen.","authors":"Acme, Contoso","licenseExpression":"MIT","projectUrl":"https://acme.test/widgets","published":"2026-03-04T10:00:00+00:00","listed":true,
            "dependencyGroups":[{"targetFramework":"net8.0","dependencies":[{"id":"Acme.Core","range":"[2.0.0, )"}]},{"targetFramework":".NETStandard2.0","dependencies":[{"id":"Acme.Core","range":"[1.5.0, )"},{"id":"System.Memory","range":"[4.5.5, )"}]}],
            "deprecation":{"reasons":["Legacy"],"message":"Use the new widgets.","alternatePackage":{"id":"Acme.Widgets2","range":"[1.0.0, )"}}}},
          {"catalogEntry":{"id":"Acme.Widgets","version":"2.0.0","description":"Widgets.","authors":["Acme"],"listed":true}}
        ]}]}
        """;

    private const string VulnerabilityIndex = """
        [{"@name":"base","@id":"https://feed.test/vulnerabilities/base.json","@updated":"2026-11-11T06:01:49Z"}]
        """;

    private const string VulnerabilityBase = """
        {"acme.widgets":[{"url":"https://github.com/advisories/GHSA-acme-widgets","severity":2,"versions":"[1.0.0, 1.2.1)"}]}
        """;

    private const string Search = """
        {"totalHits":2,"data":[
          {"id":"Acme.Widgets","version":"2.0.0","description":"Widgets.","totalDownloads":12345},
          {"id":"Acme.Gadgets","version":"0.9.0","description":"Gadgets.","totalDownloads":10}
        ]}
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-nuget-" + Guid.NewGuid().ToString("N"));
    private readonly FakeFeed _feed = new();
    private readonly HttpClient _http;

    public NuGetPackageProviderTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "repo"));
        _http = new(_feed, false);
        _feed.Answer(Public, ServiceIndex);
        _feed.Answer(
            "https://feed.test/flat/acme.widgets/index.json",
            """{"versions":["1.0.0","1.2.0","2.0.0","3.0.0-beta.1"]}"""
        );
        _feed.Answer("https://feed.test/registration/acme.widgets/index.json", Registration);
        _feed.Answer("https://feed.test/vulnerabilities/index.json", VulnerabilityIndex);
        _feed.Answer("https://feed.test/vulnerabilities/base.json", VulnerabilityBase);
        _feed.Answer("https://feed.test/query?q=widgets&take=21&prerelease=false&semVerLevel=2.0.0", Search);
        _feed.Answer(
            "https://feed.test/flat/acme.widgets/2.0.0/acme.widgets.2.0.0.nupkg",
            Package(["net8.0", "net10.0", "netstandard2.0"], [])
        );
        _feed.Answer("https://feed.test/flat/acme.refs/index.json", """{"versions":["1.0.0"]}""");
        _feed.Answer("https://feed.test/flat/acme.refs/1.0.0/acme.refs.1.0.0.nupkg", Package([], ["net8.0"]));
        _feed.Answer("https://feed.test/flat/acme.tool/index.json", """{"versions":["1.0.0"]}""");
        _feed.Answer("https://feed.test/flat/acme.tool/1.0.0/acme.tool.1.0.0.nupkg", Package([], []));
        NuGetConfig($"""<clear /><add key="public" value="{Public}" />""");
    }

    public void Dispose()
    {
        _http.Dispose();
        _feed.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Repository => Path.Combine(_root, "repo");

    [Fact]
    public async Task SearchListsTheSourcesPackagesWithTheirLatestVersionAndDownloads()
    {
        var result = await Provider().ExecuteAsync(new(Capabilities.PackageSearch, "widgets"), Token);

        result.Error.Should().BeNull();
        result
            .Items.Select(item => (item.Kind, item.Name, item.Label, item.Snippet, item.Score))
            .Should()
            .Equal(
                ("package", "Acme.Widgets", "2.0.0", "Widgets.", 12345d),
                ("package", "Acme.Gadgets", "0.9.0", "Gadgets.", 10d)
            );
        _feed.Requests.Should().OnlyContain(url => url.StartsWith("https://feed.test/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InfoGivesTheVersionsMetadataDependenciesPerFrameworkDeprecationAndVulnerabilities()
    {
        var result = await Provider()
            .ExecuteAsync(new(Capabilities.PackageInfo, Package: "acme.widgets", Version: "1.2"), Token);

        result.Error.Should().BeNull();
        var text = result.Text;
        text.Should().StartWith("Acme.Widgets 1.2.0 (source: public; newer stable: 2.0.0)\n");
        text.Should().Contain("Description: Widgets for every screen.\n").And.Contain("Authors: Acme, Contoso\n");
        text.Should()
            .Contain("License: MIT\n")
            .And.Contain("Project: https://acme.test/widgets\n")
            .And.Contain("Published: 2026-03-04\n");
        text.Should().Contain("Deprecated: Legacy: Use the new widgets.; use Acme.Widgets2 [1.0.0, ) instead\n");
        text.Should()
            .Contain(
                "Vulnerabilities:\n  - high https://github.com/advisories/GHSA-acme-widgets (affects [1.0.0, 1.2.1); fixed in 2.0.0)\n"
            );
        text.Should()
            .Contain("  net8.0: Acme.Core [2.0.0, )\n")
            .And.Contain("  .NETStandard2.0: Acme.Core [1.5.0, ), System.Memory [4.5.5, )\n");
        text.Should().Contain("Versions (4): 1.0.0, 1.2.0, 2.0.0, 3.0.0-beta.1\n");

        var latest = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token);
        latest
            .Text.Should()
            .StartWith("Acme.Widgets 2.0.0 (source: public)\n", "the newest stable version without one asked for");
        latest.Text.Should().Contain("Vulnerabilities: none known\n").And.Contain("Dependencies: none\n");
    }

    [Fact]
    public async Task TypesListThePublicTypesOfTheFrameworkFolderThatFitsTheRepository()
    {
        await File.WriteAllTextAsync(
            Path.Combine(Repository, "App.csproj"),
            "<Project><PropertyGroup><TargetFrameworks>net9.0;net48</TargetFrameworks></PropertyGroup></Project>",
            Token
        );

        var result = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, "Providers.", Limit: 500, Package: "Acme.Widgets"), Token);

        result.Error.Should().BeNull();
        result
            .Items.Should()
            .OnlyContain(
                item => item.Path == "lib/net8.0/Harness.Core.dll",
                "net9.0 takes net8.0 over net10.0 and netstandard2.0"
            );
        var kinds = result.Items.ToDictionary(item => item.QualifiedName!, item => item.Label);
        kinds["Harness.Core.Providers.ProviderRequest"].Should().Be("record");
        kinds["Harness.Core.Providers.IProvider"].Should().Be("interface");
        kinds["Harness.Core.Providers.SearchTools"].Should().Be("class");
        kinds["Harness.Core.Providers.SearchToolset"].Should().Be("record");
        result
            .Items.Single(item => item.QualifiedName == "Harness.Core.Providers.PackageTools")
            .Snippet.Should()
            .StartWith("The built-in NuGet provider");

        var all = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, Limit: 2000, Package: "Acme.Widgets"), Token);
        var labels = all.Items.ToDictionary(item => item.QualifiedName!, item => item.Label);
        labels["Harness.Core.Agents.AgentEventKind"].Should().Be("enum");
        labels["Harness.Core.Memory.MemoryTimestamp"].Should().Be("record struct");
        var limited = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, Limit: 3, Package: "Acme.Widgets"), Token);
        limited.Items.Should().HaveCount(3);
        limited.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task WithoutProjectsTheNewestFrameworkIsReadAndRefOnlyPackagesTooAndTheNupkgIsCachedOnce()
    {
        var newest = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, "SearchToolset", Package: "Acme.Widgets"), Token);
        newest.Items.Should().ContainSingle().Which.Path.Should().Be("lib/net10.0/Harness.Core.dll");
        _ = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, "SearchToolset", Package: "Acme.Widgets"), Token);
        _feed
            .Requests.Count(url => url.EndsWith(".nupkg", StringComparison.Ordinal))
            .Should()
            .Be(1, "the .nupkg is kept in the NuGet cache");
        Directory
            .EnumerateFiles(Path.Combine(_root, "cache"), "acme.widgets.2.0.0.nupkg", SearchOption.AllDirectories)
            .Should()
            .ContainSingle();

        var references = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, "SearchToolset", Package: "Acme.Refs"), Token);
        references.Items.Should().ContainSingle().Which.Path.Should().Be("ref/net8.0/Harness.Core.dll");

        var tool = await Provider().ExecuteAsync(new(Capabilities.PackageTypes, Package: "Acme.Tool"), Token);
        tool.Error!.Message.Should().Contain("has no assemblies under lib/ or ref/");
    }

    [Fact]
    public async Task ADefinitionShowsTheTypeAsCSharpWithItsMembersAndDocumentation()
    {
        var provider = Provider();

        var record = (
            await provider.ExecuteAsync(
                new(Capabilities.PackageTypeDefinition, Package: "Acme.Widgets", Type: "ProviderRequest"),
                Token
            )
        ).Text;
        record.Should().Contain("// Acme.Widgets 2.0.0, lib/net10.0").And.Contain("namespace Harness.Core.Providers;");
        record.Should().Contain("public sealed record ProviderRequest : IEquatable<ProviderRequest>");
        record.Should().Contain("    public string Package { get; init; }");
        record
            .Should()
            .Contain(
                "    public ProviderRequest(string Capability, string Query = \"\", string Path = \"\", int Limit = 0"
            );
        record
            .Should()
            .Contain("    public bool Covers(string file);")
            .And.NotContain("PrintMembers")
            .And.NotContain("EqualityContract");

        var contract = (
            await provider.ExecuteAsync(
                new(
                    Capabilities.PackageTypeDefinition,
                    Package: "Acme.Widgets",
                    Type: "Harness.Core.Providers.IProvider"
                ),
                Token
            )
        ).Text;
        contract.Should().Contain("public interface IProvider : IAsyncDisposable");
        contract
            .Should()
            .Contain(
                "    Task<ProviderResult> ExecuteAsync(ProviderRequest request, CancellationToken cancellationToken = default);"
            );
        contract
            .Should()
            .Contain("    IReadOnlyList<CapabilityInfo> Capabilities();")
            .And.Contain("    string Name { get; }");

        var enumeration = (
            await provider.ExecuteAsync(
                new(Capabilities.PackageTypeDefinition, Package: "Acme.Widgets", Type: "agenteventkind"),
                Token
            )
        ).Text;
        enumeration.Should().Contain("public enum AgentEventKind\n{\n");

        var statics = (
            await provider.ExecuteAsync(
                new(Capabilities.PackageTypeDefinition, Package: "Acme.Widgets", Type: "SearchTools"),
                Token
            )
        ).Text;
        statics.Should().Contain("/// The built-in text and file search over ripgrep and fd");
        statics
            .Should()
            .Contain("public static class SearchTools")
            .And.Contain("    public const string ProviderName = \"search\";");
        statics.Should().Contain("    public static SearchToolset Detected(ProviderConfiguration search = default);");

        var value = (
            await provider.ExecuteAsync(
                new(Capabilities.PackageTypeDefinition, Package: "Acme.Widgets", Type: "MemoryTimestamp"),
                Token
            )
        ).Text;
        value
            .Should()
            .Contain("public readonly record struct MemoryTimestamp : ")
            .And.Contain("IComparable<MemoryTimestamp>");

        var missing = await provider.ExecuteAsync(
            new(Capabilities.PackageTypeDefinition, Package: "Acme.Widgets", Type: "SearchTool"),
            Token
        );
        missing
            .Error!.Message.Should()
            .Contain("type SearchTool not found in Acme.Widgets 2.0.0 (lib/net10.0); similar: ")
            .And.Contain("Harness.Core.Providers.SearchTools");
    }

    [Fact]
    public async Task AMissingPackageOrVersionIsAnErrorNamingTheSourcesAsked()
    {
        var package = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Missing"), Token);
        package.Error!.Message.Should().Contain("package Acme.Missing not found on public");

        var version = await Provider()
            .ExecuteAsync(new(Capabilities.PackageTypes, Package: "Acme.Widgets", Version: "9.9.9"), Token);
        version.Error!.Message.Should().Contain("public has no version 9.9.9 of Acme.Widgets");
    }

    [Fact]
    public async Task AMappedPrivateFeedIsTheOnlySourceAskedForItsPackagesWithItsCredentials()
    {
        Environment.SetEnvironmentVariable("HARNESS_TEST_PRIVATE_TOKEN", "s3cret");
        _feed.Answer(Private, Service("private.test"));
        _feed.Answer("https://private.test/flat/acme.widgets/index.json", """{"versions":["5.0.0"]}""");
        _feed.Answer(
            "https://private.test/flat/acme.widgets/5.0.0/acme.widgets.nuspec",
            """
            <?xml version="1.0" encoding="utf-8"?>
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata>
              <id>Acme.Widgets</id><version>5.0.0</version><authors>Acme Inc.</authors><description>Internal widgets.</description>
              <dependencies><group targetFramework="net8.0"><dependency id="Acme.Core" version="5.0.0" /></group></dependencies>
            </metadata></package>
            """
        );
        _feed.Answer(
            "https://private.test/query?q=widgets&take=21&prerelease=false&semVerLevel=2.0.0",
            """{"data":[{"id":"Acme.Internal","version":"5.0.0","description":"Internal.","totalDownloads":3}]}"""
        );
        NuGetConfig(
            $"""<clear /><add key="public" value="{Public}" /><add key="private" value="{Private}" />""",
            """
            <packageSourceMapping>
              <packageSource key="private"><package pattern="Acme.*" /></packageSource>
              <packageSource key="public"><package pattern="*" /></packageSource>
            </packageSourceMapping>
            <packageSourceCredentials>
              <private><add key="Username" value="build" /><add key="ClearTextPassword" value="%HARNESS_TEST_PRIVATE_TOKEN%" /></private>
            </packageSourceCredentials>
            """
        );

        var info = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token);

        info.Error.Should().BeNull();
        info.Text.Should()
            .StartWith("Acme.Widgets 5.0.0 (source: private)\n")
            .And.Contain("Authors: Acme Inc.\n")
            .And.Contain("  net8.0: Acme.Core 5.0.0\n");
        _feed
            .Requests.Should()
            .NotContain(
                url => url.StartsWith("https://feed.test/flat/acme.widgets", StringComparison.Ordinal),
                "mapping sends Acme.* to private only"
            );
        _feed
            .Authorized("https://private.test/flat/acme.widgets/index.json")
            .Should()
            .Be("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("build:s3cret")));
        _feed.Authorized("https://feed.test/v3/index.json").Should().BeEmpty("public has no credentials");

        var search = await Provider().ExecuteAsync(new(Capabilities.PackageSearch, "widgets"), Token);
        search
            .Items.Select(item => item.Name)
            .Should()
            .Equal(["Acme.Internal"], "public's Acme.* answers come from private only under the mapping");
    }

    [Fact]
    public async Task ClearedSourcesAreNotAskedAndAMappingWithoutAMatchNamesItsFile()
    {
        NuGetConfig(
            $"""<clear /><add key="private" value="{Private}" />""",
            """<packageSourceMapping><packageSource key="private"><package pattern="Internal.*" /></packageSource></packageSourceMapping>"""
        );

        var result = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token);

        result
            .Error!.Message.Should()
            .Contain("package source mapping in ")
            .And.Contain("nuget.config gives Acme.Widgets no source");
        _feed.Requests.Should().BeEmpty("nuget.org and the user-level file were cleared");
    }

    [Fact]
    public async Task OfflineReadsTheCacheOnlyAndSwitchedOffReadsNothing()
    {
        var offline = await Provider(offline: true)
            .ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token);
        offline.Error!.Message.Should().Contain("HARNESS_NUGET_OFFLINE");
        _feed.Requests.Should().BeEmpty();

        (await Provider().ExecuteAsync(new(Capabilities.PackageTypes, Package: "Acme.Widgets"), Token))
            .Error.Should()
            .BeNull();
        (await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token))
            .Error.Should()
            .BeNull();
        var asked = _feed.Requests.Count;
        var cached = await Provider(offline: true)
            .ExecuteAsync(new(Capabilities.PackageInfo, Package: "Acme.Widgets"), Token);
        cached.Text.Should().StartWith("Acme.Widgets 2.0.0 (source: public)");
        (await Provider(offline: true).ExecuteAsync(new(Capabilities.PackageTypes, Package: "Acme.Widgets"), Token))
            .Items.Should()
            .NotBeEmpty();
        _feed.Requests.Should().HaveCount(asked, "offline answers come from the cache");

        var off = Provider(enabled: false);
        (await off.ExecuteAsync(new(Capabilities.PackageSearch, "widgets"), Token))
            .Error!.Message.Should()
            .Contain("[architecture.packages] enabled = false");
        (await off.HealthAsync(false, Token)).State.Should().Be("unavailable");
        _feed.Requests.Should().HaveCount(asked);
    }

    [Fact]
    public async Task ARestoredCopyInTheGlobalPackagesFolderIsReadWithoutADownload()
    {
        var restored = Path.Combine(_root, "global", "acme.widgets", "2.0.0");
        Directory.CreateDirectory(Path.Combine(restored, "lib", "netstandard2.0"));
        await File.WriteAllTextAsync(Path.Combine(restored, ".nupkg.metadata"), "{}", Token);
        await File.WriteAllBytesAsync(
            Path.Combine(restored, "lib", "netstandard2.0", "Harness.Core.dll"),
            Assembly(),
            Token
        );

        var result = await Provider(globalPackages: Path.Combine(_root, "global"))
            .ExecuteAsync(new(Capabilities.PackageTypes, "SearchToolset", Package: "Acme.Widgets"), Token);

        result.Items.Should().ContainSingle().Which.Path.Should().Be("lib/netstandard2.0/Harness.Core.dll");
        _feed.Requests.Should().NotContain(url => url.EndsWith(".nupkg", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFrameworkFolderIsTheNearestCompatibleOneElseTheNewest()
    {
        string[] folders = ["net462", "netstandard2.0", "netstandard2.1", "net6.0", "net8.0", "net8.0-windows7.0"];
        PackageFrameworks.Choose(folders, [PackageFrameworks.Parse("net7.0")!]).Should().Be("net6.0");
        PackageFrameworks
            .Choose(folders, [PackageFrameworks.Parse("net8.0-windows")!])
            .Should()
            .Be("net8.0-windows7.0");
        PackageFrameworks.Choose(folders, [PackageFrameworks.Parse("net48")!]).Should().Be("net462");
        PackageFrameworks.Choose(folders, [PackageFrameworks.Parse("netstandard2.0")!]).Should().Be("netstandard2.0");
        PackageFrameworks.Choose(folders, [PackageFrameworks.Parse("netcoreapp3.1")!]).Should().Be("netstandard2.1");
        PackageFrameworks.Choose(folders, []).Should().Be("net8.0");
        PackageFrameworks.Choose(["portable-net45+win8"], []).Should().Be("portable-net45+win8");
        PackageFrameworks.Parse("net472")!.Family.Should().Be(TargetFramework.Framework);
    }

    private NuGetPackageProvider Provider(bool offline = false, bool enabled = true, string globalPackages = "") =>
        new(
            PackageTools.ProviderName,
            Repository,
            new(Path.Combine(_root, "config.toml"), "", enabled, offline, globalPackages, _http)
        );

    private void NuGetConfig(string sources, string extra = "") =>
        File.WriteAllText(
            Path.Combine(Repository, "nuget.config"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>{sources}</packageSources>
              {extra}
            </configuration>
            """
        );

    private static string Service(string host) =>
        $$"""
            {"version":"3.0.0","resources":[
              {"@id":"https://{{host}}/flat/","@type":"PackageBaseAddress/3.0.0"},
              {"@id":"https://{{host}}/query","@type":["SearchQueryService","SearchQueryService/3.0.0-beta"]},
              {{(
                host is "feed.test"
                    ? """{"@id":"https://feed.test/registration/","@type":"RegistrationsBaseUrl/3.6.0"},{"@id":"https://feed.test/vulnerabilities/index.json","@type":"VulnerabilityInfo/6.7.0"}"""
                    : """{"@id":"https://x/","@type":"Other"}"""
            )}}
            ]}
            """;

    /// <summary>A real assembly with records, interfaces, enums, structs and static classes, and its documentation.</summary>
    private static byte[] Assembly() => File.ReadAllBytes(typeof(ProviderRequest).Assembly.Location);

    /// <summary>A .nupkg: the assembly (with its XML documentation) under lib/ and ref/ for each framework.</summary>
    private static byte[] Package(string[] lib, string[] reference)
    {
        var assembly = Assembly();
        var documentation = Path.ChangeExtension(typeof(ProviderRequest).Assembly.Location, ".xml");
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, byte[] content)
            {
                using var stream = archive.CreateEntry(path).Open();
                stream.Write(content);
            }

            Add("acme.nuspec", Encoding.UTF8.GetBytes("<package><metadata><id>Acme</id></metadata></package>"));
            foreach (var (kind, folder) in lib.Select(f => ("lib", f)).Concat(reference.Select(f => ("ref", f))))
            {
                Add($"{kind}/{folder}/Harness.Core.dll", assembly);
                Add($"{kind}/{folder}/Harness.Core.xml", File.ReadAllBytes(documentation));
            }
        }

        return output.ToArray();
    }

    /// <summary>Answers recorded bodies by URL (404 for the rest) and records what was asked, with its credentials.</summary>
    private sealed class FakeFeed : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _answers = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _authorizations = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public void Answer(string url, string body) => _answers[url] = Encoding.UTF8.GetBytes(body);

        public void Answer(string url, byte[] body) => _answers[url] = body;

        public string Authorized(string url)
        {
            lock (Requests)
            {
                return _authorizations.GetValueOrDefault(url, "");
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Requests)
            {
                Requests.Add(url);
                _authorizations[url] = request.Headers.Authorization?.ToString() ?? "";
            }

            return Task.FromResult(
                _answers.TryGetValue(url, out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound)
            );
        }
    }
}
