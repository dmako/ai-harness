using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>The workspace a provider recorded and how doctor, harness ui and provider_status show it (TASK-0244).</summary>
public sealed class ProviderWorkspaceStateTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("harness-workspaces-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static ProviderWorkspace Loaded(string verdict = "ready") =>
        new()
        {
            State = "loaded",
            At = DateTimeOffset.UtcNow,
            Ms = 8300,
            Verdict = verdict,
            Projects = 21,
            Solution = Path.Combine("repo", "App.slnx"),
            Workspace = "ws-1",
            Shared = true,
            Key = "k",
        };

    private static ProviderWorkspaceView Show(ProviderWorkspace? recorded, bool alive = true) =>
        ProviderWorkspaceState.Describe("roslyn-backed-mcp", recorded, _ => alive);

    [Fact]
    public void WhatTheProviderRecordedIsReadBackForTheSameRepositoryWhicheverWayItsRootIsSpelled()
    {
        var store = new ProviderWorkspaces(_directory);
        var root = Path.Combine(_directory, "repo");
        store.Write(
            "roslyn-backed-mcp",
            root,
            Loaded() with
            {
                Stale = true,
                Errors = 2,
                Detail = "run dotnet restore",
            }
        );

        var read = store.Read("roslyn-backed-mcp", OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root);

        read.Should()
            .BeEquivalentTo(Loaded() with { Stale = true, Errors = 2, Detail = "run dotnet restore" }, options =>
                options.Excluding(workspace => workspace.At)
            );
        store.Read("other", root).Should().BeNull();
        store.Read("roslyn-backed-mcp", Path.Combine(_directory, "elsewhere")).Should().BeNull();
    }

    /// <summary>
    /// Windows refuses to replace a file that someone has open: a load's record was lost when harness ui or doctor read
    /// the one before it at that moment.
    /// </summary>
    [Fact]
    public void WhatIsRecordedWhileSomeoneReadsTheLastRecordIsNotLost()
    {
        new ProviderWorkspaces(_directory).Write("roslyn-backed-mcp", _directory, Loaded("loading"));
        using var reader = File.OpenRead(Directory.EnumerateFiles(_directory).Single());
        // the reader is done by the time the writer tries again
        var store = new ProviderWorkspaces(_directory) { Wait = _ => reader.Dispose() };

        store.Write("roslyn-backed-mcp", _directory, Loaded("ready"));

        store.Read("roslyn-backed-mcp", _directory)!.Verdict.Should().Be("ready");
    }

    [Fact]
    public void NothingRecordedOrAServerThatStoppedIsNotLoaded()
    {
        Show(null).State.Should().Be("not loaded");
        var stopped = Show(Loaded(), alive: false);
        stopped.State.Should().Be("not loaded");
        stopped.Level.Should().Be("ok");
        stopped.Recorded.Should().BeNull();
        stopped.Detail.Should().Contain("agent session loads it in the background");
    }

    [Fact]
    public void AReadyWorkspaceSaysWhatItHoldsAndHowLongItTook()
    {
        var ready = Show(Loaded());
        ready.State.Should().Be("ready");
        ready.Level.Should().Be("ok");
        ready.Detail.Should().Be("App.slnx loaded in 8.3 s, 21 projects");
        ready.Health().Fix.Should().BeNull();
        ready.Health().Level.Should().Be("ok");

        Show(Loaded(verdict: "")).Detail.Should().EndWith("readiness not reported yet");
    }

    [Theory]
    [InlineData("loading", "loading App.slnx since")]
    [InlineData("reloading", "reloading App.slnx after a solution or project change since")]
    public void ALoadOrReloadUnderWayIsShownAsSuchAndAQuestionWaitsForIt(string state, string start)
    {
        var view = Show(Loaded() with { State = state, Verdict = "" });
        view.State.Should().Be(state);
        view.Level.Should().Be("ok");
        view.Detail.Should().StartWith(start).And.EndWith("a question waits for it");
    }

    [Theory]
    [InlineData("restore-needed", "Run `dotnet restore`", "warn", "Run `dotnet restore`")]
    [InlineData("restore-needed", "", "warn", "dotnet restore")]
    [InlineData("build-needed", "Run `dotnet build` once", "warn", "Run `dotnet build` once")]
    [InlineData("build-needed", "", "warn", "dotnet build")]
    [InlineData("analyzer-limited", "Some analyzers did not load", "ok", null)]
    public void AVerdictOtherThanReadyIsShownWithWhatTheServerSaysToDoAndARestoreOrBuildWarns(
        string verdict,
        string hint,
        string level,
        string? fix
    )
    {
        var view = Show(Loaded(verdict) with { Errors = 3, Detail = hint });
        view.State.Should().Be(verdict);
        view.Level.Should().Be(level);
        view.Detail.Should()
            .Be(
                $"App.slnx loaded in 8.3 s but {verdict}, 21 projects, 3 workspace errors"
                    + (hint.Length > 0 ? ": " + hint : "")
            );
        var check = view.Health();
        check.Level.Should().Be(level);
        check.Fix.Should().Be(fix);
    }

    [Fact]
    public void AWorkspaceBehindTheFilesIsStale()
    {
        var view = Show(Loaded() with { Stale = true });
        view.State.Should().Be("stale");
        view.Level.Should().Be("warn");
    }

    [Fact]
    public void AFailedLoadSaysTheServersErrorAndOffersToLoadItAgain()
    {
        var view = Show(Loaded() with { State = "failed", Ms = 2100, Detail = "The Request timer expired after 2,1s" });
        view.State.Should().Be("failed");
        view.Level.Should().Be("warn");
        view.Detail.Should().Be("loading App.slnx failed in 2.1 s: The Request timer expired after 2,1s");
        var check = view.Health();
        check.Name.Should().Be("workspace");
        check.Detail.Should().StartWith("roslyn-backed-mcp: loading App.slnx failed");
        check.Fix.Should().StartWith("harness doctor --fix workspace");
    }

    [Fact]
    public void ASharedWorkspaceIsHeldOnlyByTheServerThatLoadedItOrHadItsLoadReplayed()
    {
        var started = DateTimeOffset.UtcNow;
        var server = new SharedServerRecord { Key = "k", ServerStartedAt = started };
        var recordedBefore = Loaded() with { At = started.AddMinutes(-5) };

        server
            .Holds(recordedBefore)
            .Should()
            .BeFalse("a server started after the load, without one of its own, is empty");
        (server with { LoadedAt = started.AddSeconds(20) })
            .Holds(recordedBefore)
            .Should()
            .BeTrue("the load was replayed");
        server.Holds(Loaded() with { State = "loading", At = started.AddSeconds(1) }).Should().BeTrue();
        (server with { LoadedAt = started }).Holds(Loaded() with { Key = "other" }).Should().BeFalse();
        (server with { LoadedAt = started }).Holds(Loaded() with { Shared = false }).Should().BeFalse();
        new SharedServerRecord { Key = "k" }
            .Holds(Loaded())
            .Should()
            .BeFalse("no server process runs");
    }
}
