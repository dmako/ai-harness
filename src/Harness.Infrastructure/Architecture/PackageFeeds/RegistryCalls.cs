using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Harness.Core.Telemetry;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// The requests one package lookup of harness's own makes to registries (TASK-0321), for the statistics of the built-in
/// package providers: collected in memory while the lookup runs and written once after it, so a lookup never waits for
/// the database. Only real requests come here: an answer from the cache makes none, and a request that concurrent
/// lookups share is its first asker's. A query is a package's or a source's name and an error the reason a
/// source's problem shows, which hold no URL with a credential.
/// </summary>
public sealed class RegistryCalls(TimeProvider? time = null)
{
    /// <summary>A source's NuGet V3 service index.</summary>
    internal const string Source = ProviderCallResults.Registry + "source";

    /// <summary>A package's versions, with what the registry says of them (deprecated, retracted).</summary>
    internal const string Versions = ProviderCallResults.Registry + "versions";

    /// <summary>Known vulnerabilities: a NuGet source's index, a pub package's advisories, npm's for many packages.</summary>
    internal const string Vulnerabilities = ProviderCallResults.Registry + "vulnerabilities";

    /// <summary>How long a write waits for a busy database before the calls are dropped.</summary>
    private static readonly TimeSpan Busy = TimeSpan.FromMilliseconds(500);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentQueue<ProviderObservation> _made = new();
    private readonly ConcurrentQueue<ProviderObservation> _cancelled = new();

    /// <summary>The requests that ended, oldest first.</summary>
    public IReadOnlyCollection<ProviderObservation> Made => _made;

    /// <summary>Asks a registry, counting the request when somebody wants to know.</summary>
    /// <param name="items">How much an answer holds; null when the registry does not have what was asked for.</param>
    internal static Task<T> AskAsync<T>(
        RegistryCalls? calls,
        string provider,
        string kind,
        string query,
        Func<Task<T>> request,
        Func<T, int?> items
    ) => calls is null ? request() : calls.CountAsync(provider, kind, query, request, items);

    private async Task<T> CountAsync<T>(
        string provider,
        string kind,
        string query,
        Func<Task<T>> request,
        Func<T, int?> items
    )
    {
        var at = _time.GetUtcNow();
        var started = _time.GetTimestamp();
        ProviderObservation Ended(int found, bool timeout = false, string error = "", bool missing = false) =>
            new(
                at,
                provider,
                kind,
                query,
                found,
                0,
                (long)_time.GetElapsedTime(started).TotalMilliseconds,
                timeout,
                error,
                Missing: missing
            );

        try
        {
            var answer = await request().ConfigureAwait(false);
            var found = items(answer);
            _made.Enqueue(Ended(found ?? 0, missing: found is null));
            return answer;
        }
        catch (PackageSourceException error)
        {
            _made.Enqueue(Ended(0, error.TimedOut, PackageSourceProblem.ReasonOf(error.Kind, error.Message)));
            throw;
        }
        catch (OperationCanceledException)
        {
            _cancelled.Enqueue(Ended(0, timeout: true, "no answer before harness stopped waiting"));
            throw;
        }
        catch (Exception error)
        {
            _made.Enqueue(Ended(0, error: error.GetType().Name));
            throw;
        }
    }

    /// <summary>
    /// Writes the calls to a project's database, once and best effort: a database that is missing, busy or of another
    /// schema loses them, and nothing is thrown. The requests cut off count as timeouts when harness gave up waiting
    /// (<paramref name="gaveUp"/>), and not at all when whoever asked went away.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Statistics must never fail the lookup they are about."
    )]
    public async Task SaveAsync(string databasePath, bool gaveUp)
    {
        ProviderObservation[] calls = [.. _made, .. gaveUp ? _cancelled : []];
        _made.Clear();
        _cancelled.Clear();
        if (calls.Length is 0 || !File.Exists(databasePath))
        {
            return;
        }

        try
        {
            await Task.Run(() =>
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var database = HarnessDatabase.OpenExisting(databasePath, new() { BusyTimeout = Busy });
                    new TelemetryStore(database).RecordProviders(calls, limit.Token);
                })
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // the lookup's answer matters, its statistics do not
        }
    }
}
