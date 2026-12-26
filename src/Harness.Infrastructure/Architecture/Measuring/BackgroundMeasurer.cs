using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Harness.Infrastructure.Processes;

namespace Harness.Infrastructure.Architecture.Measuring;

/// <summary>
/// The machine's background measurer (TASK-0301): one process at a time, known by its lock, measures the projects of
/// the queue one after another and ends when none waits. Asked to stop, or relieved by another version's, it leaves the
/// project it was at in the queue.
/// </summary>
/// <param name="queue">The projects waiting.</param>
/// <param name="instance">The name of this run.</param>
/// <param name="version">This harness's version.</param>
/// <param name="measure">Measures one project.</param>
/// <param name="log">What it did.</param>
public sealed class BackgroundMeasurer(
    MeasureQueue queue,
    string instance,
    string version,
    Func<MeasureRequest, CancellationToken, Task> measure,
    TextWriter log
)
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    /// <summary>The projects whose measuring failed in this run and waits for its second and last attempt.</summary>
    private readonly HashSet<string> _failed = new(StringComparer.Ordinal);

    /// <summary>How long to try for the lock: a harness that only looks whether it is held holds it for a moment.</summary>
    public TimeSpan LockLimit { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a measurer of another version may take to stop.</summary>
    public TimeSpan RelieveLimit { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Measures until no project waits; at once when another measurer does it.</summary>
    public async Task RunAsync(CancellationToken token)
    {
        // a project asked for just before the lock is released found a measurer running: looked for again after it
        do
        {
            using var run = await TakeOverAsync(token).ConfigureAwait(false);
            if (run is null || await MeasureAllAsync(run, token).ConfigureAwait(false))
            {
                return;
            }
        } while (queue.Any());
    }

    /// <summary>Measures every project that waits; true when it was asked to stop.</summary>
    private async Task<bool> MeasureAllAsync(BackgroundServerRun run, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        return await WatchedAsync(run.WatchStopAsync, stop, WorkAsync).ConfigureAwait(false);

        async Task WorkAsync()
        {
            queue.Recover();
            while (!stop.IsCancellationRequested && queue.Take() is { } request)
            {
                await OneAsync(request, stop.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Works while a watch may cancel <paramref name="stop"/>, and ends the watch; true when it was.</summary>
    private static async Task<bool> WatchedAsync(
        Func<CancellationTokenSource, Task> watch,
        CancellationTokenSource stop,
        Func<Task> work
    )
    {
        var watching = watch(stop);
        await work().ConfigureAwait(false);
        var stopped = stop.IsCancellationRequested;
        await stop.CancelAsync().ConfigureAwait(false);
        await watching.ConfigureAwait(false);
        return stopped;
    }

    private async Task OneAsync(MeasureRequest request, CancellationToken stop)
    {
        using var withdrawn = CancellationTokenSource.CreateLinkedTokenSource(stop);
        _ = await WatchedAsync(source => WatchAsync(request.ProjectId, source), withdrawn, WorkAsync)
            .ConfigureAwait(false);
        if (stop.IsCancellationRequested)
        {
            queue.Recover();
            return;
        }

        queue.Done(request.ProjectId);

        async Task WorkAsync()
        {
            try
            {
                await measure(request, withdrawn.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (withdrawn.IsCancellationRequested)
            {
                await LogAsync(request, "stopped").ConfigureAwait(false);
            }
            catch (Exception error)
            {
                // one project's trouble must not keep the others waiting. What passes (its database is locked) is over
                // at its second attempt, behind them; what stays (its folder is gone) waits for the next sync
                var again = !withdrawn.IsCancellationRequested && _failed.Add(request.ProjectId);
                await LogAsync(request, $"failed{(again ? ", tried once more" : "")}: {error.Message}")
                    .ConfigureAwait(false);
                if (again)
                {
                    queue.Add(request);
                }
            }
        }
    }

    /// <summary>Cancels the project's measuring once it is asked for no more.</summary>
    private async Task WatchAsync(string projectId, CancellationTokenSource withdrawn)
    {
        try
        {
            while (!queue.Withdrawn(projectId))
            {
                await Task.Delay(Pause, withdrawn.Token).ConfigureAwait(false);
            }

            await withdrawn.CancelAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // measured, or the measurer stops
        }
    }

    /// <summary>Takes the lock, from another version's measurer too; null when one of this version has it.</summary>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns the run it is given."
    )]
    private async Task<BackgroundServerRun?> TakeOverAsync(CancellationToken token)
    {
        var files = queue.Measurer;
        var since = Stopwatch.GetTimestamp();
        var relieving = false;
        while (true)
        {
            if (BackgroundServerRun.TryStart(files, instance, version) is { } run)
            {
                run.Listening();
                return run;
            }

            // one that stops removes its record before its lock: without a record it is still the one asked to stop
            if (files.Read() is { } record)
            {
                relieving = record.Version != version;
                if (relieving)
                {
                    files.RequestStop(record.Instance);
                }
            }

            if (Stopwatch.GetElapsedTime(since) >= (relieving ? RelieveLimit : LockLimit))
            {
                return null;
            }

            await Task.Delay(Pause, token).ConfigureAwait(false);
        }
    }

    private Task LogAsync(MeasureRequest request, string text) =>
        log.WriteLineAsync($"{DateTimeOffset.UtcNow:O} {request.Root}: {text}".AsMemory(), CancellationToken.None);
}
