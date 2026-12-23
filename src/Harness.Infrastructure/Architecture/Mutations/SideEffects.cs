using System.Globalization;
using System.Security.Cryptography;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>What one sync did to the side effects: the measurement to use, and a line for the sync's output.</summary>
public sealed record SideEffectsOutcome(MutationMeasurement? Measurement, string Summary);

/// <summary>
/// Potential side effects for a sync (TASK-0283): a C# file whose content is unchanged keeps the mutating members
/// stored for it; the types of the others are asked of the mutation provider (roslyn-backed-mcp's
/// find_type_mutations), a batch at once, only while a running server holds its workspace and within the sync's
/// budget. Files left over wait for a later sync.
/// </summary>
public static class SideEffects
{
    public static async Task<SideEffectsOutcome> MeasureAsync(
        MutationStore store,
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
            .OfType<IMutationProvider>()
            .FirstOrDefault(candidate => candidate.MutationsSource.Length > 0);
        var previous = store.Load();
        var source = provider?.MutationsSource ?? previous?.Source ?? "";
        if (source.Length is 0)
        {
            // No provider answers here: nothing to say on every sync.
            return new(null, "");
        }

        var (hashes, targets) = Read(root, files);
        Dictionary<string, MutationFile> measured = new(PathIdentity.Comparer);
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
            : await AskAsync(provider, todo, hashes, targets, measured, budget, token).ConfigureAwait(false);
        var measurement = new MutationMeasurement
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
            $"asked for {measured.Count.ToString(CultureInfo.InvariantCulture)} of"
            + $" {hashes.Count.ToString(CultureInfo.InvariantCulture)} C# files"
            + $" (asked {asked.ToString(CultureInfo.InvariantCulture)}, kept {kept.ToString(CultureInfo.InvariantCulture)})"
            + (waiting is null ? "" : "; the rest wait: " + waiting);
        return new(measurement, summary);
    }

    /// <summary>
    /// Asks the provider about the files' types, a batch at once, until done, out of budget, or the provider has no
    /// workspace or fails; a file is stored once all its types are answered. Returns why files are left over.
    /// </summary>
    private static async Task<(string? Waiting, bool Failed)> AskAsync(
        IMutationProvider? provider,
        IReadOnlyList<string> todo,
        Dictionary<string, string> hashes,
        Dictionary<string, IReadOnlyList<MutationTarget>> targets,
        Dictionary<string, MutationFile> measured,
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
            // The types of every file in order, a batch at a time across files; a file is done with its last type.
            var left = todo.ToDictionary(path => path, path => targets[path].Count, PathIdentity.Comparer);
            Dictionary<string, List<TypeMutations>> answered = new(PathIdentity.Comparer);
            foreach (var batch in todo.SelectMany(path => targets[path]).Chunk(provider.MutationsBatch))
            {
                var answers = await provider.MutationsAsync(batch, timeout.Token).ConfigureAwait(false);
                if (answers is null)
                {
                    return ("no running roslyn-backed-mcp server holds the workspace", false);
                }

                foreach (var answer in answers)
                {
                    if (!answered.TryGetValue(answer.Path, out var list))
                    {
                        list = [];
                        answered[answer.Path] = list;
                    }

                    list.Add(answer);
                }

                foreach (var path in batch.Select(type => type.Path).Where(path => --left[path] is 0))
                {
                    var own = answered.GetValueOrDefault(path) ?? [];
                    measured[path] = new()
                    {
                        Hash = hashes[path],
                        Types = targets[path].Count,
                        Cut = own.Count(answer => answer.Cut),
                        Members = own.SelectMany(answer => answer.Members)
                            .DistinctBy(member => (member.Path, member.Line, member.Type, member.Name))
                            .ToArray(),
                    };
                }
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("the sync's time to ask ([architecture.mutations] timeout_ms) ran out", false);
        }
        catch (ProviderException error)
        {
            return (error.Message.Split('\n')[0], true);
        }
    }

    /// <summary>
    /// Each readable file's SHA-256 and the types it declares, keyed by its repository-relative path; a file
    /// declaring no type to ask about is left out.
    /// </summary>
    private static (Dictionary<string, string> Hashes, Dictionary<string, IReadOnlyList<MutationTarget>> Targets) Read(
        string root,
        IReadOnlyList<string> files
    )
    {
        Dictionary<string, string> hashes = new(PathIdentity.Comparer);
        Dictionary<string, IReadOnlyList<MutationTarget>> targets = new(PathIdentity.Comparer);
        foreach (var file in files)
        {
            try
            {
                var bytes = File.ReadAllBytes(Path.Combine(root, file));
                var types = MutationTargets.Read(file, System.Text.Encoding.UTF8.GetString(bytes));
                if (types.Count is 0)
                {
                    continue;
                }

                hashes[file] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                targets[file] = types;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A file that cannot be read now is neither asked nor counted.
            }
        }

        return (hashes, targets);
    }

    /// <summary>Whether nothing but the time and commit would change: the store is not rewritten then.</summary>
    private static bool Same(MutationMeasurement? previous, MutationMeasurement current) =>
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
