using System.Globalization;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A provider's statistics (Tools &amp; providers › its card › Statistics, TASK-0265): per query type its calls by result,
/// durations and last call, the agents' questions apart from harness's own calls, calls per day stacked by result and
/// filterable by query type, the recent calls; a provider without calls says so; the UI checks with it open.
/// </summary>
public sealed class ProviderStatsTests
{
    private const string Root = "/api/projects/prj_fixture";

    private const string Providers = """
        {"languages":["csharp"],
         "providers":[
           {"name":"roslyn-backed-mcp","type":"mcp","command":"dnx","enabled":true,"pack":"roslyn-backed-mcp",
            "capabilities":[{"capability":"code.callers","declared":true,"metrics":{"calls":12,"errors":1,"error_rate":0.08}}]},
           {"name":"old","type":"mcp","command":"old","enabled":false,"inactive":"disabled"}],
         "architecture":[]}
        """;

    private static string Day(int ago) =>
        DateTime.UtcNow.Date.AddDays(-ago).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Stats =>
        $$"""
        {"provider":"roslyn-backed-mcp","days":30,"results":["items","truncated","ok","empty","not_found","error","timeout","skipped"],
         "kinds":[
           {"kind":"code.callers","internal":false,"calls":12,"results":{"items":9,"empty":2,"not_found":1},"average_items":3.5,"average_bytes":2048,"median_ms":120,"p95_ms":900,"sampled":12,"last":"{{Day(
            0
        )}}T10:00:00.000Z"},
           {"kind":"code.impact","internal":false,"calls":2,"results":{"truncated":1,"timeout":1},"average_items":20,"average_bytes":40000,"median_ms":15000,"p95_ms":30000,"sampled":2,"last":"{{Day(
            1
        )}}T09:00:00.000Z"},
           {"kind":"harness:workspace.load","internal":true,"calls":1,"results":{"ok":1},"average_items":0,"average_bytes":300,"median_ms":42000,"p95_ms":42000,"sampled":1,"last":"{{Day(
            2
        )}}T08:00:00.000Z"},
           {"kind":"harness:sync.arch.duplicates","internal":true,"calls":0,"results":{"skipped":4},"average_items":0,"average_bytes":0,"median_ms":0,"p95_ms":0,"sampled":0,"last":null,"skip_reason":"{{NoIndex}}"}],
         "series":[
           {"day":"{{Day(0)}}","kind":"code.callers","result":"items","calls":9},
           {"day":"{{Day(0)}}","kind":"code.callers","result":"empty","calls":2},
           {"day":"{{Day(1)}}","kind":"code.callers","result":"not_found","calls":1},
           {"day":"{{Day(1)}}","kind":"code.impact","result":"truncated","calls":1},
           {"day":"{{Day(1)}}","kind":"code.impact","result":"timeout","calls":1},
           {"day":"{{Day(2)}}","kind":"harness:workspace.load","result":"ok","calls":1},
           {"day":"{{Day(2)}}","kind":"harness:sync.arch.duplicates","result":"skipped","calls":3},
           {"day":"{{Day(3)}}","kind":"harness:sync.arch.duplicates","result":"skipped","calls":1}],
         "recent":[
           {"at":"{{Day(
            0
        )}}T10:00:00.000Z","kind":"code.callers","query":"App.Core.Service.Run","result":"items","items":3,"duration_ms":120,"error":null},
           {"at":"{{Day(
            1
        )}}T09:00:00.000Z","kind":"code.impact","query":"App.Core.Service.ALongMemberNameThatKeepsGoingAndGoingUntilItWrapsOnANarrowScreen(System.String, System.Int32)","result":"timeout","items":0,"duration_ms":30000,"error":"the call timed out after 30 s"},
           {"at":"{{Day(
            2
        )}}T08:00:00.000Z","kind":"harness:workspace.load","query":"App.slnx","result":"ok","items":0,"duration_ms":42000,"error":null},
           {"at":"{{Day(
            2
        )}}T07:00:00.000Z","kind":"harness:sync.arch.duplicates","query":"","result":"skipped","items":0,"duration_ms":0,"error":null,"reason":"{{NoIndex}}"}],
         "sampled_since":"{{Day(2)}}T08:00:00.000Z"}
        """;

    private const string NoIndex =
        "this repository is not known to codebase-memory (/work/app) — index the repository once";

    private const string Empty = """
        {"provider":"roslyn-backed-mcp","days":30,"results":["items"],"kinds":[],"series":[],"recent":[],"sampled_since":null}
        """;

    private static FixtureApi Api(string stats)
    {
        var api = new FixtureApi();
        api.Answers[Root + "/providers"] = Providers;
        api.Answers[Root + "/provider-stats"] = stats;
        return api;
    }

    private static async Task<(Window Window, FixtureApi Api, ProviderCard Card)> OpenAsync(
        string stats,
        int width = 1280,
        int height = 800
    )
    {
        var api = Api(stats);
        var (window, _, model) = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            address: "#/p/prj_fixture/agents/tools"
        );
        await Ui.UntilAsync(() => model.Page is ProjectPage { Body: AgentsViewModel { Tools.HasContent: true } });
        Ui.Settle();
        var card = ((AgentsViewModel)((ProjectPage)model.Page!).Body!).Tools.Used.Single();
        var expander = window.GetVisualDescendants().OfType<Expander>().Single(e => e.Name == "ProviderStats");
        expander.IsExpanded = true;
        await Ui.UntilAsync(() => !card.Stats.HasNote || card.Stats.Note != "Loading…");
        Ui.Settle();
        return (window, api, card);
    }

    [Fact]
    public Task StatisticsShowQueryTypesByResultAChartByDayAndTheRecentCalls() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, card) = await OpenAsync(Stats);
            var stats = card.Stats;

            api.GetsWithQuery.Should().Contain(Root + "/provider-stats?provider=roslyn-backed-mcp&days=30");
            stats.HasNote.Should().BeFalse();
            stats.AgentKinds.Select(k => k.Name).Should().Equal(new List<string> { "callers", "impact" });
            stats.AgentKinds[0].ResultsLine.Should().Be("9 with items · 2 empty · 1 not found");
            stats.AgentKinds[0].Timing.Should().Be("median 120 ms · p95 900 ms");
            stats.AgentKinds[0].Size.Should().Be("3.5 items · 2 KB on average");
            stats.AgentKinds[0].Failing.Should().BeTrue();
            stats.AgentKinds[1].Timing.Should().Be("median 15 s · p95 30 s");
            stats
                .HarnessKinds.Select(k => k.Name)
                .Should()
                .Equal(new List<string> { "workspace.load", "sync.arch.duplicates" });

            // what harness did not ask is no failure and has no duration: only its count and why (TASK-0324)
            var skipped = stats.HarnessKinds[1];
            (skipped.CallsText, skipped.ResultsLine, skipped.Details, skipped.Failing)
                .Should()
                .Be(("0 calls", "4 skipped", "not asked", false));
            skipped.SkipLine.Should().Be("Last skipped: " + NoIndex);
            stats.HarnessKinds[0].HasSkipReason.Should().BeFalse();

            // a column per day of the window, stacked by result
            stats.Bars.Should().HaveCount(30);
            stats.Bars[^1].Calls.Should().Be(11);
            stats.Bars[^1].Tip.Should().EndWith("11 calls (9 with items, 2 empty)");
            stats.Bars[^2].Calls.Should().Be(3);
            (stats.Bars[^3].Calls, stats.Bars[^3].Skipped).Should().Be((1, 3));
            stats.Bars[^3].Tip.Should().EndWith("1 call (1 ok), 3 skipped");
            stats.Bars[^4].Tip.Should().EndWith("no calls, 1 skipped");
            stats.Bars[0].Tip.Should().EndWith("no calls");
            stats
                .Legend.Select(k => k.Label)
                .Should()
                .Equal(
                    new List<string> { "with items", "truncated", "ok", "empty", "not found", "timeout", "skipped" }
                );

            // one query type at a time
            stats
                .Filters.Select(f => f.Label)
                .Should()
                .Equal(
                    new List<string>
                    {
                        "All query types",
                        "callers",
                        "impact",
                        "harness: workspace.load",
                        "harness: sync.arch.duplicates",
                    }
                );
            stats.Filter = stats.Filters[2];
            stats.Bars[^1].Calls.Should().Be(0);
            stats.Bars[^2].Calls.Should().Be(2);
            stats.Legend.Select(k => k.Label).Should().Equal(new List<string> { "truncated", "timeout" });

            stats.Recent.Should().HaveCount(4);
            var unasked = stats.Recent[3];
            (unasked.Outcome, unasked.Bad, unasked.HasError, unasked.HasReason)
                .Should()
                .Be(("skipped", false, false, true));
            stats.Recent[1].Outcome.Should().Be("timeout · 30 s");
            stats.Recent[1].Bad.Should().BeTrue();
            stats.Recent[1].HasError.Should().BeTrue();
            stats.Recent[2].Kind.Should().Be("workspace.load");
            stats.HasSampled.Should().BeTrue();

            // the legend of all query types again, skipped among them
            stats.Filter = stats.Filters[0];
            Ui.Settle();
            var fold = window
                .GetVisualDescendants()
                .OfType<Expander>()
                .Single(e => e.Name == "ProviderStats")
                .GetVisualDescendants()
                .ToArray();
            fold.OfType<StackedDayBars>().Should().ContainSingle().Which.IsEffectivelyVisible.Should().BeTrue();
            fold.OfType<ItemsControl>().Single(c => c.Name == "RecentCalls").IsEffectivelyVisible.Should().BeTrue();
            fold.OfType<TextBlock>().Should().Contain(t => t.Text == "Calls harness makes itself");
            fold.OfType<Swatch>().Should().ContainSingle(s => s.BrushKey == "Skipped" && s.IsEffectivelyVisible);
            fold.OfType<TextBlock>().Where(t => t.Text == NoIndex).Should().ContainSingle();
            window.Close();
        });

    [Fact]
    public Task AProviderWhoseCallsMostlyFailShowsDegradedWithItsDominantError() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(Stats);
            api.Answers[Root + "/providers"] = Providers.Replace(
                "\"pack\":\"roslyn-backed-mcp\",",
                "\"pack\":\"roslyn-backed-mcp\",\"degraded\":{\"calls\":14,\"failures\":12,\"error\":\"start: same key HOME\",\"error_count\":12,\"last_at\":\"2026-12-21T10:00:00Z\"},",
                StringComparison.Ordinal
            );
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/agents/tools"
            );
            await Ui.UntilAsync(() => model.Page is ProjectPage { Body: AgentsViewModel { Tools.HasContent: true } });
            Ui.Settle();
            var card = ((AgentsViewModel)((ProjectPage)model.Page!).Body!).Tools.Used.Single();

            card.IsDegraded.Should().BeTrue();
            card.DegradedText.Should().Contain("12 of 14 calls").And.Contain("start: same key HOME (12x");
            window
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Name == "ProviderDegraded")
                .IsEffectivelyVisible.Should()
                .BeTrue();
            window.Close();
        });

    [Fact]
    public Task AProviderOlderThanItsNewestReleaseSaysSoWithWhereToGetIt() =>
        Ui.RunAsync(async () =>
        {
            const string Url = "https://github.com/DeusData/codebase-memory-mcp/releases/tag/v0.13.0";
            var api = Api(Stats);
            api.Answers[Root + "/providers"] = Providers.Replace(
                "\"pack\":\"roslyn-backed-mcp\",",
                "\"pack\":\"roslyn-backed-mcp\",\"update\":{\"installed\":\"0.12.1\",\"latest\":\"0.13.0\",\"url\":\""
                    + Url
                    + "\",\"detail\":\"codebase-memory-mcp 0.12.1 is older than its newest release, 0.13.0\",\"fix\":\"install codebase-memory-mcp 0.13.0 from "
                    + Url
                    + "\"},",
                StringComparison.Ordinal
            );
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/agents/tools"
            );
            await Ui.UntilAsync(() => model.Page is ProjectPage { Body: AgentsViewModel { Tools.HasContent: true } });
            Ui.Settle();
            var card = ((AgentsViewModel)((ProjectPage)model.Page!).Body!).Tools.Used.Single();

            card.HasUpdate.Should().BeTrue();
            card.UpdateText.Should().Be("0.12.1 runs here; 0.13.0 is out.");
            card.UpdateFix.Should().Contain(Url);
            window
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Name == "ProviderUpdate")
                .IsEffectivelyVisible.Should()
                .BeTrue();
            window.Close();
        });

    [Fact]
    public Task AProviderWithoutCallsSaysSoAndADisabledOneHasNoCard() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, card) = await OpenAsync(Empty);

            card.Info.Name.Should().Be("roslyn-backed-mcp", "the disabled provider has no card and so no statistics");
            card.Stats.Note.Should().Be("Not called in 30 days.");
            card.Stats.HasCalls.Should().BeFalse();
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Name == "StatsNote")
                .IsEffectivelyVisible.Should()
                .BeTrue();
            window.Close();
        });

    [Fact]
    public Task AFailedAnswerSaysWhyAndIsAskedAgainOnTheNextOpening() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(Stats);
            api.Failures[Root + "/provider-stats"] = System.Net.HttpStatusCode.InternalServerError;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/agents/tools"
            );
            await Ui.UntilAsync(() => model.Page is ProjectPage { Body: AgentsViewModel { Tools.HasContent: true } });
            var card = ((AgentsViewModel)((ProjectPage)model.Page!).Body!).Tools.Used.Single();
            card.StatsOpen = true;
            await Ui.UntilAsync(() => card.Stats.Failed);
            api.Failures.Clear();
            card.StatsOpen = false;
            card.StatsOpen = true;
            await Ui.UntilAsync(() => card.Stats.HasCalls);
            card.Stats.Failed.Should().BeFalse();
            window.Close();
        });

    private const string PackageProviders = """
        {"languages":["csharp","typescript"],
         "providers":[
           {"name":"graph","type":"harness","command":"graph","enabled":true,"only":["code.callers"],"capabilities":null},
           {"name":"npm","type":"builtin","ecosystem":"npm","command":"","enabled":true,
            "capabilities":[{"capability":"package.info","declared":true,"metrics":{"calls":1,"errors":1,"error_rate":1}},
                            {"capability":"package.search","declared":true}]},
           {"name":"nuget","type":"builtin","ecosystem":"NuGet","command":"","enabled":true,"only":["package.info","package.types"],
            "degraded":{"calls":4,"failures":4,"error":"feed: unreachable","error_count":4,"last_at":"2026-12-21T10:00:00Z"},
            "capabilities":[{"capability":"package.info","declared":true,"metrics":{"calls":3,"errors":0,"error_rate":0}},
                            {"capability":"package.types","declared":true}]},
           {"name":"pub","type":"builtin","ecosystem":"pub","command":"","enabled":false,"inactive":"disabled"},
           {"name":"roslyn-backed-mcp","type":"mcp","command":"dnx","enabled":true,"capabilities":null}],
         "architecture":[]}
        """;

    private static string PackageStats =>
        $$"""
            {"provider":"npm,nuget","days":30,"results":["items","truncated","ok","empty","not_found","error","timeout","skipped"],
             "kinds":[
               {"provider":"nuget","kind":"package.info","internal":false,"calls":3,"results":{"ok":3},"average_items":0,"average_bytes":2048,"median_ms":80,"p95_ms":300,"sampled":3,"last":"{{Day(
                0
            )}}T10:00:00Z"},
               {"provider":"npm","kind":"package.info","internal":false,"calls":1,"results":{"timeout":1},"average_items":0,"average_bytes":0,"median_ms":60000,"p95_ms":60000,"sampled":1,"last":"{{Day(
                1
            )}}T10:00:00Z"},
               {"provider":"nuget","kind":"harness:registry.versions","internal":true,"calls":212,"results":{"items":209,"empty":3},"average_items":41.5,"average_bytes":0,"median_ms":45,"p95_ms":210,"sampled":212,"last":"{{Day(
                0
            )}}T09:00:00Z"},
               {"provider":"npm","kind":"harness:registry.vulnerabilities","internal":true,"calls":1,"results":{"error":1},"average_items":0,"average_bytes":0,"median_ms":90,"p95_ms":90,"sampled":1,"last":"{{Day(
                0
            )}}T09:00:00Z"}],
             "series":[
               {"provider":"nuget","day":"{{Day(0)}}","kind":"package.info","result":"ok","calls":3},
               {"provider":"npm","day":"{{Day(1)}}","kind":"package.info","result":"timeout","calls":1},
               {"provider":"nuget","day":"{{Day(
                0
            )}}","kind":"harness:registry.versions","result":"items","calls":209},
               {"provider":"nuget","day":"{{Day(
                0
            )}}","kind":"harness:registry.versions","result":"empty","calls":3},
               {"provider":"npm","day":"{{Day(
                0
            )}}","kind":"harness:registry.vulnerabilities","result":"error","calls":1}],
             "recent":[
               {"provider":"nuget","at":"{{Day(
                0
            )}}T10:00:00Z","kind":"package.info","query":"Serilog","result":"ok","items":0,"duration_ms":80,"error":null},
               {"provider":"npm","at":"{{Day(
                0
            )}}T09:00:00Z","kind":"harness:registry.vulnerabilities","query":"a-package-with-quite-a-long-name-to-wrap and 41 more","result":"error","items":0,"duration_ms":90,"error":"unreachable, registry.internal.example.test:443 answered 503 Service Unavailable"},
               {"provider":"nuget","at":"{{Day(
                0
            )}}T09:00:00Z","kind":"harness:registry.versions","query":"Newtonsoft.Json","result":"items","items":84,"duration_ms":45,"error":null}],
             "sampled_since":"{{Day(29)}}T08:00:00Z"}
            """;

    private static async Task<(Window Window, FixtureApi Api, ToolsSection Tools)> OpenPackagesAsync(
        string stats,
        int width = 1280,
        int height = 800
    )
    {
        var api = Api(stats);
        api.Answers[Root + "/providers"] = PackageProviders;
        var (window, _, model) = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            address: "#/p/prj_fixture/agents/tools"
        );
        await Ui.UntilAsync(() => model.Page is ProjectPage { Body: AgentsViewModel { Tools.HasContent: true } });
        var tools = ((AgentsViewModel)((ProjectPage)model.Page!).Body!).Tools;
        var card = tools.Used.Single(c => c.IsPackages);
        card.StatsOpen = true;
        await Ui.UntilAsync(() => !card.Stats.HasNote || card.Stats.Note != "Loading…");
        Ui.Settle();
        return (window, api, tools);
    }

    /// <summary>
    /// The built-in package providers are one Packages card (TASK-0321): built-in, naming its ecosystems, its numbers
    /// those of all of them and each row, chart choice and call naming its own.
    /// </summary>
    [Fact]
    public Task TheBuiltInPackageProvidersAreOneCardWhoseStatisticsNameTheEcosystem() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, tools) = await OpenPackagesAsync(PackageStats);

            tools
                .Used.Select(c => (c.Info.Name, c.Kind))
                .Should()
                .Equal(("graph", "provider protocol"), ("Packages", "built-in"), ("roslyn-backed-mcp", "MCP"));
            tools.Idle.Select(i => (i.Info.Name, i.Kind, i.Reason)).Should().Equal(("pub", "built-in", "disabled"));
            var card = tools.Used[1];
            card.EcosystemsLine.Should().EndWith(": npm, NuGet");
            card.OnlyLine.Should().Be("NuGet limited to package.info, package.types");
            card.Summary.Should().Be("4 calls · 25% failed");
            card.Quiet.Should().Be("Not called in 30 days: package.search, package.types");
            card.DegradedText.Should().StartWith("NuGet: 4 of 4 calls").And.NotContain("npm");
            card.CanIndex.Should().BeFalse();

            api.GetsWithQuery.Should().Contain(Root + "/provider-stats?provider=npm%2Cnuget&days=30");
            var stats = card.Stats;
            stats
                .AgentKinds.Select(k => (k.Ecosystem, k.Name, k.CallsText, k.ResultsLine, k.Timing))
                .Should()
                .Equal(
                    ("NuGet", "package.info", "3 calls", "3 ok", "median 80 ms · p95 300 ms"),
                    ("npm", "package.info", "1 call", "1 timeout", "median 60 s · p95 60 s")
                );
            stats
                .HarnessKinds.Select(k => (k.Ecosystem, k.Name, k.ResultsLine, k.Size))
                .Should()
                .Equal(
                    ("NuGet", "registry.versions", "209 with items · 3 empty", "41.5 items on average"),
                    ("npm", "registry.vulnerabilities", "1 error", "0 items on average")
                );
            stats
                .Filters.Select(f => f.Label)
                .Should()
                .Equal(
                    "All query types",
                    "NuGet · package.info",
                    "npm · package.info",
                    "NuGet · harness: registry.versions",
                    "npm · harness: registry.vulnerabilities"
                );
            stats.Bars[^1].Calls.Should().Be(216);
            stats.Filter = stats.Filters[2];
            (stats.Bars[^1].Calls, stats.Bars[^2].Calls).Should().Be((0, 1), "NuGet's calls of the type are not npm's");
            stats
                .Recent.Select(c => (c.Ecosystem, c.IsOwn, c.Kind, c.Query, c.Bad, c.HasError))
                .Should()
                .Equal(
                    ("NuGet", false, "package.info", "Serilog", false, false),
                    (
                        "npm",
                        true,
                        "registry.vulnerabilities",
                        "a-package-with-quite-a-long-name-to-wrap and 41 more",
                        true,
                        true
                    ),
                    ("NuGet", true, "registry.versions", "Newtonsoft.Json", false, false)
                );
            var texts = window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text)
                .ToArray();
            texts.Should().Contain(["Packages", "built-in", card.EcosystemsLine, "Calls harness makes itself"]);
            texts.Should().NotContain("nuget");
            window.Close();
        });

    [Fact]
    public Task ThePackagesCardWithoutCallsSaysSo() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, tools) = await OpenPackagesAsync(Empty);

            var stats = tools.Used.Single(c => c.IsPackages).Stats;
            (stats.Note, stats.Failed, stats.HasCalls).Should().Be(("Not called in 30 days.", false, false));
            window.Close();
        });

    [Fact]
    public Task ThePackagesCardPassesTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(async (width, height) => (await OpenPackagesAsync(PackageStats, width, height)).Window)
        );

    [Fact]
    public Task StatisticsPassTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(async (width, height) => (await OpenAsync(Stats, width, height)).Window)
        );
}
