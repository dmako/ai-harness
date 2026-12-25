using System.Diagnostics.CodeAnalysis;

namespace Harness.Infrastructure.Projects;

/// <summary>
/// Results that are costly to make, kept in memory while what they were made from is unchanged. Requests for the same
/// one at the same time make it once; when all of them have gone, making it is cancelled. Results are handed out as they
/// are, so they must not change. A failure is not kept.
/// </summary>
/// <param name="most">How many are kept.</param>
/// <param name="space">How much they may take together, as <paramref name="size"/> tells it; the newest always stays.</param>
/// <param name="size">What one takes.</param>
public sealed class SharedResults<T>(int most, long space, Func<T, long> size)
    where T : class
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Work> _works = new(StringComparer.Ordinal);
    private long _clock;

    private sealed class Work(string key)
    {
        public string Key { get; } = key;
        public Task<T> Result { get; set; } = null!;
        public Action Cancel { get; set; } = () => { };
        public int Waiting { get; set; }
        public long Used { get; set; }
        public long Size { get; set; }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _works.Count;
            }
        }
    }

    /// <param name="name">What is asked for; a new key replaces its result.</param>
    /// <param name="key">The state it is made from, taken before asking.</param>
    /// <param name="make">Makes it; its token ends when nobody waits any more.</param>
    /// <param name="token">Ends this request's waiting.</param>
    public async Task<T> GetAsync(
        string name,
        string key,
        Func<CancellationToken, Task<T>> make,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(make);
        token.ThrowIfCancellationRequested();
        Work work;
        lock (_lock)
        {
            if (!_works.TryGetValue(name, out work!) || work.Key != key)
            {
                work = Start(key, make);
                _works[name] = work;
            }

            work.Waiting++;
            work.Used = ++_clock;
        }

        try
        {
            return await work.Result.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            Leave(name, work);
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The work disposes it when it ends."
    )]
    private static Work Start(string key, Func<CancellationToken, Task<T>> make)
    {
        var work = new Work(key);
        var stop = new CancellationTokenSource();
        work.Cancel = () =>
        {
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // it ended by itself in the same moment
            }
        };
        work.Result = Task.Run(
            async () =>
            {
                using (stop)
                {
                    return await make(stop.Token).ConfigureAwait(false);
                }
            },
            CancellationToken.None
        );
        return work;
    }

    private void Leave(string name, Work work)
    {
        bool abandoned;
        lock (_lock)
        {
            work.Waiting--;
            if (work.Result.IsCompletedSuccessfully)
            {
                work.Size = size(work.Result.Result);
                Trim(work);
                return;
            }

            abandoned = !work.Result.IsCompleted && work.Waiting is 0;
            if ((abandoned || work.Result.IsCompleted) && _works.GetValueOrDefault(name) == work)
            {
                _works.Remove(name);
            }
        }

        if (abandoned)
        {
            work.Cancel();
        }
    }

    /// <summary>Drops the least recently used results; one still being made has someone waiting for it.</summary>
    private void Trim(Work newest)
    {
        while (_works.Count > most || _works.Values.Sum(work => work.Size) > space)
        {
            var oldest = _works
                .Where(pair => pair.Value != newest && pair.Value.Result.IsCompleted)
                .OrderBy(pair => pair.Value.Used)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (oldest is null)
            {
                return;
            }

            _works.Remove(oldest);
        }
    }
}
