using System.Diagnostics;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Core.Sync;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Integration.Sync;
using Harness.Providers.Mcp;
using Harness.Providers.Packs;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The roslyn-backed-mcp pack's workspace against the fake MCP worker (TASK-0244): loaded in the background when a
/// session starts, reloaded by a sync only when a solution or project file changed, closed once its solution is gone,
/// and its state and readiness recorded.
/// </summary>
[Collection("Provider processes")]
public sealed class ProviderWorkspaceTests
{
    private const string Name = "roslyn-backed-mcp";

    private const string Readiness = """
        {"workspace":{"verdict":"restore-needed","projectCount":2,
          "readinessSummary":{"workspaceErrorCount":1,"restoreHint":"Run dotnet restore","isStale":false}}}
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The pack against the worker, whose answers are files in <paramref name="worker"/>; not shared.</summary>
    private static ProviderConfiguration Pack(string worker) =>
        ConfigurationLoader.PackDefaults(Name)! with
        {
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "normal", worker],
            TimeoutMs = 10000,
            Shared = false,
            Env = new(StringComparer.Ordinal) { ["HARNESS_PROVIDER_CALLS"] = Calls(worker) },
        };

    private static string Calls(string worker) => Path.Combine(worker, "calls.log");

    private static string[] Called(string worker) => File.Exists(Calls(worker)) ? File.ReadAllLines(Calls(worker)) : [];

    private static ProviderFixture Worker()
    {
        var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("workspace_readiness_report.json", Readiness);
        fixture.Write("workspace_reload.json", """{"workspaceId":"ws-1","workspaceVersion":2}""");
        fixture.Write("find_references.json", """{"items":[],"hasMore":false}""");
        return fixture;
    }

    private static async Task<ProviderWorkspace> RecordedAsync(
        ProviderWorkspaces store,
        string root,
        Func<ProviderWorkspace, bool> done
    )
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (store.Read(Name, root) is { } recorded && done(recorded))
            {
                return recorded;
            }

            deadline
                .Elapsed.Should()
                .BeLessThan(TimeSpan.FromSeconds(30), "the workspace should have been recorded by now");
            await Task.Delay(50, Token);
        }
    }

    [Fact]
    public async Task ASessionStartLoadsTheWorkspaceInTheBackgroundSoTheFirstQuestionDoesNotWaitForIt()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.delay", "1500");
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        await using var registry = ConfiguredProviders.Build(
            new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal) { [Name] = Pack(fixture.Root) },
            fixture.Root,
            new ProviderProcessFactory(),
            detectedLanguages: ["csharp"],
            workspaces: store
        );

        var started = Stopwatch.StartNew();
        registry.Warm(Token);
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "a session start never waits for the load");

        (await RecordedAsync(store, fixture.Root, recorded => recorded.State is "loading"))
            .Solution.Should()
            .Be(Path.Combine(fixture.Root, "App.slnx"));
        var loaded = await RecordedAsync(store, fixture.Root, recorded => recorded.Verdict.Length > 0);
        loaded
            .Should()
            .BeEquivalentTo(
                new ProviderWorkspace
                {
                    State = "loaded",
                    Verdict = "restore-needed",
                    Projects = 2,
                    Errors = 1,
                    Detail = "Run dotnet restore",
                    Solution = Path.Combine(fixture.Root, "App.slnx"),
                    Workspace = "ws-1",
                    Pid = Environment.ProcessId,
                },
                options => options.Excluding(recorded => recorded.At).Excluding(recorded => recorded.Ms)
            );
        loaded.Ms.Should().BeGreaterThanOrEqualTo(1400);

        var question = Stopwatch.StartNew();
        var provider = registry.Providers().Single(provider => provider.Name == Name);
        (await provider.ExecuteAsync(new(Capabilities.References, "App.Core.Service.Run"), Token))
            .Error.Should()
            .BeNull();
        question.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(1400), "the workspace was loaded before it");
        // callers_callees says the name is a full one; find_references twice: its overloads, its references.
        Called(fixture.Root)
            .Should()
            .Equal(
                "workspace_load",
                "workspace_readiness_report",
                "callers_callees",
                "find_references",
                "find_references"
            );
    }

    [Fact]
    public async Task ABranchSwitchThatChangesAProjectFileReloadsTheWorkspaceAndASourceEditDoesNot()
    {
        using var sync = await SyncFixture.CreateAsync();
        sync.Write("App.slnx", "<Solution />");
        sync.Write("src/App/App.csproj", "<Project />");
        await sync.CommitAsync("solution");
        await sync.RunAsync();
        using var worker = Worker();
        var store = new ProviderWorkspaces(Path.Combine(worker.Root, "workspaces"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(worker.Root),
            sync.Root,
            new ProviderProcessFactory(),
            workspaces: store
        );
        var refresher = provider.Should().BeAssignableTo<IProviderRefresher>().Subject;
        await ((IProviderWarmup)provider).WarmAsync(Token);

        sync.Write("src/App/Program.cs", "class Program {}");
        await sync.CommitAsync("edit");
        var edited = (await sync.RunAsync(new() { Refreshers = [refresher] })).Files!;
        edited.Providers.Should().Equal(new ProviderOutcome(Name, "skipped", "no solution or project file changed"));

        await sync.GitAsync("switch", "-c", "topic");
        sync.Write("src/App/App.csproj", "<Project><PropertyGroup /></Project>");
        await sync.CommitAsync("project");
        var switched = (await sync.RunAsync(new() { Refreshers = [refresher] })).Files!;
        switched.BranchSwitch.Should().BeTrue();
        switched
            .Providers.Should()
            .Equal(new ProviderOutcome(Name, "refreshed", "workspace_reload: reloaded App.slnx"));

        var reload = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(worker.Root, "workspace_reload.args"), Token)
        )!;
        reload["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        reload["verbose"]!.GetValue<bool>().Should().BeFalse();
        Called(worker.Root)
            .Should()
            .Equal("workspace_load", "workspace_readiness_report", "workspace_reload", "workspace_readiness_report");
        var recorded = store.Read(Name, sync.Root)!;
        recorded.State.Should().Be("loaded");
        recorded.Verdict.Should().Be("restore-needed");
    }

    [Fact]
    public async Task ASyncNeverStartsAServerJustToReloadAWorkspaceNoneHolds()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            fixture.Root,
            new ProviderProcessFactory(),
            workspaces: new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"))
        );

        var result = await ((IProviderRefresher)provider).RefreshAsync(new(false, ["src/App/App.csproj"]), Token);

        result.Should().Be(new RefreshResult(true, "no running server holds a workspace to reload"));
        Called(fixture.Root).Should().BeEmpty();
    }

    [Fact]
    public async Task TheWorkspaceOfASolutionThatIsGoneIsClosedAndTheOneFoundNowIsLoaded()
    {
        using var fixture = Worker();
        var app = Path.Combine(fixture.Root, "App.slnx");
        var other = Path.Combine(fixture.Root, "Other.slnx");
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write(
            "workspace_load.keyed.json",
            new JsonObject
            {
                ["key"] = "path",
                ["answers"] = new JsonObject
                {
                    [app] = new JsonObject { ["workspaceId"] = "ws-1" },
                    [other] = new JsonObject { ["workspaceId"] = "ws-2" },
                },
            }.ToJsonString()
        );
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            fixture.Root,
            new ProviderProcessFactory(),
            workspaces: store
        );
        await ((IProviderWarmup)provider).WarmAsync(Token);
        store.Read(Name, fixture.Root)!.Workspace.Should().Be("ws-1");

        File.Delete(app);
        fixture.Write("Other.slnx", "<Solution />");
        var result = await ((IProviderRefresher)provider).RefreshAsync(new(false, ["App.slnx", "Other.slnx"]), Token);

        result.Should().Be(new RefreshResult(false, "workspace_load: loaded Other.slnx"));
        var close = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "workspace_close.args"), Token)
        )!;
        close["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        Called(fixture.Root)
            .Should()
            .Equal(
                "workspace_load",
                "workspace_readiness_report",
                "workspace_close",
                "workspace_load",
                "workspace_readiness_report"
            );
        var recorded = store.Read(Name, fixture.Root)!;
        recorded.Workspace.Should().Be("ws-2");
        recorded.Solution.Should().Be(other);
    }

    [Fact]
    public async Task AProbeOfASharedProviderWhoseBrokerDoesNotRunReportsItIdleAndStartsNothing()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root) with
            {
                Shared = true,
            },
            fixture.Root,
            // a broker would start with a command that does not exist: the probe must not try
            new ProviderProcessFactory(new SharedServers(files, new("not-started", []))),
            workspaces: new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"))
        );

        var health = await provider.HealthAsync(true, Token);

        health.State.Should().Be("idle");
        health.Detail.Should().Contain("not running").And.Contain("on the next question");
        Directory.Exists(files.Directory).Should().BeFalse("no spec was written and no broker started");
        Called(fixture.Root).Should().BeEmpty();
    }

    [Fact]
    public async Task AWarmedProviderWhoseServerWasReplacedLoadsAgainInTheBackgroundWithoutAQuestion()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            fixture.Root,
            new ProviderProcessFactory(),
            workspaces: store
        );
        await ((IProviderWarmup)provider).WarmAsync(Token);
        int Loads() => Called(fixture.Root).Count(call => call is "workspace_load");
        Loads().Should().Be(1);

        var detail = (await provider.HealthAsync(false, Token)).Detail!;
        var pid = int.Parse(
            new string([
                .. detail[(detail.IndexOf("pid ", StringComparison.Ordinal) + 4)..].TakeWhile(char.IsAsciiDigit),
            ]),
            System.Globalization.CultureInfo.InvariantCulture
        );
        using (var server = Process.GetProcessById(pid))
        {
            server.Kill(entireProcessTree: true);
        }

        await ProviderFixture.EventuallyAsync(() =>
            provider.HealthAsync(false, Token).AsTask().Result.State is not "ready"
        );

        // something connects to a new server process, here a probe (retried past the restart backoff): the load
        // follows in the background without a question
        var deadline = Stopwatch.StartNew();
        while (Loads() < 2)
        {
            deadline
                .Elapsed.Should()
                .BeLessThan(TimeSpan.FromSeconds(30), "the workspace should have loaded again by now");
            _ = await provider.HealthAsync(true, Token);
            await Task.Delay(100, Token);
        }

        Loads().Should().Be(2);
        (
            await RecordedAsync(store, fixture.Root, recorded =>
                recorded.State is "loaded" && recorded.Verdict.Length > 0
            )
        )
            .Workspace.Should()
            .Be("ws-1");
        Called(fixture.Root).Should().NotContain("find_references");
    }

    /// <summary>
    /// A shared server as a wake sees it (TASK-0261): not running until something starts it, then an ordinary worker
    /// process standing in for the broker's server; counts the starts.
    /// </summary>
    private sealed class StoppedSharedServer : IProviderProcessFactory, ISharedServerProbe
    {
        private IProviderProcess? _current;
        private int _starts;

        public int Starts => Volatile.Read(ref _starts);
        public bool Shares => true;

        public bool IsRunning(string key) => Volatile.Read(ref _current) is { Completion.IsCompleted: false };

        public IProviderProcess Start(ProviderProcessOptions options)
        {
            Interlocked.Increment(ref _starts);
            var started = new ProviderProcessFactory().Start(options with { Shared = null });
            Volatile.Write(ref _current, started);
            return started;
        }
    }

    private static IProvider SharedProvider(
        ProviderFixture fixture,
        IProviderProcessFactory factory,
        ProviderWorkspaces store,
        string? root = null
    ) =>
        GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root) with
            {
                Shared = true,
            },
            root ?? fixture.Root,
            factory,
            workspaces: store
        );

    [Fact]
    public async Task AWakeStartsAStoppedSharedServerAndLoadsItsWorkspaceWithoutWaitingAndCoalescesABurst()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.delay", "1500");
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        var server = new StoppedSharedServer();
        await using var provider = SharedProvider(fixture, server, store);
        var wake = (IProviderWake)provider;

        var started = Stopwatch.StartNew();
        wake.Wake().Should().BeTrue();
        // a burst of calls while the start and load are under way starts nothing more
        Enumerable.Range(0, 20).Select(_ => wake.Wake()).Should().AllBeEquivalentTo(false);
        started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "a wake never waits for the start or the load");

        await wake.Waking.WaitAsync(TimeSpan.FromSeconds(30), Token);
        server.Starts.Should().Be(1);
        var loaded = store.Read(Name, fixture.Root)!;
        loaded.State.Should().Be("loaded");
        loaded.Workspace.Should().Be("ws-1");
        loaded.Shared.Should().BeTrue();

        // a running server is neither restarted nor loaded again
        wake.Wake().Should().BeTrue();
        await wake.Waking.WaitAsync(TimeSpan.FromSeconds(30), Token);
        server.Starts.Should().Be(1);
        Called(fixture.Root).Count(call => call is "workspace_load").Should().Be(1);

        // the question after it finds the workspace loaded
        (await provider.ExecuteAsync(new(Capabilities.References, "App.Core.Service.Run"), Token))
            .Error.Should()
            .BeNull();
        Called(fixture.Root).Count(call => call is "workspace_load").Should().Be(1);
    }

    [Fact]
    public async Task ASyncAfterAWakeReloadsTheWorkspaceInsteadOfSkippingIt()
    {
        using var sync = await SyncFixture.CreateAsync();
        sync.Write("App.slnx", "<Solution />");
        sync.Write("src/App/App.csproj", "<Project />");
        await sync.CommitAsync("solution");
        await sync.RunAsync();
        using var worker = Worker();
        var store = new ProviderWorkspaces(Path.Combine(worker.Root, "workspaces"));
        var server = new StoppedSharedServer();
        await using var provider = SharedProvider(worker, server, store, sync.Root);
        var refresher = provider.Should().BeAssignableTo<IProviderRefresher>().Subject;

        // as harness sync does: wake first, then sync; the refresh waits for the start and its load
        ((IProviderWake)provider).Wake().Should().BeTrue();
        sync.Write("src/App/App.csproj", "<Project><PropertyGroup /></Project>");
        await sync.CommitAsync("project");
        var files = (await sync.RunAsync(new() { Refreshers = [refresher] })).Files!;

        // reloaded, or loaded when the wake's load had not answered before the refresh looked: never skipped
        var outcome = files.Providers.Should().ContainSingle().Subject;
        outcome.Status.Should().Be("refreshed");
        outcome.Detail.Should().BeOneOf("workspace_reload: reloaded App.slnx", "workspace_load: loaded App.slnx");
        server.Starts.Should().Be(1);
        Called(worker.Root).Should().Contain("workspace_load");
    }

    [Fact]
    public async Task AWakeStartsNothingForAnUnsharedProviderARepositoryWithoutCSharpOrADisabledProvider()
    {
        using var fixture = Worker();
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));

        // C#-only, and no solution or project here
        var server = new StoppedSharedServer();
        await using (var provider = SharedProvider(fixture, server, store))
        {
            var wake = (IProviderWake)provider;
            _ = wake.Wake();
            await wake.Waking.WaitAsync(TimeSpan.FromSeconds(30), Token);
        }

        server.Starts.Should().Be(0);

        // not shared: only a question starts it, as before
        fixture.Write("App.slnx", "<Solution />");
        await using (
            var provider = GenericMcpProvider.Build(Name, Pack(fixture.Root), fixture.Root, server, workspaces: store)
        )
        {
            ((IProviderWake)provider).Wake().Should().BeFalse();
        }

        // disabled, or routed away from a repository without C#: the registry has nothing to wake
        await using (
            var disabled = ConfiguredProviders.Build(
                new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal)
                {
                    [Name] = Pack(fixture.Root) with { Shared = true, Enabled = false },
                },
                fixture.Root,
                server,
                detectedLanguages: ["csharp"],
                workspaces: store
            )
        )
        {
            disabled.Wake().Should().BeFalse();
        }

        await using (
            var elsewhere = ConfiguredProviders.Build(
                new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal)
                {
                    [Name] = Pack(fixture.Root) with { Shared = true },
                },
                fixture.Root,
                server,
                detectedLanguages: ["typescript"],
                workspaces: store
            )
        )
        {
            elsewhere.Wake().Should().BeFalse();
        }

        server.Starts.Should().Be(0);
        Called(fixture.Root).Should().BeEmpty();
    }

    [Fact]
    public async Task AWakeWhoseLoadFailsRecordsTheFailureAndThrowsNothing()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.json", """{"error":true,"message":"cannot open App.slnx"}""");
        fixture.Write("workspace_load.error", "");
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        var server = new StoppedSharedServer();
        await using var provider = SharedProvider(fixture, server, store);
        var wake = (IProviderWake)provider;

        wake.Wake().Should().BeTrue();
        await wake.Waking.WaitAsync(TimeSpan.FromSeconds(30), Token);

        var recorded = store.Read(Name, fixture.Root)!;
        recorded.State.Should().Be("failed");
        recorded.Detail.Should().Contain("cannot open App.slnx");
    }

    [Fact]
    public async Task AFailedLoadIsRecordedWithTheServersErrorAndTheQuestionReportsIt()
    {
        using var fixture = Worker();
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write(
            "workspace_load.json",
            """{"error":true,"category":"Timeout","message":"The Request timer expired after 2,1s (configured for 2,0s)."}"""
        );
        fixture.Write("workspace_load.error", "");
        var store = new ProviderWorkspaces(Path.Combine(fixture.Root, "workspaces"));
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            fixture.Root,
            new ProviderProcessFactory(),
            workspaces: store
        );

        await ((IProviderWarmup)provider).WarmAsync(Token);

        var recorded = store.Read(Name, fixture.Root)!;
        recorded.State.Should().Be("failed");
        recorded.Detail.Should().Contain("Request timer expired");
        var answer = await provider.ExecuteAsync(new(Capabilities.References, "App.Core.Service.Run"), Token);
        answer.Error.Should().BeOfType<ProviderException>().Which.Detail.Should().Contain("Request timer expired");
    }
}
