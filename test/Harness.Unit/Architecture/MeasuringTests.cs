using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Storage;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>The background measurer's pace, questions and queue (TASK-0301), on a clock of their own.</summary>
public sealed class MeasuringTests : IDisposable
{
    private const int Limit = 20;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(60);

    private readonly string _directory = Directory.CreateTempSubdirectory("harness-measuring-").FullName;
    private readonly JumpingClock _clock = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task FiveTimesTheLimitIsAskedCompletelyWithoutARefusal()
    {
        var server = new Server(_clock);
        var part = Part(server, 5 * Limit);

        var pace = await AskAsync(part, server, Token);

        server.Answered.Should().HaveCount(5 * Limit).And.OnlyHaveUniqueItems();
        (pace.Calls, pace.Refusals, server.Refused.Count).Should().Be((5 * Limit, 0, 0));
        part.End.Should().Be((null, false));
    }

    [Fact]
    public async Task AnAgentUsingItsHalfOfTheLimitIsNeverRefused()
    {
        var server = new Server(_clock);
        var agentRefused = 0;
        // as often as the measurer, except for one call in ten
        server.Before = question => agentRefused += question % 10 is 0 || server.Try() ? 0 : 1;

        var pace = await AskAsync(Part(server, 5 * Limit), server, Token);

        server.Answered.Should().HaveCount(5 * Limit);
        (agentRefused, pace.Refusals).Should().Be((0, 0));
    }

    [Fact]
    public async Task ARefusalPausesAWholeWindowAsksOnlyThatQuestionAgainAndIsNoFailure()
    {
        var server = new Server(_clock);
        // an agent takes everything that is left, twice
        server.Before = question =>
        {
            if (question is 5 or 25 && server.Refused.TrueForAll(asked => asked.Question != question))
            {
                Enumerable.Range(0, Limit).Count(_ => server.Try()).Should().BePositive();
            }
        };
        var part = Part(server, 2 * Limit);

        var pace = await AskAsync(part, server, Token);

        server.Refused.Select(refused => refused.Question).Should().Equal(5, 25);
        pace.Refusals.Should().Be(2);
        foreach (var (_, at) in server.Refused)
        {
            server.Asked.Where(next => next > at).Min().Should().BeOnOrAfter(at + Window, "no call within the window");
        }

        server.Answered.Should().HaveCount(2 * Limit).And.OnlyHaveUniqueItems();
        part.End.Should().Be((null, false));
        part.Saves.Should().NotContain(save => save.Failed);
    }

    [Fact]
    public async Task StoppedHalfwayItKeepsTheAnswersAndTheNextRunAsksOnlyTheRest()
    {
        var server = new Server(_clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        server.Before = question =>
        {
            if (question is 9)
            {
                stop.Cancel();
            }
        };
        var first = Part(server, 2 * Limit);

        var ask = async () => await AskAsync(first, server, stop.Token);

        await ask.Should().ThrowAsync<OperationCanceledException>();
        first.End.Should().Be(("the measuring was stopped", false));
        first.Kept.Should().Be(server.Answered.Count).And.BeInRange(9, 10);

        server.Before = null;
        await AskAsync(Part(server, 2 * Limit, skip: first.Kept), server, Token);
        server.Answered.Should().HaveCount(2 * Limit).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task AQuestionThatFailsTwiceIsLeftOutWithItsReasonAndTheOthersAreAnswered()
    {
        var server = new Server(_clock) { Fails = question => question is 3 };
        var part = Part(server, 10);

        await AskAsync(part, server, Token);

        server.Answered.Should().HaveCount(9);
        part.End.Should().Be(("fake: no such type", true));
    }

    [Fact]
    public async Task AServerThatFailsEveryQuestionIsGivenUpSoon()
    {
        var server = new Server(_clock) { Fails = _ => true };
        var part = Part(server, 100);

        await AskAsync(part, server, Token);

        server.Asked.Should().HaveCount(4, "one more than three beside those under way");
        part.End.Should().Be(("fake: no such type", true));
    }

    [Fact]
    public async Task AServerThatWasStoppedIsNotStartedAgainAndIsNoFailure()
    {
        var server = new Server(_clock);
        server.Before = question => server.Running = question < 6;
        var part = Part(server, 20);

        await AskAsync(part, server, Token);

        server.Asked.Should().HaveCount(7);
        part.End.Should().Be((MeasureQuestions.ServerStopped, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestionsUnderWayThatBreakWhenTheAskingEndsDoNotLoseItsEnd(bool cancelled)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        List<(string? Reason, bool Failed)> saves = [];
        var part = new MeasurePart
        {
            What = "side effects",
            Provider = null!,
            Width = 4,
            Questions = [Breaks, Breaks, Breaks, Ends],
            Save = (reason, failed) => saves.Add((reason, failed)),
        };
        using var questions = new MeasureQuestions(part, new(Limit, Window, _clock), () => true, _clock);

        var ask = async () => await questions.AskAsync(stop.Token);

        if (cancelled)
        {
            await ask.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await ask.Should().NotThrowAsync();
        }

        saves[^1].Should().Be((cancelled ? "the measuring was stopped" : MeasureQuestions.ServerStopped, false));

        // the connection breaks under a question when its server is stopped
        static async Task<bool> Breaks(CancellationToken token)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new ProviderException("fake", "the connection was closed");
        }

        async Task<bool> Ends(CancellationToken token)
        {
            if (cancelled)
            {
                await stop.CancelAsync();
            }

            return cancelled;
        }
    }

    [Fact]
    public async Task ProjectsAreMeasuredOneAfterAnotherOnceHoweverOftenTheyWereAskedFor()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "a"));
        queue.Add(new("prj_a", "a"));
        queue.Add(new("prj_b", "b"));
        var (running, most) = (0, 0);
        List<string> measured = [];
        await Measurer(queue, "1", async (request, token) =>
            {
                most = Math.Max(most, Interlocked.Increment(ref running));
                queue.State(request.ProjectId).Should().Be(MeasureState.Asking);
                measured.Add(request.Root);
                if (measured.Count is 1)
                {
                    // asked for again while it is measured, by a sync that saw newer files
                    queue.Add(request);
                }

                await Task.Yield();
                Interlocked.Decrement(ref running);
                token.ThrowIfCancellationRequested();
            })
            .RunAsync(Token);

        most.Should().Be(1);
        measured.Should().BeEquivalentTo("a", "a", "b");
        queue.Any().Should().BeFalse();
        queue.State("prj_a").Should().Be(MeasureState.None);
    }

    [Fact]
    public async Task ASecondMeasurerLeavesTheWorkToTheFirstAndANewerVersionTakesItOver()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "a"));
        var started = new TaskCompletionSource();
        var first = Measurer(queue, "1", async (_, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            })
            .RunAsync(Token);
        await started.Task.WaitAsync(Token);

        List<string> measured = [];
        await Measurer(queue, "1", Measure).RunAsync(Token);
        measured.Should().BeEmpty();
        first.IsCompleted.Should().BeFalse();

        await Measurer(queue, "2", Measure).RunAsync(Token);
        await first;
        measured.Should().Equal("a");

        Task Measure(MeasureRequest request, CancellationToken token)
        {
            measured.Add(request.Root);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task AMeasurerThatRemovedItsRecordButStillHoldsTheLockIsWaitedFor()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "a"));
        var old = BackgroundServerRun.TryStart(queue.Measurer, "old", "1")!;
        old.Listening();
        List<string> measured = [];

        var next = Measurer(queue, "2", (request, _) =>
            {
                measured.Add(request.Root);
                return Task.CompletedTask;
            })
            .RunAsync(Token);
        while (!File.Exists(queue.Measurer.Stop))
        {
            await Task.Delay(10, Token);
        }

        // the first half of the old one's end, which the next one may see at any time
        queue.Measurer.Clear();
        (await Task.WhenAny(next, Task.Delay(500, Token)))
            .Should()
            .NotBe(next, "it would leave the project unmeasured");
        old.Dispose();

        await next;
        measured.Should().Equal("a");
    }

    [Fact]
    public async Task AProjectThatFailsIsTriedOnceMoreAfterTheOthers()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "passes"));
        queue.Add(new("prj_b", "stays"));
        queue.Add(new("prj_c", "none"));
        // the queue goes by age: older than a request made in this test, whatever the clock's steps
        foreach (var (project, minutes) in new[] { ("prj_a", 3), ("prj_b", 2), ("prj_c", 1) })
        {
            File.SetLastWriteTimeUtc(
                Path.Combine(_directory, project + ".request"),
                DateTime.UtcNow.AddMinutes(-minutes)
            );
        }

        List<string> tried = [];

        await Measurer(queue, "1", (request, _) =>
            {
                tried.Add(request.Root);
                return request.Root is "stays" || request.Root is "passes" && tried.Count(root => root is "passes") is 1
                    ? throw new IOException("the database is locked")
                    : Task.CompletedTask;
            })
            .RunAsync(Token);

        tried.Take(3).Should().Equal("passes", "stays", "none");
        tried.Skip(3).Should().BeEquivalentTo("passes", "stays");
        queue.Any().Should().BeFalse();
    }

    [Fact]
    public async Task ARequestMadeWhileAMeasurerIsBeingStartedStartsOneWhenThatOneHasEnded()
    {
        var queue = new MeasureQueue(_directory);
        var absent = Path.Combine(_directory, "absent-harness");
        var starting = await queue.Measurer.LockCommandAsync(TimeSpan.Zero, Token);

        var requested = new BackgroundMeasuring(queue, new(absent, []), "1").RequestAsync(
            new MeasureRequest("prj_a", "a"),
            Token
        );
        while (!queue.Any())
        {
            await Task.Delay(10, Token);
        }

        starting!.Dispose();

        (await requested).Should().NotBeNull("it tried to start a measurer, which is not there");
    }

    [Fact]
    public void AnswersAreStoredAlthoughSomeoneReadsTheFormerOnes()
    {
        // the file behind every store of measured answers
        var file = new MeasurementFile<MutationMeasurement>(_directory, "mutations.json");
        file.Save(Answers("first"));
        using var reader = File.OpenRead(file.FilePath);
        var waits = 0;

        // the reader is done only once the save has found the file held, however slow the machine is
        file.Save(Answers("second"), () =>
        {
            waits++;
            reader.Dispose();
        });

        if (OperatingSystem.IsWindows())
        {
            waits.Should().BePositive("Windows replaces no file that is open");
        }

        file.Load()!.Commit.Should().Be("second");
        Directory.GetFiles(_directory, "*.tmp").Should().BeEmpty();

        static MutationMeasurement Answers(string commit) =>
            new()
            {
                Source = "fake",
                Commit = commit,
                MeasuredAt = "",
                Total = 0,
                Files = new Dictionary<string, MutationFile>(),
            };
    }

    [Fact]
    public async Task AProjectAskedForNoMoreEndsAndTheNextOneGoesOn()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "a"));
        File.SetLastWriteTimeUtc(Path.Combine(_directory, "prj_a.request"), DateTime.UtcNow.AddMinutes(-1));
        queue.Add(new("prj_b", "b"));
        List<string> ended = [];
        await Measurer(queue, "1", async (request, token) =>
            {
                if (request.Root is "a")
                {
                    queue.Withdraw("prj_a");
                    queue.State("prj_a").Should().Be(MeasureState.None);
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }

                ended.Add(request.Root);
            })
            .RunAsync(Token);

        ended.Should().Equal("b");
        queue.Any().Should().BeFalse();
    }

    [Fact]
    public void WhatACrashCutShortWaitsAgain()
    {
        var queue = new MeasureQueue(_directory);
        queue.Add(new("prj_a", "a"));
        queue.Take().Should().Be(new MeasureRequest("prj_a", "a"));
        queue.Any().Should().BeFalse();

        queue.Recover();

        queue.Take().Should().Be(new MeasureRequest("prj_a", "a"));
    }

    private static BackgroundMeasurer Measurer(
        MeasureQueue queue,
        string version,
        Func<MeasureRequest, CancellationToken, Task> measure
    ) => new(queue, Guid.NewGuid().ToString("N"), version, measure, TextWriter.Null) { LockLimit = TimeSpan.Zero };

    private async Task<MeasurePace> AskAsync(Recorded part, Server server, CancellationToken token)
    {
        var pace = new MeasurePace(Limit, Window, _clock);
        using var questions = new MeasureQuestions(part.Asked, pace, () => server.Running, _clock);
        await questions.AskAsync(token);
        return pace;
    }

    private static Recorded Part(Server server, int count, int skip = 0) => new(server, count, skip);

    /// <summary>A part of numbered questions that notes what was saved.</summary>
    private sealed class Recorded
    {
        public Recorded(Server server, int count, int skip) =>
            Asked = new()
            {
                What = "side effects",
                Provider = null!,
                Width = 1,
                Questions =
                [
                    .. Enumerable
                        .Range(skip, count - skip)
                        .Select(question =>
                            (Func<CancellationToken, Task<bool>>)(token => server.AskAsync(question, token))
                        ),
                ],
                Save = (reason, failed) =>
                {
                    Saves.Add((reason, failed));
                    Kept = server.Answered.Count;
                },
            };

        public MeasurePart Asked { get; }
        public List<(string? Reason, bool Failed)> Saves { get; } = [];
        public int Kept { get; private set; }
        public (string? Reason, bool Failed) End => Saves[^1];
    }

    /// <summary>A server that refuses calls past the limit as Roslyn-Backed-MCP does: a sliding window of answered ones.</summary>
    private sealed class Server(TimeProvider clock)
    {
        private readonly Queue<DateTimeOffset> _window = new();

        public Action<int>? Before { get; set; }
        public Func<int, bool> Fails { get; init; } = _ => false;
        public bool Running { get; set; } = true;
        public List<int> Answered { get; } = [];
        public List<DateTimeOffset> Asked { get; } = [];
        public List<(int Question, DateTimeOffset At)> Refused { get; } = [];

        public bool Try()
        {
            var now = clock.GetUtcNow();
            while (_window.TryPeek(out var oldest) && oldest <= now - Window)
            {
                _window.Dequeue();
            }

            if (_window.Count >= Limit)
            {
                return false;
            }

            _window.Enqueue(now);
            return true;
        }

        public Task<bool> AskAsync(int question, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Before?.Invoke(question);
            Asked.Add(clock.GetUtcNow());
            if (!Try())
            {
                Refused.Add((question, clock.GetUtcNow()));
                throw new ProviderException("fake", "The request rate limit was exceeded.") { RateLimited = true };
            }

            if (Fails(question))
            {
                throw new ProviderException("fake", "no such type");
            }

            Answered.Add(question);
            return Task.FromResult(true);
        }
    }

    /// <summary>A clock that jumps to the end of every wait: minutes pass at once.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _now;

        public override long GetTimestamp() => _now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero)
            {
                _now += dueTime;
            }

            // later: Task.Delay stores the timer first
            return new Timer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
    }
}
