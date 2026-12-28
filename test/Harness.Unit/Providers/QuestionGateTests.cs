using AwesomeAssertions;
using Harness.Infrastructure.Processes.Shared;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>Agents' questions before background calls in a shared server's broker (TASK-0322), on a clock of its own.</summary>
public sealed class QuestionGateTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromMinutes(5);

    private readonly TimerClock _clock = new();
    private readonly QuestionGate _gate;
    private readonly object _agent = new();
    private readonly object _measurer = new();

    public QuestionGateTests() => _gate = new(Hold, _clock);

    [Fact]
    public async Task ABackgroundCallWaitsForTheWholeQuestionAlsoBetweenItsCalls()
    {
        (await _gate.EnterAsync(_measurer, "1")).Should().BeTrue("nothing is asked");
        _gate.Open(_agent, "q");
        _gate.CallStarted();
        var held = _gate.EnterAsync(_measurer, "2");
        _gate.CallEnded();

        held.IsCompleted.Should().BeFalse("the question's next call is still to come");
        _gate.Close(_agent, "q");

        (await held).Should().BeTrue();
        _gate.Waiting.Should().Be(0);
        _clock.Timers.Should().Be(0);
    }

    [Fact]
    public async Task ACallNobodyAnnouncedCountsAsAQuestion()
    {
        _gate.CallStarted();
        _gate.CallStarted();
        var held = _gate.EnterAsync(_measurer, "1");
        _gate.CallEnded();
        held.IsCompleted.Should().BeFalse("an older harness's second call is under way");
        _gate.CallEnded();

        (await held).Should().BeTrue();
    }

    [Fact]
    public async Task ABackgroundCallGoesThroughAfterTheHoldThoughQuestionsNeverPause()
    {
        _gate.Open(_agent, "q");
        var first = _gate.EnterAsync(_measurer, "1");
        _clock.Advance(Hold - TimeSpan.FromSeconds(1));
        var second = _gate.EnterAsync(_measurer, "2");
        first.IsCompleted.Should().BeFalse();

        _clock.Advance(TimeSpan.FromSeconds(1));

        (await first).Should().BeTrue();
        second.IsCompleted.Should().BeFalse("each call waits its own time");
    }

    [Fact]
    public async Task AConnectionThatEndsTakesItsQuestionsAndHeldCallsWithIt()
    {
        _gate.Open(_agent, "q");
        var other = new object();
        var held = _gate.EnterAsync(_measurer, "1");
        var gone = _gate.EnterAsync(other, "1");

        _gate.Leave(other);
        (await gone).Should().BeFalse();
        held.IsCompleted.Should().BeFalse();
        _gate.Leave(_agent);
        (await held).Should().BeTrue("the agent's session is gone");
    }

    [Fact]
    public async Task ACancelledCallIsNotHeldAnyMore()
    {
        _gate.Open(_agent, "q");
        var held = _gate.EnterAsync(_measurer, "7");

        _gate.Cancel(_agent, "7").Should().BeFalse("another connection's request has the same id");
        _gate.Cancel(_measurer, "7").Should().BeTrue();

        (await held).Should().BeFalse();
        _gate.Cancel(_measurer, "7").Should().BeFalse();
    }

    /// <summary>A clock that moves only when told, with one-shot timers.</summary>
    private sealed class TimerClock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public int Timers => _timers.Count;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, () => callback(state), _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var due in _timers.Where(timer => timer.Due <= _now).ToArray())
            {
                due.Fire();
            }
        }

        private sealed class Timer(TimerClock clock, Action fire, DateTimeOffset due) : ITimer
        {
            public DateTimeOffset Due { get; } = due;

            public void Fire() => fire();

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() => clock._timers.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
