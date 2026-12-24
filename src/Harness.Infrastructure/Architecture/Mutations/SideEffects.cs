using System.Globalization;
using System.Security.Cryptography;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Measuring;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>What one sync did to the side effects: the measurement to use, and a line for the sync's output.</summary>
/// <param name="Measurement">The answers to use; null when nothing was ever asked.</param>
/// <param name="Summary">The line for the sync's output.</param>
/// <param name="Waits">Whether files wait for the background measurer.</param>
public sealed record SideEffectsOutcome(MutationMeasurement? Measurement, string Summary, bool Waits = false);

/// <summary>
/// Potential side effects for a sync (TASK-0283): a C# file whose content is unchanged keeps the mutating members
/// stored for it; the types of the others are asked of the mutation provider (roslyn-backed-mcp's
/// find_type_mutations). A sync leaves that to the background measurer (<see cref="Stored"/>, <see cref="Part"/>:
/// TASK-0301); a program that cannot start one asks during the sync (<see cref="MeasureAsync"/>), a batch at once, only
/// while a running server holds the workspace and within the sync's budget.
/// </summary>
public static class SideEffects
{
    /// <summary>The provider that answers here, if any.</summary>
    public static IMutationProvider? Provider(IProviderRegistry? providers) =>
        providers
            ?.Providers()
            .OfType<IMutationProvider>()
            .FirstOrDefault(candidate => candidate.MutationsSource.Length > 0);

    /// <summary>What is stored, for a sync that leaves the rest to the background measurer; it asks nothing.</summary>
    public static SideEffectsOutcome Stored(
        MutationStore store,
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

        // A changed file's last answer stands until it is asked again, so its findings do not come and go.
        var kept = plan.Measurement(null, false);
        var shown = new Dictionary<string, MutationFile>(plan.Measured, PathIdentity.Comparer);
        foreach (var path in plan.Todo)
        {
            if (plan.Previous?.Source == plan.Source && plan.Previous.Files.TryGetValue(path, out var last))
            {
                shown[path] = last;
            }
        }

        return new(
            kept with
            {
                Files = shown,
            },
            Summary(plan, provider is null ? "the rest wait: " + NoProvider : "the rest are asked in the background"),
            Waits: provider is not null
        );
    }

    /// <summary>What the background measurer has to ask; null when no provider answers or nothing waits.</summary>
    public static MeasurePart? Part(
        MutationStore store,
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
            What = "side effects",
            Provider = provider,
            Width = provider.MutationsBatch,
            Questions =
            [
                .. plan
                    .Todo.SelectMany(path => plan.Targets[path])
                    .Select(target => (Func<CancellationToken, Task<bool>>)(token => AskOneAsync(target, token))),
            ],
            Save = (waiting, failed) => plan.Save(store, waiting, failed),
        };

        async Task<bool> AskOneAsync(MutationTarget target, CancellationToken token)
        {
            if (await provider.MutationsAsync([target], token).ConfigureAwait(false) is not { } answers)
            {
                return false;
            }

            plan.Answered([target], answers);
            return true;
        }
    }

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
        var provider = Provider(providers);
        if (Plan.Of(store, provider, root, commit, files) is not { } plan)
        {
            // No provider answers here: nothing to say on every sync.
            return new(null, "");
        }

        var (waiting, failed) = plan.Todo.Length is 0
            ? (null, false)
            : await AskAsync(provider, plan, budget, token).ConfigureAwait(false);
        return new(
            plan.Save(store, waiting, failed),
            Summary(plan, waiting is null ? "" : "the rest wait: " + waiting)
        );
    }

    private const string NoProvider = "roslyn-backed-mcp is not enabled here";

    private static string Summary(Plan plan, string rest)
    {
        var kept = plan.Kept;
        var measured = plan.Measured.Count;
        return $"asked for {measured.ToString(CultureInfo.InvariantCulture)} of"
            + $" {plan.Hashes.Count.ToString(CultureInfo.InvariantCulture)} C# files"
            + $" (asked {(measured - kept).ToString(CultureInfo.InvariantCulture)}, kept {kept.ToString(CultureInfo.InvariantCulture)})"
            + (rest.Length is 0 ? "" : "; " + rest);
    }

    /// <summary>
    /// Asks the provider about the files' types, a batch at once, until done, out of budget, or the provider has no
    /// workspace or fails; a file is stored once all its types are answered. Returns why files are left over.
    /// </summary>
    private static async Task<(string? Waiting, bool Failed)> AskAsync(
        IMutationProvider? provider,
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
            // The types of every file in order, a batch at a time across files; a file is done with its last type.
            foreach (var batch in plan.Todo.SelectMany(path => plan.Targets[path]).Chunk(provider.MutationsBatch))
            {
                var answers = await provider.MutationsAsync(batch, timeout.Token).ConfigureAwait(false);
                if (answers is null)
                {
                    return ("no running roslyn-backed-mcp server holds the workspace", false);
                }

                plan.Answered(batch, answers);
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("the sync's time to ask ([architecture.mutations] timeout_ms) ran out", false);
        }
        catch (ProviderException error)
        {
            return (error.Message.Split('\n')[0], !error.RateLimited);
        }
    }

    /// <summary>The files to answer for: their hashes and types, the answers kept and those still to ask.</summary>
    private sealed class Plan
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, List<TypeMutations>> _answers = new(PathIdentity.Comparer);
        private readonly Dictionary<string, int> _left;
        private readonly string _commit;

        private Plan(
            string source,
            string commit,
            MutationMeasurement? previous,
            Dictionary<string, string> hashes,
            Dictionary<string, IReadOnlyList<MutationTarget>> targets
        )
        {
            (Source, _commit, Previous, Hashes, Targets) = (source, commit, previous, hashes, targets);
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
            _left = Todo.ToDictionary(path => path, path => targets[path].Count, PathIdentity.Comparer);
        }

        public string Source { get; }
        public MutationMeasurement? Previous { get; }
        public Dictionary<string, string> Hashes { get; }
        public Dictionary<string, IReadOnlyList<MutationTarget>> Targets { get; }
        public Dictionary<string, MutationFile> Measured { get; } = new(PathIdentity.Comparer);
        public int Kept { get; }
        public string[] Todo { get; }

        /// <summary>Null when no provider answers here and none ever did.</summary>
        public static Plan? Of(
            MutationStore store,
            IMutationProvider? provider,
            string root,
            string commit,
            IReadOnlyList<string> files
        )
        {
            var previous = store.Load();
            var source = provider?.MutationsSource ?? previous?.Source ?? "";
            if (source.Length is 0)
            {
                return null;
            }

            var (hashes, targets) = ReadFiles(root, files);
            return new(source, commit, previous, hashes, targets);
        }

        /// <summary>Takes the answers about some types; a file is measured once all its types are answered.</summary>
        public void Answered(IReadOnlyList<MutationTarget> asked, IReadOnlyList<TypeMutations> answers)
        {
            lock (_gate)
            {
                foreach (var answer in answers)
                {
                    if (!_answers.TryGetValue(answer.Path, out var list))
                    {
                        list = [];
                        _answers[answer.Path] = list;
                    }

                    list.Add(answer);
                }

                foreach (var path in asked.Select(type => type.Path).Where(path => --_left[path] is 0))
                {
                    var own = _answers.GetValueOrDefault(path) ?? [];
                    Measured[path] = new()
                    {
                        Hash = Hashes[path],
                        Types = Targets[path].Count,
                        Cut = own.Count(answer => answer.Cut),
                        Members = own.SelectMany(answer => answer.Members)
                            .DistinctBy(member => (member.Path, member.Line, member.Type, member.Name))
                            .ToArray(),
                    };
                }
            }
        }

        public MutationMeasurement Measurement(string? waiting, bool failed)
        {
            lock (_gate)
            {
                return new()
                {
                    Source = Source,
                    Commit = _commit,
                    MeasuredAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    Total = Hashes.Count,
                    Waiting = waiting,
                    Failed = failed,
                    Files = new Dictionary<string, MutationFile>(Measured, PathIdentity.Comparer),
                };
            }
        }

        /// <summary>Stores the answers so far, unless nothing but their time and commit would change.</summary>
        public MutationMeasurement Save(MutationStore store, string? waiting, bool failed)
        {
            var measurement = Measurement(waiting, failed);
            if (!Same(store.Load(), measurement))
            {
                store.Save(measurement);
            }

            return measurement;
        }

        /// <summary>
        /// Each readable file's SHA-256 and the types it declares, keyed by its repository-relative path; a file
        /// declaring no type to ask about is left out.
        /// </summary>
        private static (
            Dictionary<string, string> Hashes,
            Dictionary<string, IReadOnlyList<MutationTarget>> Targets
        ) ReadFiles(string root, IReadOnlyList<string> files)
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
}
