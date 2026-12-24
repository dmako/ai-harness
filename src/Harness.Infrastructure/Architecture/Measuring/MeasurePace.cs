namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>
/// How fast the background measurer may ask a server that refuses calls past a limit (TASK-0301). Roslyn-Backed-MCP
/// counts the calls it answered in the last window, all sessions together, so the measurer takes half the limit,
/// evenly spaced, and leaves the other half to the agents. A refusal means they needed more than their half: it then
/// asks nothing for a whole window.
/// </summary>
/// <param name="limit">The calls the server answers per <paramref name="window"/>.</param>
/// <param name="window">The server's window.</param>
/// <param name="clock">Tells and waits for the time.</param>
public sealed class MeasurePace(int limit, TimeSpan window, TimeProvider clock)
{
    private readonly Lock _gate = new();
    private readonly TimeSpan _apart = window / Math.Max(1, limit / 2);
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private DateTimeOffset _paused = DateTimeOffset.MinValue;
    private int _calls;
    private int _refusals;

    /// <summary>How many calls were let through.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>How many of them the server refused.</summary>
    public int Refusals => Volatile.Read(ref _refusals);

    /// <summary>Waits for the next call's turn.</summary>
    public async Task WaitAsync(CancellationToken token)
    {
        while (true)
        {
            var wait = Reserve();
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, clock, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                // a call refused meanwhile voids this turn
                if (_paused <= clock.GetUtcNow())
                {
                    _calls++;
                    return;
                }
            }
        }
    }

    /// <summary>The server refused a call: no call for a whole window.</summary>
    public void Refused()
    {
        lock (_gate)
        {
            _refusals++;
            _paused = clock.GetUtcNow() + window;
            _next = _paused;
        }
    }

    private TimeSpan Reserve()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var turn = _next > now ? _next : now;
            _next = turn + _apart;
            return turn - now;
        }
    }
}
