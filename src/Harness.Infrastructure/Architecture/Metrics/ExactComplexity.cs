using System.Globalization;
using System.Security.Cryptography;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Measuring;

namespace Harness.Infrastructure.Architecture.Metrics;

/// <summary>What one sync did to the exact values: the measurement to use, and a line for the sync's output.</summary>
/// <param name="Measurement">The values to use; null when nothing was ever measured.</param>
/// <param name="Summary">The line for the sync's output.</param>
/// <param name="Waits">Whether files wait for the background measurer.</param>
public sealed record ExactComplexityOutcome(ComplexityMeasurement? Measurement, string Summary, bool Waits = false);

/// <summary>
/// Exact C# complexity for a sync (TASK-0245): a file whose content is unchanged keeps the values stored for it; the
/// others are asked of the complexity provider (roslyn-backed-mcp) in batches, and counted from source until then. A
/// sync leaves the asking to the background measurer (<see cref="Stored"/>, <see cref="Part"/>: TASK-0301); a program
/// that cannot start one asks during the sync (<see cref="MeasureAsync"/>), only while a running server holds the
/// workspace and within the sync's budget.
/// </summary>
public static class ExactComplexity
{
    private const string NoProvider = "roslyn-backed-mcp is not enabled here";

    /// <summary>The provider that measures here, if any.</summary>
    public static IComplexityProvider? Provider(IProviderRegistry? providers) =>
        providers
            ?.Providers()
            .OfType<IComplexityProvider>()
            .FirstOrDefault(candidate => candidate.ComplexitySource.Length > 0);

    /// <summary>What is stored, for a sync that leaves the rest to the background measurer; it asks nothing.</summary>
    public static ExactComplexityOutcome Stored(
        ComplexityStore store,
        IProviderRegistry? providers,
        string root,
        string commit,
        IReadOnlyList<string> files
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(files);
        var provider = Provider(providers);
        if (Plan.Of(store, provider, root, commit, files) is not { } plan)
        {
            return new(null, "");
        }

        if (plan.Todo.Length is 0)
        {
            return new(plan.Save(store, null, false), Summary(plan, ""));
        }

        var rest = provider is null ? NoProvider : "they are measured in the background";
        return new(
            plan.Measurement(null, false),
            Summary(plan, "the rest are counted from source: " + rest),
            Waits: provider is not null
        );
    }

    /// <summary>What the background measurer has to ask; null when no provider measures or nothing waits.</summary>
    public static MeasurePart? Part(
        ComplexityStore store,
        IProviderRegistry providers,
        string root,
        string commit,
        IReadOnlyList<string> files
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(files);
        if (
            Provider(providers) is not { } provider
            || Plan.Of(store, provider, root, commit, files) is not { Todo.Length: > 0 } plan
        )
        {
            return null;
        }

        return new()
        {
            What = "complexity",
            Provider = provider,
            Width = 1,
            Questions =
            [
                .. plan
                    .Todo.Chunk(provider.ComplexityBatch)
                    .Select(batch => (Func<CancellationToken, Task<bool>>)(token => AskOneAsync(batch, token))),
            ],
            Save = (waiting, failed) => plan.Save(store, waiting, failed),
        };

        async Task<bool> AskOneAsync(IReadOnlyList<string> batch, CancellationToken token)
        {
            if (await provider.ComplexityAsync(batch, token).ConfigureAwait(false) is not { } members)
            {
                return false;
            }

            plan.Answered(batch, members);
            return true;
        }
    }

    public static async Task<ExactComplexityOutcome> MeasureAsync(
        ComplexityStore store,
        IProviderRegistry? providers,
        string root,
        string commit,
        IReadOnlyList<string> files,
        TimeSpan budget,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(files);
        var provider = Provider(providers);
        if (Plan.Of(store, provider, root, commit, files) is not { } plan)
        {
            // No provider measures C# here, or there is no C#: nothing to say on every sync.
            return new(null, "");
        }

        var (waiting, failed) = plan.Todo.Length is 0
            ? (null, false)
            : await AskAsync(provider, plan, budget, token).ConfigureAwait(false);
        return new(
            plan.Save(store, waiting, failed),
            Summary(plan, waiting is null ? "" : "the rest are counted from source: " + waiting)
        );
    }

    private static string Summary(Plan plan, string rest)
    {
        var kept = plan.Kept;
        var measured = plan.Measured.Count;
        return $"exact for {measured.ToString(CultureInfo.InvariantCulture)} of"
            + $" {plan.Hashes.Count.ToString(CultureInfo.InvariantCulture)} C# files"
            + $" (measured {(measured - kept).ToString(CultureInfo.InvariantCulture)},"
            + $" kept {kept.ToString(CultureInfo.InvariantCulture)})"
            + (rest.Length is 0 ? "" : "; " + rest);
    }

    /// <summary>
    /// Asks the provider for the files in batches until done, out of budget, or the provider has no workspace or
    /// fails; returns why files are left over (and whether that is a failure).
    /// </summary>
    private static async Task<(string? Waiting, bool Failed)> AskAsync(
        IComplexityProvider? provider,
        Plan plan,
        TimeSpan budget,
        CancellationToken token
    )
    {
        if (provider is null)
        {
            return (NoProvider, false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(budget);
        try
        {
            foreach (var batch in plan.Todo.Chunk(provider.ComplexityBatch))
            {
                var members = await provider.ComplexityAsync(batch, timeout.Token).ConfigureAwait(false);
                if (members is null)
                {
                    return ("no running roslyn-backed-mcp server holds the workspace", false);
                }

                plan.Answered(batch, members);
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("the sync's time to measure ([architecture.complexity.metrics] timeout_ms) ran out", false);
        }
        catch (ProviderException error)
        {
            return (error.Message.Split('\n')[0], !error.RateLimited);
        }
    }

    /// <summary>The files to measure: their hashes, the values kept and those still to ask.</summary>
    private sealed class Plan
    {
        private readonly Lock _gate = new();
        private readonly string _source;
        private readonly string _commit;

        private Plan(string source, string commit, ComplexityMeasurement? previous, Dictionary<string, string> hashes)
        {
            (_source, _commit, Hashes) = (source, commit, hashes);
            if (previous?.Source == source)
            {
                foreach (var (path, hash) in hashes)
                {
                    if (previous.Files.TryGetValue(path, out var known) && known.Hash == hash)
                    {
                        Measured[path] = known;
                    }
                }
            }

            Kept = Measured.Count;
            Todo = hashes.Keys.Where(path => !Measured.ContainsKey(path)).ToArray();
        }

        public Dictionary<string, string> Hashes { get; }
        public Dictionary<string, MeasuredFile> Measured { get; } = new(PathIdentity.Comparer);
        public int Kept { get; }
        public string[] Todo { get; }

        /// <summary>Null when no provider measures here and none ever did, or there is no C#.</summary>
        public static Plan? Of(
            ComplexityStore store,
            IComplexityProvider? provider,
            string root,
            string commit,
            IReadOnlyList<string> files
        )
        {
            var previous = store.Load();
            var source = provider?.ComplexitySource ?? previous?.Source ?? "";
            return source.Length is 0 || files.Count is 0 ? null : new(source, commit, previous, Hash(root, files));
        }

        public void Answered(IReadOnlyList<string> asked, IReadOnlyList<MeasuredMember> members)
        {
            var byFile = members.ToLookup(member => member.Path, PathIdentity.Comparer);
            lock (_gate)
            {
                foreach (var path in asked)
                {
                    Measured[path] = new() { Hash = Hashes[path], Members = byFile[path].ToArray() };
                }
            }
        }

        public ComplexityMeasurement Measurement(string? waiting, bool failed)
        {
            lock (_gate)
            {
                return new()
                {
                    Source = _source,
                    Commit = _commit,
                    MeasuredAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Total = Hashes.Count,
                    Waiting = waiting,
                    Failed = failed,
                    Files = new Dictionary<string, MeasuredFile>(Measured, PathIdentity.Comparer),
                };
            }
        }

        /// <summary>Stores the values so far, unless nothing but their time and commit would change.</summary>
        public ComplexityMeasurement Save(ComplexityStore store, string? waiting, bool failed)
        {
            var measurement = Measurement(waiting, failed);
            if (!Same(store.Load(), measurement))
            {
                store.Save(measurement);
            }

            return measurement;
        }

        /// <summary>Each readable file's SHA-256, keyed by its repository-relative path.</summary>
        private static Dictionary<string, string> Hash(string root, IReadOnlyList<string> files)
        {
            Dictionary<string, string> hashes = new(PathIdentity.Comparer);
            foreach (var file in files)
            {
                try
                {
                    hashes[file] = Convert.ToHexStringLower(
                        SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file)))
                    );
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A file that cannot be read now is neither measured nor counted.
                }
            }
            return hashes;
        }

        /// <summary>Whether nothing but the time and commit would change: the store is not rewritten then.</summary>
        private static bool Same(ComplexityMeasurement? previous, ComplexityMeasurement current) =>
            previous is not null
            && previous.Source == current.Source
            && previous.Total == current.Total
            && previous.Waiting == current.Waiting
            && previous.Failed == current.Failed
            && previous.Files.Count == current.Files.Count
            && current.Files.All(pair =>
                previous.Files.TryGetValue(pair.Key, out var file) && file.Hash == pair.Value.Hash
            );
    }
}
