using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Workspaces;
using Harness.Integration.Providers;
using Harness.Integration.Sync;
using Harness.Web;
using Xunit;

namespace Harness.Integration.Web;

public sealed class UiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DefaultPortHelpAndExplicitAddressStartTheInstalledUi()
    {
        UiHost.DefaultAddress.Should().Be("127.0.0.1:17477");
        using var fixture = await SyncFixture.CreateAsync();
        var help = await fixture.ProcessAsync("dotnet", [UiFixture.CliPath, "ui", "--help"]);
        help.Code.Should().Be(0, help.Error);
        help.Output.Should().Contain("127.0.0.1:17477").And.Contain("--no-open");
        var bundle = Path.Combine(fixture.DirectoryRoot, "ui-bundle");
        Directory.CreateDirectory(bundle);
        await File.WriteAllTextAsync(
            Path.Combine(bundle, "index.html"),
            "<html><script src=\"main.js\"></script></html>",
            Token
        );
        await File.WriteAllTextAsync(Path.Combine(bundle, "main.js"), new string('a', 120), Token);
        await using var server = await UiFixture.StartAsync(fixture, address: "127.0.0.1:0", uiBundle: bundle);
        server.Client.BaseAddress!.Port.Should().BeGreaterThan(0);
        var response = await server.Client.GetAsync("/", Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(Token)).Should().Contain("main.js");
        response
            .Headers.GetValues("Content-Security-Policy")
            .Should()
            .ContainSingle()
            .Which.Should()
            .Be(UiBundleAssets.ContentSecurityPolicy);
        response.Headers.GetValues("X-Content-Type-Options").Should().ContainSingle().Which.Should().Be("nosniff");
        foreach (var asset in new[] { "main.js", "logo.svg", "favicon.png", "apple-touch-icon.png" })
        {
            using var content = await server.Client.GetAsync(asset, Token);
            content.StatusCode.Should().Be(HttpStatusCode.OK, asset);
            content.Content.Headers.ContentLength.Should().BeGreaterThan(100);
        }
        var docs = await ReadAsync(server.Client, "/api/docs");
        docs["docs"]!.AsArray().Should().HaveCount(2);
        docs["docs"]![0]!["Name"]!.GetValue<string>().Should().Be("guide");
        var guide = await ReadAsync(server.Client, "/api/docs/guide");
        guide["body"]!.GetValue<string>().Should().NotContain(":7477");
        var all = string.Join(
            '\n',
            UiAssets.Documents.Select(d =>
                System.Text.Encoding.UTF8.GetString(UiAssets.Read("Documentation/" + d.File))
            )
        );
        all.Should().Contain(":17477").And.NotContain(":7477");
    }

    [Fact]
    public async Task WithoutAddrTheListenerBindsTheConfiguredDefault()
    {
        // A free port of its own through HARNESS_UI_ADDR: the developer's harness ui keeps 17477.
        var port = FreePort.Next();
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(
            fixture,
            address: null,
            environment: new Dictionary<string, string> { [UiHost.AddressVariable] = "127.0.0.1:" + port }
        );
        server.Client.BaseAddress!.Port.Should().Be(port);
        using var response = await server.Client.GetAsync("/api/docs", Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("0.0.0.0:17477")]
    [InlineData("example.com:17477")]
    [InlineData("127.0.0.1:99999")]
    [InlineData("localhost:17477/path")]
    public void NonLoopbackAndMalformedListenerAddressesAreRejected(string address) =>
        FluentActions.Invoking(() => UiHost.ParseAddress(address)).Should().Throw<ArgumentException>();

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("localhost")]
    [InlineData("[::1]")]
    public void LoopbackHostsAreRecognized(string host) => UiHost.IsLoopback(host).Should().BeTrue();

    [Fact]
    public async Task HostAndTraversalChecksRunBeforeServingAssetsOrApiContent()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(fixture);
        foreach (var path in new[] { "/", "/main.js", "/api/machine", "/api/docs" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "evil.example";
            using var response = await server.Client.SendAsync(request, Token);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await response.Content.ReadAsStringAsync(Token)).Should().Contain("only loopback hosts");
        }
        foreach (
            var path in new[]
            {
                "/%2e%2e/config.toml",
                "/%252e%252e/config.toml",
                "/..%5cconfig.toml",
                "/Documentation/guide.md",
                "/api/unknown",
            }
        )
        {
            using var response = await server.Client.GetAsync(path, Token);
            response.IsSuccessStatusCode.Should().BeFalse(path);
        }
        var projects = await ReadAsync(server.Client, "/api/projects");
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        foreach (var at in new[] { "../global/config.toml:1", "/etc/passwd:1", "C:/Windows/win.ini:1" })
        {
            using var response = await server.Client.GetAsync(
                $"/api/projects/{id}/snippet?at={Uri.EscapeDataString(at)}",
                Token
            );
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        // only the endpoints that start providers or ask package sources again need harness ui's own header; coupling
        // reads Git alone
        foreach (var endpoint in new[] { "architecture", "health?probe=1", "packages?refresh=1&packages=A@1.0.0" })
        {
            using var response = await server.Client.GetAsync($"/api/projects/{id}/{endpoint}", Token);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task ReadRoutesAreIndependentlyAvailableAndNeverLaunchConfiguredProviders()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "example.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""
        );
        fixture.Write("a.cs", "public sealed class Example { }\n");
        fixture.Write(
            ".harness/config.toml",
            "[providers.must-not-start]\ntype = 'harness'\ncommand = 'missing-provider-ui-sentinel'\n"
        );
        await fixture.CommitAsync("web fixture");
        var workspaceStore = new WorkspaceStore(fixture.Lifecycle.GlobalConfigurationPath, fixture.Lifecycle.Registry);
        var registered = fixture.Lifecycle.Registry.Load()["projects"]![0]!["id"]!.GetValue<string>();
        await workspaceStore.CreateAsync("web", Token);
        await workspaceStore.JoinAsync("web", [registered], Token);
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ReadAsync(server.Client, "/api/projects");
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        foreach (
            var endpoint in new[]
            {
                "summary",
                "health",
                "report",
                "providers",
                "hooks",
                "memories",
                "proposals",
                "tasks",
                "blueprints",
                "tasks/TASK-9999/events",
                "tasks/TASK-9999/sessions",
                "tasks-next-id",
                "blueprints-next-id",
                "trends?days=7",
                "task-proposals",
                "blueprint-proposals",
                "arch-proposals",
                "applies",
                "stack",
                "structure",
                "complexity",
                "snippet?at=a.cs:1",
            }
        )
        {
            await ReadAsync(server.Client, $"/api/projects/{id}/{endpoint}");
        }
        foreach (
            var endpoint in new[]
            {
                "dependencies",
                "issues",
                "duplicates",
                "stack",
                "system",
                "findings",
                "adoption?library=repository",
                "snippet?at=repository:%20a.cs:1",
            }
        )
        {
            await ReadAsync(server.Client, "/api/workspaces/web/" + endpoint);
        }
        foreach (
            var path in new[]
            {
                "/api/workspaces",
                "/api/machine",
                "/api/activity",
                "/api/stacks",
                "/api/knowledge?level=user",
                "/api/search?q=repo",
                "/api/workspaces/discover?folder=" + Uri.EscapeDataString(fixture.DirectoryRoot),
            }
        )
        {
            await ReadAsync(server.Client, path);
        }
        var responses = await Task.WhenAll(
            Enumerable.Range(0, 12).Select(_ => server.Client.GetAsync("/api/projects", Token))
        );
        foreach (var response in responses)
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Dispose();
        }
        using var invalidDays = await server.Client.GetAsync($"/api/projects/{id}/report?days=0", Token);
        invalidDays.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task EveryCycleEvidenceEntryOfATypeScriptFixtureOpensItsSnippet()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write("package.json", """{"name":"web","private":true}""");
        fixture.Write("src/one/a.ts", "import '../two/b';\n");
        fixture.Write("src/two/b.ts", "import '../one/a';\n");
        await fixture.CommitAsync("cycle fixture");
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ReadAsync(server.Client, "/api/projects");
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        var structure = await ReadAsync(server.Client, $"/api/projects/{id}/structure");
        var evidence = structure["findings"]!
            .AsArray()
            .Where(finding => finding!["kind"]!.GetValue<string>() is "cycle")
            .SelectMany(finding => finding!["evidence"]!.AsArray().Select(e => e!.GetValue<string>()))
            .ToArray();
        evidence.Should().NotBeEmpty();
        foreach (var at in evidence)
        {
            using var response = await server.Client.GetAsync(
                $"/api/projects/{id}/snippet?at={Uri.EscapeDataString(at)}",
                Token
            );
            response
                .StatusCode.Should()
                .Be(HttpStatusCode.OK, at + ": " + await response.Content.ReadAsStringAsync(Token));
        }
    }

    /// <summary>
    /// The structure answer says whether there is C# code the side effects measuring would read (TASK-0302), whatever
    /// the main language and with no readable project too.
    /// </summary>
    [Fact]
    public async Task TheStructureSaysWhetherThereIsCsharpCodeToMeasure()
    {
        using var fixture = await SyncFixture.CreateAsync();
        File.Delete(Path.Combine(fixture.Root, "a.cs"));
        File.Delete(Path.Combine(fixture.Root, "b.cs"));
        // test and vendored C# is not measured
        fixture.Write("tests/StoreTests.cs", "class StoreTests;");
        fixture.Write("vendor/Vendored.cs", "class Vendored;");
        await fixture.CommitAsync("no C# of its own");
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ReadAsync(server.Client, "/api/projects");
        var path = $"/api/projects/{projects["projects"]![0]!["id"]!.GetValue<string>()}/structure";
        async Task<(bool, string)> AnswerAsync()
        {
            var answer = await ReadAsync(server.Client, path);
            return (answer["has_csharp"]!.GetValue<bool>(), answer["language"]!.GetValue<string>());
        }

        (await AnswerAsync()).Should().Be((false, ""));

        // a C# file with no project to read it by
        fixture.Write("tools/Loose.cs", "class Loose;");
        await fixture.CommitAsync("a loose C# file");
        (await AnswerAsync()).Should().Be((true, ""));

        File.Delete(Path.Combine(fixture.Root, "tools/Loose.cs"));
        fixture.Write("package.json", """{"name":"web","private":true}""");
        fixture.Write("src/one/a.ts", "export const a = 1;\n");
        await fixture.CommitAsync("TypeScript only");
        (await AnswerAsync()).Should().Be((false, "typescript"));

        fixture.Write("backend/Store.cs", "class Store;");
        await fixture.CommitAsync("a C# backend");
        (await AnswerAsync()).Should().Be((true, "typescript"));
    }

    /// <summary>
    /// The projects list once every project was read: the list waits a second at most, and one that takes longer, as on
    /// a busy machine, is "checking" until a later list, or after a change still as it was before. So
    /// <paramref name="shown"/> says what the first project has to show by then.
    /// </summary>
    internal static async Task<JsonNode> ProjectsAsync(HttpClient client, Func<JsonNode, bool>? shown = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (true)
        {
            var projects = await ReadAsync(client, "/api/projects");
            var all = projects["projects"]!.AsArray();
            if (
                all.All(one => (string?)one!["live"]!["state"] is not "checking") && shown?.Invoke(all[0]!) is not false
            )
            {
                return projects;
            }

            await Task.Delay(50, limit.Token);
        }
    }

    internal static async Task<JsonNode> ReadAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path + ": " + body);
        return JsonNode.Parse(body)!;
    }

    [Fact]
    public async Task AProvidersStatisticsCountItsQueryTypesByResultAndADisabledProviderHasNone()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            ".harness/config.toml",
            "[providers.lazy]\ntype = 'harness'\ncommand = 'dotnet'\n\n[providers.off]\ntype = 'harness'\ncommand = 'dotnet'\nenabled = false\n"
        );
        var now = DateTimeOffset.UtcNow;
        using (var database = fixture.Database())
        {
            var store = new Harness.Infrastructure.Telemetry.TelemetryStore(database);
            store.RecordProvider(new(now, "lazy", "code.callers", "Run", 2, 40, 12, false), Token);
            store.RecordProvider(new(now, "lazy", "code.callers", "Gone", 0, 40, 8, false, "symbol not found"), Token);
            store.RecordProvider(
                new(now, "lazy", "code.callers", "Run", 0, 0, 0, false, "no index", Skipped: true),
                Token
            );
            store.RecordProvider(new(now, "lazy", "harness:workspace.load", "a.slnx", 0, 10, 900, false), Token);
        }

        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ReadAsync(server.Client, "/api/projects");
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        var stats = await ReadAsync(server.Client, $"/api/projects/{id}/provider-stats?provider=lazy&days=7");
        stats["days"]!.GetValue<int>().Should().Be(7);
        var kinds = stats["kinds"]!.AsArray();
        kinds
            .Select(k => k!["kind"]!.GetValue<string>())
            .Should()
            .Equal(new List<string> { "code.callers", "harness:workspace.load" });
        kinds[0]!["results"]!["items"]!.GetValue<int>().Should().Be(1);
        kinds[0]!["results"]!["not_found"]!.GetValue<int>().Should().Be(1);
        kinds[0]!["calls"]!.GetValue<int>().Should().Be(2, "a skipped question is no call");
        kinds[0]!["results"]!["skipped"]!.GetValue<int>().Should().Be(1);
        kinds[0]!["skip_reason"]!.GetValue<string>().Should().Be("no index");
        stats["recent"]![1]!["result"]!.GetValue<string>().Should().Be("skipped");
        stats["recent"]![1]!["error"].Should().BeNull();
        stats["recent"]![1]!["reason"]!.GetValue<string>().Should().Be("no index");
        kinds[1]!["internal"]!.GetValue<bool>().Should().BeTrue();
        kinds[1]!["median_ms"]!.GetValue<long>().Should().Be(900);
        stats["series"]!.AsArray().Sum(s => s!["calls"]!.GetValue<int>()).Should().Be(4);
        stats["recent"]!.AsArray().Should().HaveCount(4);
        stats["recent"]![0]!["kind"]!.GetValue<string>().Should().Be("harness:workspace.load");
        var capabilities = (await ReadAsync(server.Client, $"/api/projects/{id}/providers"))["providers"]!
            .AsArray()
            .First(p => p!["name"]!.GetValue<string>() == "lazy")!["capabilities"]!.AsArray();
        capabilities.Should().NotContain(c => c!["capability"]!.GetValue<string>().StartsWith("harness:"));
        using var disabled = await server.Client.GetAsync($"/api/projects/{id}/provider-stats?provider=off", Token);
        disabled.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task OnlyAnExplicitTrustedProbeStartsTheProviderProcess()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var marker = Path.Combine(fixture.DirectoryRoot, "provider-started");
        fixture.Write(
            ".harness/config.toml",
            $"[providers.lazy]\ntype = 'harness'\ncommand = 'dotnet'\ntimeout_ms = 2000\nargs = [{JsonSerializer.Serialize(ProviderFixture.Worker)}, 'descendant', {JsonSerializer.Serialize(marker)}]\n"
        );
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ReadAsync(server.Client, "/api/projects");
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        var providers = await ReadAsync(server.Client, $"/api/projects/{id}/providers");
        providers["providers"]![0]!["name"]!.GetValue<string>().Should().Be("lazy");
        await ReadAsync(server.Client, $"/api/projects/{id}/health");
        File.Exists(marker).Should().BeFalse();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/projects/{id}/health?probe=1");
        request.Headers.Add("X-Harness-UI", "1");
        using var response = await server.Client.SendAsync(request, Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var health = JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!;
        health["probed"]!.GetValue<bool>().Should().BeTrue();
        health["healthy"]!.GetValue<bool>().Should().BeFalse();
        File.Exists(marker).Should().BeTrue();
    }

    [Fact]
    public async Task ExistingReadStateIsNotCreatedOrMigratedAndMachineMetadataExcludesTokens()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Sql("DELETE FROM schema_migrations WHERE version=32");
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Global, "telemetry.json"),
            """{"enabled":true,"endpoint":"https://telemetry.invalid","token":"must-stay-private","projects":{}}""",
            Token
        );
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = await ProjectsAsync(server.Client);
        var id = projects["projects"]![0]!["id"]!.GetValue<string>();
        projects["projects"]![0]!["live"]!["state"]!.GetValue<string>().Should().Be("schema_outdated");
        using var tasks = await server.Client.GetAsync($"/api/projects/{id}/tasks", Token);
        tasks.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var machine = await ReadAsync(server.Client, "/api/machine");
        machine.ToJsonString().Should().NotContain("must-stay-private").And.NotContain("\"token\"");
        await ReadAsync(server.Client, "/api/knowledge?level=user");
        File.Exists(Path.Combine(fixture.Global, "knowledge", "user.db")).Should().BeFalse();
        using var db = HarnessDatabase.OpenReadOnly(fixture.DatabasePath);
        using var connection = db.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(version) FROM schema_migrations";
        Convert
            .ToInt32(await command.ExecuteScalarAsync(Token), System.Globalization.CultureInfo.InvariantCulture)
            .Should()
            .Be(31);
    }

    [Fact]
    public async Task ComplexityDistributionCountsEveryFunctionWithItsLanguagesThresholds()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "example.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""
        );
        fixture.Write(
            "Router.cs",
            "namespace Example;\npublic class Router\n{\n    public int Route(int a)\n    {\n"
                + string.Concat(Enumerable.Repeat("        if (a > 0) { a--; }\n", 13))
                + "        return a;\n    }\n\n    public int One(int a) => a;\n\n    public int Two(int a) => a;\n}\n"
        );
        fixture.Write(
            "web/app.ts",
            "export function busy(a: number) {\n  if (a > 0 && a < 9) { return 1; }\n  return 0;\n}\n"
        );
        fixture.Write(
            ".harness/config.toml",
            "[architecture.complexity]\nlanguages = ['csharp', 'typescript']\n[architecture.complexity.typescript]\nwarn = 31\n"
        );
        await fixture.CommitAsync("complexity");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (await ReadAsync(server.Client, "/api/projects"))["projects"]![0]!["id"]!.GetValue<string>();

        var languages = (await ReadAsync(server.Client, $"/api/projects/{id}/complexity"))["languages"]!.AsArray();

        languages.Select(language => language!["language"]!.GetValue<string>()).Should().Equal("csharp", "typescript");
        var csharp = languages[0]!;
        csharp["thresholds"]!.ToJsonString().Should().Be("""{"note":11,"warn":21,"problem":51}""");
        csharp["functions"]!.GetValue<int>().Should().Be(3);
        csharp["max"]!.GetValue<int>().Should().Be(14);
        csharp["measured"]!.GetValue<int>().Should().Be(0);
        csharp["bins"]!
            .ToJsonString()
            .Should()
            .Be("""[{"from":1,"to":5,"count":2},{"from":6,"to":10,"count":0},{"from":11,"to":15,"count":1}]""");
        csharp["top"]![0]!["complexity"]!.GetValue<int>().Should().Be(14);
        csharp["files"]!.AsObject().Should().NotBeEmpty();
        var script = languages[1]!;
        script["thresholds"]!["warn"]!.GetValue<int>().Should().Be(31);
        script["bins"]!.ToJsonString().Should().Be("""[{"from":1,"to":5,"count":1}]""");
        script["files"]!["web/app.ts"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task ComplexityDistributionIncludesScriptWithoutALanguagesSetting()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "web/app.ts",
            "export function busy(a: number) {\n  if (a > 0 && a < 9) { return 1; }\n  return 0;\n}\n"
        );
        await fixture.CommitAsync("script complexity");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (await ReadAsync(server.Client, "/api/projects"))["projects"]![0]!["id"]!.GetValue<string>();

        var languages = (await ReadAsync(server.Client, $"/api/projects/{id}/complexity"))["languages"]!.AsArray();

        var script = languages.Should().ContainSingle(l => l!["language"]!.GetValue<string>() == "typescript").Which!;
        script["files"]!["web/app.ts"]!.GetValue<int>().Should().Be(3);
    }

    [Fact]
    public async Task ComplexityListsDartFunctionsWithTheirOwnThresholds()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write("pubspec.yaml", "name: shop\n");
        fixture.Write(
            "lib/cart.dart",
            "class Cart {\n  int total(int? tax) => tax == null ? 0 : tax;\n  bool get empty => true;\n}\n"
        );
        fixture.Write("lib/cart.g.dart", "int generated(int a) => a > 0 ? a : 0;\n");
        fixture.Write(".harness/config.toml", "[architecture.complexity.dart]\nnote = 2\n");
        await fixture.CommitAsync("dart complexity");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (await ReadAsync(server.Client, "/api/projects"))["projects"]![0]!["id"]!.GetValue<string>();

        var languages = (await ReadAsync(server.Client, $"/api/projects/{id}/complexity"))["languages"]!.AsArray();

        var dart = languages.Should().ContainSingle(l => l!["language"]!.GetValue<string>() == "dart").Which!;
        dart["functions"]!.GetValue<int>().Should().Be(2);
        dart["thresholds"]!.ToJsonString().Should().Be("""{"note":2,"warn":21,"problem":51}""");
        dart["top"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).Should().Equal("Cart.total", "Cart.empty");
    }

    [Fact]
    public async Task FindingsReuseTheRequestsArchitectureReadWithoutReopeningFiles()
    {
        using var fixture = await SyncFixture.CreateAsync();
        fixture.Write(
            "example.csproj",
            """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"""
        );
        await fixture.CommitAsync("cached architecture");
        var id = fixture.Lifecycle.Registry.Load()["projects"]![0]!["id"]!.GetValue<string>();
        var member = new Harness.Core.Workspaces.WorkspaceMember("repository", id, fixture.Root, fixture.DatabasePath);
        var reader = new ArchitectureReader([member]);
        var read = await reader.ProjectAsync(member, null, true, Token);
        var repo = await reader.RepositoryAsync(member, Token);
        var reads = repo.PhysicalReads;
        using var database = fixture.Database();
        var findings = await new FindingSets(
            fixture.Root,
            id,
            database,
            fixture.Lifecycle.GlobalConfigurationPath,
            fixture.Lifecycle.Registry,
            read
        ).ReadAsync("project", Token);
        findings.Groups.Should().ContainSingle();
        repo.PhysicalReads.Should().Be(reads);
        repo.Read("example.csproj").Should().Contain("net10.0");
        repo.PhysicalReads.Should().Be(reads);
    }
}
