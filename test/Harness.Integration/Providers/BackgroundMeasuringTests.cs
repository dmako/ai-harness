using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Findings;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Processes.Shared;
using Harness.Integration.Sync;
using Harness.Integration.Web;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// A sync leaves what waits for the C# server to one background measurer (TASK-0301): with the real harness and fake
/// servers, in a configuration directory and home of its own.
/// </summary>
public sealed class BackgroundMeasuringTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OneSyncWithoutASessionMeasuresEveryFileTakesTheFindingsAndLeavesNoServer()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 30);

        var synced = await fixture.CliAsync("sync");

        synced.Code.Should().Be(0, synced.Error);
        synced
            .Output.Should()
            .Contain("side effects asked for 0 of 30 C# files (asked 0, kept 0); the rest are asked in the background");
        await fixture.UntilMeasuredAsync();
        var measured = fixture.Mutations()!;
        (measured.Files.Count, measured.Waiting, measured.Failed).Should().Be((30, null, false));
        fixture.Starts.Should().ContainSingle();
        fixture
            .SideEffectFindings()
            .Should()
            .Be(30, "the findings are taken again without another sync: {0}", fixture.Log);

        // nothing waits any more: the next sync starts neither a measurer nor a server, and keeps the findings
        var again = await fixture.CliAsync("sync");
        again.Output.Should().Contain("nothing they depend on changed").And.NotContain("in the background");
        fixture.Starts.Should().ContainSingle();
    }

    [Fact]
    public async Task AProjectFiveTimesTheRateLimitIsMeasuredAfterOneSyncWithoutARefusal()
    {
        const int Limit = 40;
        using var fixture = await MeasuringFixture.CreateAsync(files: 5 * Limit, Limit, windowSeconds: 1);
        fixture.Server.Write("rate-limit", $"{Limit} 1000");

        (await fixture.CliAsync("sync")).Code.Should().Be(0);

        await fixture.UntilMeasuredAsync();
        fixture.Mutations()!.Files.Should().HaveCount(5 * Limit);
        fixture.Calls.Count(call => call is "mutations").Should().Be(5 * Limit);
        fixture.Refused.Should().BeEmpty("the measurer takes half the limit");
    }

    [Fact]
    public async Task TheSyncReturnsWhileTheMeasuringGoesOnAndSeveralSyncsStartOneMeasurer()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        // loading takes until the test lets it end, far longer than any sync
        fixture.Server.Write("workspace_load.delay", "600000");

        var syncs = await Task.WhenAll(fixture.CliAsync("sync"), fixture.CliAsync("sync"), fixture.CliAsync("sync"));

        syncs.Should().AllSatisfy(sync => sync.Code.Should().Be(0, sync.Error));
        await fixture.UntilAsync(() => fixture.Calls.Contains("workspace_load"), "the workspace is being loaded");
        var measurer = fixture.Measurer.Read()!;
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        fixture.Measurer.Read()!.Instance.Should().Be(measurer.Instance);
        fixture.Starts.Should().ContainSingle();
        fixture.Complete().Should().BeFalse("the syncs did not wait for it");
    }

    [Fact]
    public async Task UnusedSymbolsAreReadInTheBackgroundOnlyAfterACSharpChangeAndFindingsStayMeanwhile()
    {
        const string Old = """{"name":"Old","kind":"Method","path":"App/Type000.cs","line":4,"type":"Type000"}""";
        const string New = """{"name":"New","kind":"Method","path":"App/Type001.cs","line":4,"type":"Type001"}""";
        using var fixture = await MeasuringFixture.CreateAsync(files: 2, deadCode: true);
        fixture.Server.Write("unused.json", $$"""{"items":[{{Old}}]}""");
        fixture.Server.Write("workspace_load.gate", "");

        // the sync returns while the workspace is still being loaded, without having asked
        await SyncAsync();
        fixture.DeadCode()!.Waiting.Should().NotBeNull();
        Asked().Should().Be(0);
        Release("workspace_load");
        await UntilReadAsync();
        await fixture.IdleAsync();
        Findings().Select(finding => finding.Title).Should().ContainSingle().Which.Should().Contain("Type000.Old");
        using (var database = fixture.Sync.Database())
        {
            _ = new FindingStore(database).Put(
                Findings().Single(),
                new() { State = "by_design", Reason = "kept" },
                Token
            );
        }

        // no C# or project file changed: the reading stands
        fixture.Sync.Write("notes.md", "text");
        await fixture.Sync.CommitAsync("notes");
        await SyncAsync();
        await fixture.IdleAsync();
        (Asked(), fixture.DeadCode()!.Waiting).Should().Be((1, null));

        // one did: the findings and their marks stay until the new reading is there
        fixture.Server.Write("unused.json", $$"""{"items":[{{Old}},{{New}}]}""");
        fixture.Server.Write("unused.gate", "");
        fixture.Sync.Write("App/Type001.cs", "namespace App;\npublic sealed class Type001\n{\n    void New() { }\n}\n");
        await fixture.Sync.CommitAsync("new");
        await SyncAsync();
        await fixture.UntilAsync(() => Asked() is 2, "the unused symbols are asked again");
        Findings().Should().ContainSingle().Which.Mark!.Reason.Should().Be("kept");
        Release("unused");
        await UntilReadAsync();
        await fixture.IdleAsync();
        Findings().Should().HaveCount(2).And.ContainSingle(finding => finding.Mark != null);
        Asked().Should().Be(2);

        async Task SyncAsync()
        {
            var synced = await fixture.CliAsync("sync");
            synced.Code.Should().Be(0, synced.Error);
        }

        int Asked() => fixture.Calls.Count(call => call is "unused");
        void Release(string tool) => File.Delete(Path.Combine(fixture.Server.Root, tool + ".gate"));
        Task UntilReadAsync() =>
            fixture.UntilAsync(() => fixture.DeadCode() is { Waiting: null }, "the unused symbols are read");
        Finding[] Findings()
        {
            using var database = fixture.Sync.Database();
            return
            [
                .. new FindingStore(database)
                    .Current(Token)
                    .Findings.Where(finding => finding.Kind is DeadCodeReader.Kind && finding.Status is not "gone"),
            ];
        }
    }

    [Fact]
    public async Task AGitHookLeadsToACompleteMeasurement()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 4);
        var installed = await fixture.CliAsync(
            "hooks",
            "install",
            "--kind",
            "git",
            "--command",
            MeasuringFixture.Harness
        );
        installed.Code.Should().Be(0, installed.Error);
        fixture.Mutations().Should().BeNull();

        fixture.Sync.Write("App/Extra.cs", "namespace App;\npublic class Extra { }\n");
        var committed = await fixture.RunAsync("git", ["-C", fixture.Sync.Root, "add", "-A"]);
        committed.Code.Should().Be(0, committed.Error);
        // the output is read to its end, as a Git client does: the background work must not hold it open
        committed = await fixture.RunAsync("git", ["-C", fixture.Sync.Root, "commit", "-m", "extra"]);
        committed.Code.Should().Be(0, committed.Error);

        await fixture.UntilMeasuredAsync();
        fixture.Mutations()!.Files.Should().HaveCount(5);
    }

    [Fact]
    public async Task MigrateMeasuresEveryProjectWithOneServerAtATimeAndStopsThemAll()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        using var second = await fixture.AddProjectAsync(files: 4);
        using var third = await fixture.AddProjectAsync(files: 5);
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var most = MostServersAsync(fixture.Servers, done.Token);

        var migrated = await fixture.CliAsync("migrate", "--jobs", "3");

        migrated.Code.Should().Be(0, migrated.Error + migrated.Output);
        await fixture.UntilCompleteAsync(fixture.Sync, second, third);
        await fixture.IdleAsync();
        await done.CancelAsync();
        (await most).Should().Be(1);
        fixture.Starts.Should().HaveCount(3);
    }

    [Fact]
    public async Task AServerAnAgentUsesIsMeasuredWithAnswersItMeanwhileAndGoesOnAfterwards()
    {
        const int Limit = 60;
        using var fixture = await MeasuringFixture.CreateAsync(files: 90, Limit, windowSeconds: 2);
        fixture.Server.Write("rate-limit", $"{Limit} 2000");
        await using var session = await SharedServerTests.SessionAsync(fixture.Global, fixture.Sync.Root);
        (await SharedServerTests.ReferencesAsync(session)).Should().Contain("\"Handle\"");
        var server = fixture.Servers.Running().Should().ContainSingle().Subject;

        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await fixture.UntilAsync(() => fixture.Calls.Contains("mutations"), "a type is asked about");
        var asked = 0;
        await fixture.UntilAsync(
            () => fixture.Complete(),
            "every file is measured",
            async () =>
            {
                (await SharedServerTests.ReferencesAsync(session))
                    .Should()
                    .Contain("\"Handle\"")
                    .And.NotContain("rate limit");
                asked++;
                await Task.Delay(100, Token);
            }
        );

        asked.Should().BeGreaterThan(5);
        fixture.Refused.Should().BeEmpty();
        await fixture.UntilMeasurerEndedAsync();
        fixture.Servers.Running().Should().ContainSingle().Which.BrokerPid.Should().Be(server.BrokerPid);
        fixture.Starts.Should().ContainSingle();
        (await SharedServerTests.ReferencesAsync(session)).Should().Contain("\"Handle\"");
    }

    [Fact]
    public async Task TheServerAKilledMeasurerLeavesIsUsedAndStoppedByTheNextOne()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        var left = await LeaveServerAsync(fixture);

        (await fixture.CliAsync("sync")).Code.Should().Be(0);

        // its one server holds the gate: it is the one the next measurer asks
        await fixture.UntilAsync(
            () => fixture.Servers.Read(left.Key) is { Clients: 1 },
            "the next measurer uses the server"
        );
        File.Delete(Path.Combine(fixture.Server.Root, "workspace_load.gate"));
        await fixture.UntilMeasuredAsync();
        fixture.Starts.Should().ContainSingle();
    }

    [Fact]
    public async Task TheServerAKilledMeasurerLeavesIsNotStoppedOnceAnAgentHasUsedIt()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        var left = await LeaveServerAsync(fixture);
        File.Delete(Path.Combine(fixture.Server.Root, "workspace_load.gate"));
        await using (var session = await SharedServerTests.SessionAsync(fixture.Global, fixture.Sync.Root))
        {
            (await SharedServerTests.ReferencesAsync(session)).Should().Contain("\"Handle\"");

            (await fixture.CliAsync("sync")).Code.Should().Be(0);
            await fixture.UntilCompleteAsync(fixture.Sync);
            await fixture.UntilMeasurerEndedAsync();

            (await SharedServerTests.ReferencesAsync(session)).Should().Contain("\"Handle\"");
        }

        // nor by a later one, when no session is open just then
        fixture.Sync.Write("App/Extra.cs", "namespace App;\npublic class Extra { }\n");
        await fixture.Sync.CommitAsync("extra");
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await fixture.UntilAsync(() => fixture.Mutations() is { Files.Count: 4 }, "the new file is asked about");
        await fixture.UntilMeasurerEndedAsync();
        fixture.Servers.Running().Should().ContainSingle().Which.BrokerPid.Should().Be(left.BrokerPid);
        fixture.Starts.Should().ContainSingle();
    }

    /// <summary>Kills a measurer while its server loads the workspace, which waits for workspace_load.gate.</summary>
    private static async Task<SharedServerRecord> LeaveServerAsync(MeasuringFixture fixture)
    {
        fixture.Server.Write("workspace_load.gate", "");
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await fixture.UntilAsync(() => fixture.Calls.Contains("workspace_load"), "the workspace is being loaded");
        await fixture.KillMeasurerAsync();
        await fixture.UntilAsync(
            () => fixture.Servers.Running() is [{ Clients: 0 }],
            "the broker sees that the measurer is gone"
        );
        return fixture.Servers.Running()[0];
    }

    [Fact]
    public async Task TheDoctorsWorkspaceFixIsFollowedByTheMeasuring()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);

        var fix = await fixture.CliAsync("doctor", "--fix", "workspace");

        fix.Code.Should().Be(0, fix.Error + fix.Output);
        await fixture.UntilCompleteAsync(fixture.Sync);
        await fixture.UntilMeasurerEndedAsync();
        fixture.Servers.Running().Should().ContainSingle("the user started this server");
    }

    [Fact]
    public async Task SyncNowStartAndAskNowInHarnessUiAreFollowedByTheMeasuringAndStopEndsIt()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        using var second = await fixture.AddProjectAsync(files: 4);
        using var third = await fixture.AddProjectAsync(files: 60);
        await using var ui = await UiFixture.StartAsync(fixture.Sync);

        // Sync now
        var synced = await UiWriteTests.PostAsync(ui.Client, Path("fix"), """{"sync":true}""");
        ((bool?)synced["ok"]).Should().BeTrue(synced.ToJsonString());
        await fixture.UntilMeasuredAsync();
        ((string?)(await EffectsAsync(null))["state"]).Should().Be("ready");

        // Start in the C# sessions loads the workspace
        var body = new JsonObject { ["project"] = fixture.ProjectId(second), ["provider"] = "fake" }.ToJsonString();
        _ = await UiWriteTests.PostAsync(ui.Client, "/api/shared-servers/start", body);
        await fixture.UntilCompleteAsync(second);

        // Ask now, seen on the page while it goes on, and Stop: what is answered stays
        var before = await EffectsAsync(third);
        ((string?)before["state"], (bool?)before["askable"]).Should().Be(("waiting", true));
        // the answers last beyond the first save, and a third of them never comes: however late Stop is, it finds some
        fixture.Server.Write("mutations.delay", "1000");
        fixture.Server.Write("mutations.after", "40");
        using var follow = CancellationTokenSource.CreateLinkedTokenSource(Token);
        follow.CancelAfter(TimeSpan.FromSeconds(60));
        var opened = new TaskCompletionSource();
        var told = ToldAsync(ui.Client, fixture.ProjectId(third), opened, follow.Token);
        await opened.Task.WaitAsync(follow.Token);
        _ = await UiWriteTests.PostAsync(ui.Client, Path("measuring", third), """{"action":"start"}""");
        await told;
        await fixture.UntilAsync(() => fixture.Mutations(third) is { Files.Count: > 0 }, "a file is asked about");
        var during = await EffectsAsync(third);
        ((string?)during["state"], (bool?)during["askable"]).Should().Be(("measuring", false));
        ((string?)during["reason"])
            .Should()
            .Match("asked for * of 60 C# files; it goes on by itself in the background");
        _ = await UiWriteTests.PostAsync(ui.Client, Path("measuring", third), """{"action":"stop"}""");
        await fixture.UntilMeasurerEndedAsync();
        var after = await EffectsAsync(third);
        ((string?)after["state"], (bool?)after["askable"]).Should().Be(("partial", true));
        ((int)after["files"]!).Should().BeInRange(1, 59);

        string Path(string what, SyncFixture? project = null) => $"/api/projects/{fixture.ProjectId(project)}/{what}";
        async Task<JsonNode> EffectsAsync(SyncFixture? project) =>
            await UiTests.ReadAsync(ui.Client, Path("side-effects", project));
    }

    [Fact]
    public async Task ACallerAddedInAnotherFileIsCountedInTheBackgroundWhileTheLastCountsAreShown()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 2);
        CallersAre(1);
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await fixture.UntilMeasuredAsync();
        await using var ui = await UiFixture.StartAsync(fixture.Sync);
        (await ShownAsync()).Should().Be(("ready", 0, "1 False, 1 False"));
        Why().Should().AllSatisfy(why => why.Should().Contain("One place outside its type calls it."));

        // a caller in a new file: the sync asks nothing, and until the server answers all stays as it was
        CallersAre(2);
        fixture.Server.Write("mutations.gate", "");
        var asked = Asked();
        fixture.Sync.Write(
            "App/Caller.cs",
            "namespace App;\npublic static class Caller { static void Run(Type000 type) => type.Save(); }\n"
        );
        await fixture.Sync.CommitAsync("a caller");
        var synced = await fixture.CliAsync("sync");
        synced
            .Output.Should()
            .Contain(
                "asked for 2 of 2 C# files (asked 0, kept 2); the callers of 2 types are counted again;"
                    + " the rest are asked in the background"
            );
        await fixture.UntilAsync(() => Asked() > asked, "a type is asked about");
        (await ShownAsync()).Should().Be(("measuring", 2, "1 True, 1 True"));
        Why().Should().HaveCount(2).And.AllSatisfy(why => why.Should().Contain("One place"));

        // another sync, and nothing starts over
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        (await ShownAsync()).Should().Be(("measuring", 2, "1 True, 1 True"));

        File.Delete(Path.Combine(fixture.Server.Root, "mutations.gate"));
        await fixture.UntilMeasuredAsync();
        (await ShownAsync()).Should().Be(("ready", 0, "2 False, 2 False"));
        Why().Should().HaveCount(2).And.AllSatisfy(why => why.Should().Contain("2 places outside its type call it."));
        Asked().Should().Be(asked + 2, "each type is asked once");

        // a file that calls nothing asks nothing
        var starts = fixture.Starts.Length;
        fixture.Sync.Write("App/Free.cs", "namespace App;\npublic static class Free { }\n");
        await fixture.Sync.CommitAsync("no caller");
        (await fixture.CliAsync("sync")).Output.Should().NotContain("counted again");
        await fixture.IdleAsync();
        (Asked(), (await ShownAsync()).State).Should().Be((asked + 2, "ready"));
        fixture.Starts.Length.Should().BeLessThanOrEqualTo(starts + 1, "only the new file's complexity is measured");

        int Asked() => fixture.Calls.Count(call => call is "mutations");
        void CallersAre(int count) =>
            fixture.Server.Write(
                "mutations.json",
                """{"type":{"fullyQualifiedName":"App.Any"},"mutatingMembers":[{"name":"Save","kind":"Method","line":4,"scopes":["IO"],"callers":["""
                    + string.Join(',', Enumerable.Repeat("{}", count))
                    + "]}]}"
            );
        string[] Why()
        {
            using var database = fixture.Sync.Database();
            return
            [
                .. new FindingStore(database)
                    .Current(Token)
                    .Findings.Where(finding => finding.Kind is "side-effect" && finding.Status is not "gone")
                    .Select(finding => finding.Why),
            ];
        }

        async Task<(string? State, int? Updating, string Rows)> ShownAsync()
        {
            var shown = await UiTests.ReadAsync(ui.Client, $"/api/projects/{fixture.ProjectId()}/side-effects");
            var rows = shown["rows"]!.AsArray().Select(row => $"{(int)row!["callers"]!} {(bool)row["updating"]!}");
            return ((string?)shown["state"], (int?)shown["updating"], string.Join(", ", rows));
        }
    }

    [Fact]
    public async Task AWaitInVainSaysWhichProjectIsNotMeasuredAndWhatTheMeasurerDoes()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        using var second = await fixture.AddProjectAsync(files: 2);
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await fixture.UntilMeasuredAsync();
        fixture.Server.Write("workspace_load.delay", "600000");
        (await fixture.CliAsync("migrate")).Code.Should().Be(0);
        await fixture.UntilAsync(
            () => fixture.Calls.Count(call => call is "workspace_load") is 2,
            "the second workspace is being loaded"
        );

        var wait = () => fixture.UntilAsync(() => fixture.Complete(second), "it is measured", patience: TimeSpan.Zero);

        (await wait.Should().ThrowAsync<Exception>())
            .Which.Message.Should()
            .Contain("until it is measured")
            .And.Contain($"\nmeasured {fixture.Sync.Root}")
            .And.Contain($"\nNOT MEASURED {second.Root}")
            .And.Contain("being asked in the background")
            .And.Contain("queue: Asking")
            .And.Contain("measurer: runs")
            .And.Contain("tools called: ");
    }

    [Fact]
    public async Task AServerThatRefusesTheLoadIsAFailureWithItsReason()
    {
        using var fixture = await MeasuringFixture.CreateAsync(files: 3);
        fixture.Server.Write("workspace_load.json", """{"error":"MSBuild was not found"}""");
        fixture.Server.Write("workspace_load.error", "");

        (await fixture.CliAsync("sync")).Code.Should().Be(0);

        await fixture.UntilAsync(() => fixture.Mutations() is { Failed: true }, "the failure is stored");
        await fixture.IdleAsync();
        fixture.Mutations()!.Waiting.Should().Contain("MSBuild was not found");
        fixture.Complexity()!.Failed.Should().BeTrue();
    }

    /// <summary>Reads the live updates until one says the project's measuring moved on.</summary>
    private static async Task ToldAsync(
        HttpClient client,
        string project,
        TaskCompletionSource opened,
        CancellationToken token
    )
    {
        await using var stream = await client.GetStreamAsync("/api/events", token);
        using var reader = new StreamReader(stream);
        while (await reader.ReadLineAsync(token) is { } line)
        {
            // the stream's first line says it is open
            opened.TrySetResult();
            if (
                line.Contains(project, StringComparison.Ordinal)
                && line.Contains("\"measuring\"", StringComparison.Ordinal)
            )
            {
                return;
            }
        }

        Assert.Fail("the live updates ended");
    }

    /// <summary>The most servers seen running at once until cancelled.</summary>
    private static async Task<int> MostServersAsync(SharedServerFiles servers, CancellationToken token)
    {
        var most = 0;
        while (!token.IsCancellationRequested)
        {
            most = Math.Max(most, servers.Running().Count);
            await Task.Delay(20, CancellationToken.None);
        }

        return most;
    }
}
