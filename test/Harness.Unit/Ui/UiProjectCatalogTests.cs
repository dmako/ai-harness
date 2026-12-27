using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Workspaces;
using Harness.Unit.Updates;
using Xunit;

namespace Harness.Unit.Ui;

/// <summary>harness ui's project list: each project inspected on its own and shared by the requests (TASK-0294).</summary>
public sealed class UiProjectCatalogTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);
    private readonly TempFolder _global = new();
    private readonly ProjectLifecycle _lifecycle;

    public UiProjectCatalogTests()
    {
        _global.Write(
            "projects.json",
            """
            {
              "version": 1,
              "projects": [
                { "id": "prj_a", "name": "a", "root": "/nowhere/a", "db_path": "/nowhere/a/harness.db" },
                { "id": "prj_b", "name": "b", "root": "/nowhere/b", "db_path": "/nowhere/b/harness.db" },
                { "id": "prj_c", "name": "c", "root": "/nowhere/c", "db_path": "/nowhere/c/harness.db" }
              ]
            }
            """
        );
        _lifecycle = new ProjectLifecycle(_global.Combine("config.toml"));
    }

    public void Dispose() => _global.Dispose();

    [Fact]
    public async Task ASlowProjectIsAnsweredAsCheckingAndToldOnceItsStateIsThere()
    {
        TaskCompletionSource<JsonObject> slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = TimeSpan.FromMilliseconds(20),
            Inspect = project => Id(project) is "prj_b" ? slow.Task : Task.FromResult(Live("ok")),
        };

        // the others show while it is still being read, however slow this machine is
        await UntilAsync(async () => States(await catalog.ListAsync(Token)) is ["ok", UiProjectCatalog.Checking, "ok"]);
        catalog.Drain();

        slow.SetResult(Live("ok"));

        await catalog.FindAsync("prj_b", Token);
        catalog.Drain().Should().Equal("prj_b");
        States(await catalog.ListAsync(Token)).Should().Equal("ok", "ok", "ok");
    }

    [Fact]
    public async Task AFirstLookWaitsForNothingAndTheNextListWaitsForWhatItStarted()
    {
        TaskCompletionSource slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = Limit,
            Inspect = async _ =>
            {
                Interlocked.Increment(ref started);
                await slow.Task;
                return Live("ok");
            },
        };

        var first = await catalog.ListAsync(Token, wait: false);
        States(first).Should().OnlyContain(s => s == UiProjectCatalog.Checking);
        first.Select(p => p["name"]!.GetValue<string>()).Should().Equal("a", "b", "c");
        var next = catalog.ListAsync(Token);
        next.IsCompleted.Should().BeFalse("it waits as any list does");
        slow.SetResult();

        States(await next).Should().Equal("ok", "ok", "ok");
        started.Should().Be(3, "it took the inspections the first one started");
        catalog.Drain().Should().BeEmpty("the page already has them");
        States(await catalog.ListAsync(Token, wait: false)).Should().Equal("ok", "ok", "ok");
    }

    [Fact]
    public async Task AProjectTheListGaveUpOnIsNotWaitedForAgainUntilItAnswers()
    {
        TaskCompletionSource<JsonObject> slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = TimeSpan.FromMilliseconds(20),
            Inspect = project => Id(project) is "prj_b" ? slow.Task : Task.FromResult(Live("ok")),
        };
        await UntilAsync(async () => States(await catalog.ListAsync(Token)) is ["ok", UiProjectCatalog.Checking, "ok"]);

        // from here on a list that waited for prj_b would never answer
        catalog.Patience = Timeout.InfiniteTimeSpan;
        catalog.Forget();
        var again = await catalog.ListAsync(Token).WaitAsync(Limit, Token);

        States(again).Should().Equal("ok", UiProjectCatalog.Checking, "ok");
        slow.SetResult(Live("ok"));
    }

    [Fact]
    public async Task ASlowProjectWhoseStateIsUnchangedIsNotToldAgain()
    {
        var block = false;
        TaskCompletionSource<JsonObject> slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = TimeSpan.FromMilliseconds(20),
            Inspect = project =>
                Id(project) is "prj_b" && Volatile.Read(ref block) ? slow.Task : Task.FromResult(Live("ok")),
        };
        await UntilAsync(async () => States(await catalog.ListAsync(Token)) is ["ok", "ok", "ok"]);
        catalog.Drain();

        Volatile.Write(ref block, true);
        catalog.Forget();
        States(await catalog.ListAsync(Token)).Should().Equal(["ok", "ok", "ok"], "its last state stands meanwhile");
        var page = catalog.FindAsync("prj_b", Token);
        slow.SetResult(Live("ok"));
        await page.WaitAsync(Limit, Token);

        catalog.Drain().Should().BeEmpty("a page that reloads for it would only see the same again");
    }

    [Fact]
    public async Task AProjectThatCannotBeInspectedSaysSoAndTheOthersAreListed()
    {
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = Limit,
            Inspect = project =>
                Id(project) is "prj_a"
                    ? throw new InvalidOperationException("its settings are damaged")
                    : Task.FromResult(Live("ok")),
        };

        var projects = await catalog.ListAsync(Token);

        States(projects).Should().Equal("error", "ok", "ok");
        projects[0]["live"]!["detail"]!.GetValue<string>().Should().Be("its settings are damaged");
        projects[0]["live"]!["checks_failed"]!.GetValue<int>().Should().Be(0);
        (await catalog.FindAsync("prj_a", Token))["live"]!["state"]!.GetValue<string>().Should().Be("error");
    }

    [Fact]
    public async Task ACancelledRequestLeavesTheWorkToTheNext()
    {
        var started = 0;
        TaskCompletionSource<JsonObject> slow = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Patience = Limit,
            Inspect = async _ =>
            {
                Interlocked.Increment(ref started);
                return (JsonObject)(await slow.Task).DeepClone();
            },
        };
        using var closed = new CancellationTokenSource();
        var first = catalog.ListAsync(closed.Token);
        await UntilAsync(() => Task.FromResult(Volatile.Read(ref started) is 3));

        await closed.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        var retry = catalog.ListAsync(Token);
        var page = catalog.FindAsync("prj_a", Token);
        slow.SetResult(Live("ok"));

        States(await retry).Should().Equal("ok", "ok", "ok");
        (await page)["live"]!["state"]!.GetValue<string>().Should().Be("ok");
        started.Should().Be(3, "the retry and the project's page join the inspections already running");
    }

    [Fact]
    public async Task ARequestAfterAChangeDoesNotTakeWhatWasReadBeforeIt()
    {
        var running = 0;
        var most = 0;
        var state = "before";
        TaskCompletionSource<JsonObject> old = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource begun = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var catalog = new UiProjectCatalog(_lifecycle)
        {
            Inspect = async _ =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                var seen = Volatile.Read(ref state);
                begun.TrySetResult(); // only now: the test changes the state as soon as it knows
                var live = seen is "before" ? await old.Task : Live("after");
                Interlocked.Decrement(ref running);
                return live;
            },
        };
        var before = catalog.FindAsync("prj_a", Token);
        await begun.Task.WaitAsync(Limit, Token);

        Volatile.Write(ref state, "after");
        catalog.Forget();
        var after = catalog.FindAsync("prj_a", Token);
        var joined = catalog.FindAsync("prj_a", Token);
        old.SetResult(Live("before"));

        States([await before, await after, await joined]).Should().Equal("before", "after", "after");
        most.Should().Be(1, "a project is inspected by one at a time");
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Id(JsonObject project) => project["id"]!.GetValue<string>();

    private static JsonObject Live(string state) => ProjectOverview.Unread(state, "");

    private static string[] States(IEnumerable<JsonObject> projects) =>
        [.. projects.Select(p => p["live"]!["state"]!.GetValue<string>())];

    internal static async Task UntilAsync(Func<Task<bool>> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(Limit);
        while (!await done())
        {
            await Task.Delay(5, limit.Token);
        }
    }
}
