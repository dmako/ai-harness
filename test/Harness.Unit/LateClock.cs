namespace Harness.Unit;

/// <summary>
/// A clock that stands still until <paramref name="start"/>, its timers too: on a busy machine a short limit would else
/// be over before what it limits has begun.
/// </summary>
internal sealed class LateClock(Task start) : TimeProvider
{
    private readonly long _still = System.GetTimestamp();

    public override long GetTimestamp() => start.IsCompleted ? System.GetTimestamp() : _still;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        _ = start.ContinueWith(_ => timer.Change(dueTime, period), TaskScheduler.Default);
        return timer;
    }
}
