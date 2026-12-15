using System.Globalization;
using System.Security.Cryptography;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.Metrics;

/// <summary>What one sync did to the exact values: the measurement to use, and a line for the sync's output.</summary>
public sealed record ExactComplexityOutcome(ComplexityMeasurement? Measurement, string Summary);

/// <summary>
/// Exact C# complexity for a sync (TASK-0245): a file whose content is unchanged keeps the values stored for it; the
/// others are asked of the complexity provider (roslyn-backed-mcp) in batches, only while a running server holds its
/// workspace and within the sync's budget. Files left over are counted from source until a later sync measures them.
/// </summary>
public static class ExactComplexity
{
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
        var provider = providers
            ?.Providers()
            .OfType<IComplexityProvider>()
            .FirstOrDefault(candidate => candidate.ComplexitySource.Length > 0);
        var previous = store.Load();
        var source = provider?.ComplexitySource ?? previous?.Source ?? "";
        if (source.Length is 0 || files.Count is 0)
        {
            // No provider measures C# here, or there is no C#: nothing to say on every sync.
            return new(null, "");
        }

        var hashes = Hashes(root, files);
        Dictionary<string, MeasuredFile> measured = new(PathIdentity.Comparer);
        if (previous?.Source == source)
        {
            foreach (var (path, hash) in hashes)
            {
                if (previous.Files.TryGetValue(path, out var known) && known.Hash == hash)
                {
                    measured[path] = known;
                }
            }
        }

        var kept = measured.Count;
        var todo = hashes.Keys.Where(path => !measured.ContainsKey(path)).ToArray();
        var (waiting, failed) = todo.Length is 0
            ? (null, false)
            : await AskAsync(provider, todo, hashes, measured, budget, token).ConfigureAwait(false);
        var measurement = new ComplexityMeasurement
        {
            Source = source,
            Commit = commit,
            MeasuredAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Total = hashes.Count,
            Waiting = waiting,
            Failed = failed,
            Files = measured,
        };
        if (!Same(previous, measurement))
        {
            store.Save(measurement);
        }

        var asked = measured.Count - kept;
        var summary =
            $"exact for {measured.Count.ToString(CultureInfo.InvariantCulture)} of"
            + $" {hashes.Count.ToString(CultureInfo.InvariantCulture)} C# files"
            + $" (measured {asked.ToString(CultureInfo.InvariantCulture)},"
            + $" kept {kept.ToString(CultureInfo.InvariantCulture)})"
            + (waiting is null ? "" : "; the rest are counted from source: " + waiting);
        return new(measurement, summary);
    }

    /// <summary>
    /// Asks the provider for the files in batches until done, out of budget, or the provider has no workspace or
    /// fails; returns why files are left over (and whether that is a failure).
    /// </summary>
    private static async Task<(string? Waiting, bool Failed)> AskAsync(
        IComplexityProvider? provider,
        IReadOnlyList<string> todo,
        Dictionary<string, string> hashes,
        Dictionary<string, MeasuredFile> measured,
        TimeSpan budget,
        CancellationToken token
    )
    {
        if (provider is null)
        {
            return ("roslyn-backed-mcp is not enabled here", false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(budget);
        try
        {
            foreach (var batch in todo.Chunk(provider.ComplexityBatch))
            {
                var members = await provider.ComplexityAsync(batch, timeout.Token).ConfigureAwait(false);
                if (members is null)
                {
                    return ("no running roslyn-backed-mcp server holds the workspace", false);
                }

                var byFile = members.ToLookup(member => member.Path, PathIdentity.Comparer);
                foreach (var path in batch)
                {
                    measured[path] = new() { Hash = hashes[path], Members = byFile[path].ToArray() };
                }
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("the sync's time to measure ([architecture.complexity.metrics] timeout_ms) ran out", false);
        }
        catch (ProviderException error)
        {
            return (error.Message.Split('\n')[0], true);
        }
    }

    /// <summary>Each readable file's SHA-256, keyed by its repository-relative path.</summary>
    private static Dictionary<string, string> Hashes(string root, IReadOnlyList<string> files)
    {
        Dictionary<string, string> hashes = new(PathIdentity.Comparer);
        foreach (var file in files)
        {
            try
            {
                hashes[file] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file))));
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
