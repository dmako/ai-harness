using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The codebase-memory pack against a fake server (TASK-0323): the project name is remembered and checked instead of
/// looked up in every process, and a refresh that meets another index run or is aborted is asked again. The messages are
/// those of codebase-memory 0.11 to 0.13.
/// </summary>
[Collection("Provider processes")]
public sealed class CodebaseMemoryProjectTests : IDisposable
{
    private const string Unknown = """{"error":"project not found or not indexed","hint":"Use list_projects"}""";
    private const string Busy = "another index operation for this project is active with different options";
    private const string Aborted = """{"project":"known","status":"aborted_previous_preserved","hint":"Retry"}""";
    private const string Indexed = """{"project":"known","status":"indexed"}""";
    private const string Rows = """{"rows":[["known.A","Class","A.cs","1-6",-5]],"has_more":false}""";

    private readonly ProviderFixture _fixture = new();
    private readonly ProviderConfiguration _configuration;
    private readonly ProjectNameMemo _names;
    private readonly RefreshClock _clock = new();
    private readonly ConcurrentQueue<(string Kind, bool Skipped, string Error)> _reported = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public CodebaseMemoryProjectTests()
    {
        _fixture.Write("config.toml", "[providers.codebase-memory]\n");
        _configuration = ConfigurationLoader.LoadFiles("", Path.Combine(_fixture.Root, "config.toml")).Value.Providers[
            "codebase-memory"
        ] with
        {
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "normal", _fixture.Root],
            TimeoutMs = 10000,
        };
        _names = new(Path.Combine(_fixture.Root, "names"));
        Directory.CreateDirectory(Path.Combine(_fixture.Root, "index"));
        Known("known");
        _fixture.Write("search_graph.json", Rows);
        _fixture.Write("index_repository.json", Indexed);
    }

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task ANameFoundOnceSparesListingTheProjectsInEveryLaterSessionAndSync()
    {
        await using (var first = Provider())
        {
            (await SearchAsync(first)).Error.Should().BeNull();
        }

        Calls().Should().Equal("list_projects", "search_graph");
        await using (var session = Provider())
        {
            (await SearchAsync(session)).Items.Should().ContainSingle();
            (await SearchAsync(session)).Error.Should().BeNull();
        }

        Calls().Should().Equal("index_status", "search_graph", "search_graph");
        await using (var sync = Provider())
        {
            (await RefreshAsync(sync)).Skipped.Should().BeFalse();
            (await SearchAsync(sync)).Error.Should().BeNull();
        }

        Calls().Should().Equal("index_status", "index_repository", "search_graph");
        _reported.Should().OnlyContain(call => !call.Skipped && call.Error.Length == 0);
    }

    [Theory]
    [InlineData("renamed")]
    [InlineData("another repository's")]
    [InlineData("without the call")]
    [InlineData("not JSON")]
    public async Task ARememberedNameThatIsNoLongerThisRepositorysIsFoundAgain(string change)
    {
        _names.Remember("codebase-memory", _fixture.Root, "old");
        Known("new");
        switch (change)
        {
            case "renamed":
                Fail("index_status", Unknown);
                break;
            case "another repository's":
                Status(Path.Combine(_fixture.Root, "elsewhere"));
                break;
            case "without the call":
                _fixture.Write("index_status.protocol-error", "unknown tool: index_status");
                break;
            default:
                _fixture.Write("index_status.json", "project: old");
                break;
        }

        await using var provider = Provider();
        (await SearchAsync(provider)).Error.Should().BeNull();
        Calls().Should().Equal("index_status", "list_projects", "search_graph");
        Project().Should().Be("new");
        _names.Recall("codebase-memory", _fixture.Root).Should().Be("new");
        if (change is "renamed")
        {
            _reported.Should().Contain(call => call.Kind == "harness:project.check" && call.Skipped);
        }
    }

    [Fact]
    public async Task ARemovedIndexIsNoticedAndSaidToBeMissing()
    {
        _names.Remember("codebase-memory", _fixture.Root, "known");
        Fail("index_status", Unknown);
        _fixture.Write("list_projects.json", """{"projects":[]}""");
        await using var provider = Provider(notIndexed: true);
        (await RefreshAsync(provider)).Skipped.Should().BeTrue();
        Calls().Should().Equal("index_status", "list_projects");
        _names.Recall("codebase-memory", _fixture.Root).Should().BeEmpty();

        // the next sync hears it from the memo, without the server
        await using var next = Provider(notIndexed: true);
        (await RefreshAsync(next)).Skipped.Should().BeTrue();
        Calls().Should().BeEmpty();
    }

    [Fact]
    public async Task ANameThatStopsBeingKnownWhileASessionRunsIsFoundAgainOnce()
    {
        await using var provider = Provider();
        (await SearchAsync(provider)).Error.Should().BeNull();
        Calls();
        File.Delete(Path.Combine(_fixture.Root, "search_graph.json"));
        _fixture.Write(
            "search_graph.keyed.json",
            $$"""{"key":"project","errors":{"known":{{Unknown}}},"default":{{Rows}}}"""
        );
        Known("again");
        var answer = await SearchAsync(provider);
        answer.Error.Should().BeNull();
        answer.Items.Should().ContainSingle();
        _names.Recall("codebase-memory", _fixture.Root).Should().Be("again");
        Calls().Where(call => call == "list_projects").Should().ContainSingle();

        // still unknown after it was found again: the error is the answer, not a loop
        _fixture.Write(
            "search_graph.keyed.json",
            $$"""{"key":"project","errors":{"again":{{Unknown}}},"default":{{Rows}}}"""
        );
        (await SearchAsync(provider)).Error!.Message.Should().Contain("project not found");
        Calls().Where(call => call == "list_projects").Should().ContainSingle();
    }

    [Fact]
    public async Task AServerThatCannotStartKeepsTheRememberedName()
    {
        _names.Remember("codebase-memory", _fixture.Root, "known");
        await using var provider = GenericMcpProvider.Build(
            "codebase-memory",
            _configuration with
            {
                Args = [ProviderFixture.Worker, "fail-start", _fixture.Root],
            },
            _fixture.Root,
            new ProviderProcessFactory(),
            projectNames: _names
        );
        await FluentActions.Awaiting(() => SearchAsync(provider)).Should().ThrowAsync<IOException>();
        _names.Recall("codebase-memory", _fixture.Root).Should().Be("known");
    }

    [Fact]
    public async Task NotKnownIsForgottenOnlyWhenThisRepositorysIndexAppears()
    {
        _fixture.Write("list_projects.json", """{"projects":[]}""");
        async Task<string[]> SyncAsync()
        {
            await using var provider = Provider(notIndexed: true);
            (await RefreshAsync(provider)).Skipped.Should().BeTrue();
            return Calls();
        }

        (await SyncAsync()).Should().Equal("list_projects");
        Index("C-repos-another-repository.db");
        Index("C-repos-another-repository.db.adr.db");
        Index("activity.db");
        (await SyncAsync()).Should().BeEmpty("another repository's index says nothing of this one");

        Index(NameOf(_fixture.Root) + ".db");
        (await SyncAsync()).Should().Equal("list_projects");
        (await SyncAsync()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("/home/me/my app@2", "home-me-my-app-2.db", true)]
    [InlineData("/home/me/my app@2", "private-home-me-my-app-2.db", true)]
    [InlineData("/home/me/my app@2", "home-me-my-app-2-worktree.db", false)]
    [InlineData("/home/me/app", "home-you-app.db", false)]
    [InlineData("/home/me/číslo", "home-me-c48dc3adslo.db", true)]
    public void AnIndexFileCountsWhenItCanBeNamedAfterTheRepositorysPath(string root, string file, bool counts)
    {
        var index = Path.Combine(_fixture.Root, "index");
        var before = NotIndexedMemo.Fingerprint("configuration", index, [root]);
        Index(file);
        (NotIndexedMemo.Fingerprint("configuration", index, [root]) != before).Should().Be(counts);
        NotIndexedMemo.Fingerprint("configuration", index).Should().NotBe(before, "without a root every file counts");
    }

    [Fact]
    public async Task ARefreshThatMeetsAnotherIndexRunWaitsForItsEnd()
    {
        Fail("index_repository", Busy);
        _clock.OnPause = pause =>
        {
            if (pause is 3)
            {
                Succeed("index_repository", Indexed);
            }
        };
        await using var provider = Provider(linked: true);
        var refreshed = await RefreshAsync(provider);
        refreshed.Should().Be(new RefreshResult(false, "index_repository: " + Indexed));
        Calls().Where(call => call == "index_repository").Should().HaveCount(4);
        var calls = Refreshes();
        calls.Should().HaveCount(4);
        calls[..3].Should().OnlyContain(call => call.Skipped && call.Error == Busy, "nothing is broken");
        calls[3].Should().Be(("harness:index.refresh", false, ""));
    }

    [Fact]
    public async Task ARefreshStillInTheWayOfAnotherRunAtTheBoundIsPendingAndNoFailure()
    {
        Fail("index_repository", Busy);
        await using var provider = Provider();
        var refreshed = await RefreshAsync(provider);
        refreshed.Pending.Should().BeTrue();
        refreshed.Skipped.Should().BeFalse();
        refreshed.Detail.Should().Contain("still busy after 30 s").And.Contain("the next sync");
        _clock.Pauses.Should().Be((int)(GenericMcpProvider.RefreshBound / GenericMcpProvider.RefreshPause));
        Refreshes().Should().OnlyContain(call => call.Skipped);
    }

    [Fact]
    public async Task AnAbortedRefreshIsAskedAgain()
    {
        Fail("index_repository", Aborted);
        _clock.OnPause = _ => Succeed("index_repository", Indexed);
        await using var provider = Provider();
        (await RefreshAsync(provider)).Should().Be(new RefreshResult(false, "index_repository: " + Indexed));
        Refreshes().Select(call => call.Skipped).Should().Equal(true, false);
    }

    [Fact]
    public async Task ARefreshThatStaysAbortedFails()
    {
        Fail("index_repository", Aborted);
        await using var provider = Provider();
        var failure = await FluentActions
            .Awaiting(() => RefreshAsync(provider))
            .Should()
            .ThrowAsync<ProviderException>();
        failure.Which.Message.Should().Contain("aborted_previous_preserved");
        Refreshes().Select(call => call.Skipped).Should().Equal(true, true, false);
        _clock.Pauses.Should().Be(GenericMcpProvider.RefreshReruns);
    }

    [Fact]
    public async Task ARefreshThatReallyFailsIsNotAskedAgain()
    {
        Fail("index_repository", """{"status":"persist_failed"}""");
        await using var provider = Provider();
        await FluentActions.Awaiting(() => RefreshAsync(provider)).Should().ThrowAsync<ProviderException>();
        _clock.Pauses.Should().Be(0);
        Refreshes().Should().ContainSingle().Which.Skipped.Should().BeFalse();
    }

    [Fact]
    public async Task ACancelledRefreshStopsWaiting()
    {
        Fail("index_repository", Busy);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _clock.OnPause = _ => cancelled.Cancel();
        await using var provider = Provider();
        await FluentActions
            .Awaiting(() => ((IProviderRefresher)provider).RefreshAsync(new(), cancelled.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        _clock.Pauses.Should().Be(1);
    }

    /// <summary>
    /// codebase-memory joins a call to the run its watcher has under way when both have the same options, and refuses
    /// one with others: index_worktree is an option its watcher does not pass.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyALinkedWorktreePassesAnOptionTheWatcherDoesNot(bool linked)
    {
        await using var provider = Provider(linked: linked);
        (await RefreshAsync(provider)).Skipped.Should().BeFalse();
        using var arguments = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(_fixture.Root, "index_repository.args"), Token)
        );
        arguments
            .RootElement.EnumerateObject()
            .Select(argument => argument.Name)
            .Should()
            .BeEquivalentTo(linked ? ["repo_path", "index_worktree"] : new[] { "repo_path" });
    }

    private IProvider Provider(bool notIndexed = false, bool linked = false)
    {
        var provider = GenericMcpProvider.Build(
            "codebase-memory",
            _configuration,
            _fixture.Root,
            new ProviderProcessFactory(),
            new Dictionary<string, string?>
            {
                ["HARNESS_PROVIDER_CALLS"] = Path.Combine(_fixture.Root, "calls.log"),
                ["CBM_CACHE_DIR"] = Path.Combine(_fixture.Root, "index"),
            },
            timeProvider: _clock,
            linkedWorktree: linked,
            notIndexed: notIndexed ? new NotIndexedMemo(Path.Combine(_fixture.Root, "memo")) : null,
            projectNames: _names
        );
        ((IProviderCallSource)provider).SetCallObserver(
            (result, request) => _reported.Enqueue((request.Capability, result.Skipped, result.Error?.Message ?? ""))
        );
        return provider;
    }

    private static Task<ProviderResult> SearchAsync(IProvider provider) =>
        provider.ExecuteAsync(new(Capabilities.SymbolSearch, "A"), Token);

    private static Task<RefreshResult> RefreshAsync(IProvider provider) =>
        ((IProviderRefresher)provider).RefreshAsync(new(), Token);

    private (string Kind, bool Skipped, string Error)[] Refreshes() =>
        _reported.Where(call => call.Kind == "harness:index.refresh").ToArray();

    /// <summary>The tools called since the last look, in order.</summary>
    private string[] Calls()
    {
        var log = Path.Combine(_fixture.Root, "calls.log");
        var calls = File.Exists(log) ? File.ReadAllLines(log) : [];
        File.Delete(log);
        return calls;
    }

    private string Project()
    {
        using var arguments = JsonDocument.Parse(File.ReadAllText(Path.Combine(_fixture.Root, "search_graph.args")));
        return arguments.RootElement.GetProperty("project").GetString()!;
    }

    private void Known(string name)
    {
        _fixture.Write(
            "list_projects.json",
            JsonSerializer.Serialize(new { projects = new[] { new { root_path = _fixture.Root, name } } })
        );
        Status(_fixture.Root);
    }

    /// <summary>index_status's answer, with the path spelled as codebase-memory records it.</summary>
    private void Status(string root) =>
        _fixture.Write(
            "index_status.json",
            JsonSerializer.Serialize(
                new
                {
                    status = "ready",
                    root_path = root.Replace('\\', '/'),
                    note = "its text says project not found",
                }
            )
        );

    private void Fail(string tool, string answer)
    {
        _fixture.Write(tool + ".json", answer);
        _fixture.Write(tool + ".error", "");
    }

    private void Succeed(string tool, string answer)
    {
        File.Delete(Path.Combine(_fixture.Root, tool + ".error"));
        _fixture.Write(tool + ".json", answer);
    }

    private void Index(string file) => File.WriteAllText(Path.Combine(_fixture.Root, "index", file), "");

    /// <summary>The name codebase-memory derives from a path.</summary>
    private static string NameOf(string path) =>
        string.Join('-', path.Split(['/', '\\', ':'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>A clock on which a refresh's pause is over at once, however long, and nothing else passes.</summary>
    private sealed class RefreshClock : TimeProvider
    {
        private long _ticks;

        public Action<int>? OnPause { get; set; }
        public int Pauses { get; private set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime != GenericMcpProvider.RefreshPause)
            {
                return System.CreateTimer(callback, state, dueTime, period);
            }

            Interlocked.Add(ref _ticks, dueTime.Ticks);
            Pauses++;
            OnPause?.Invoke(Pauses);
            return System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
