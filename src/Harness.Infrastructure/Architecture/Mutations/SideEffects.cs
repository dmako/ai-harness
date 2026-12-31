using System.Globalization;
using Harness.Core.Architecture;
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
        AnalysisRepository repository
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(repository);
        var provider = Provider(providers);
        if (SideEffectsPlan.Of(store, provider, root, commit, repository) is not { } plan)
        {
            return new(null, "");
        }

        // What waits is stored by now, with the last answers: findings and counts stay until the new ones are there.
        var waits = plan.Questions.Count > 0;
        var rest = provider is null ? "the rest wait: " + NoProvider : "the rest are asked in the background";
        return new(plan.Measurement, Summary(plan, waits ? rest : ""), Waits: provider is not null && waits);
    }

    /// <summary>What the background measurer has to ask; null when no provider answers or nothing waits.</summary>
    public static MeasurePart? Part(
        MutationStore store,
        IProviderRegistry providers,
        string root,
        string commit,
        AnalysisRepository repository
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(repository);
        if (
            Provider(providers) is not { } provider
            || SideEffectsPlan.Of(store, provider, root, commit, repository) is not { Questions.Count: > 0 } plan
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
                .. plan.Questions.Select(question =>
                    (Func<CancellationToken, Task<bool>>)(token => AskOneAsync(question, token))
                ),
            ],
            Save = (waiting, failed) => plan.Save(store, waiting, failed),
        };

        async Task<bool> AskOneAsync(MutationQuestion question, CancellationToken token)
        {
            if (await provider.MutationsAsync([question.Target], token).ConfigureAwait(false) is not { } answers)
            {
                return false;
            }

            plan.Answered([question], answers);
            return true;
        }
    }

    public static async Task<SideEffectsOutcome> MeasureAsync(
        MutationStore store,
        IProviderRegistry? providers,
        string root,
        string commit,
        AnalysisRepository repository,
        TimeSpan budget,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(repository);
        var provider = Provider(providers);
        if (SideEffectsPlan.Of(store, provider, root, commit, repository) is not { } plan)
        {
            // No provider answers here: nothing to say on every sync.
            return new(null, "");
        }

        var (waiting, failed) = plan.Questions.Count is 0
            ? (null, false)
            : await AskAsync(provider, plan, budget, token).ConfigureAwait(false);
        return new(
            plan.Save(store, waiting, failed),
            Summary(plan, waiting is null ? "" : "the rest wait: " + waiting)
        );
    }

    private const string NoProvider = "roslyn-backed-mcp is not enabled here";

    private static string Summary(SideEffectsPlan plan, string rest)
    {
        var kept = plan.Kept;
        var measured = plan.Measurement.Files.Count;
        var types = plan.Recounts is 1 ? "type" : "types";
        return $"asked for {measured.ToString(CultureInfo.InvariantCulture)} of"
            + $" {plan.Measurement.Total.ToString(CultureInfo.InvariantCulture)} C# files"
            + $" (asked {(measured - kept).ToString(CultureInfo.InvariantCulture)}, kept {kept.ToString(CultureInfo.InvariantCulture)})"
            + (
                plan.Recounts > 0
                    ? $"; the callers of {plan.Recounts.ToString(CultureInfo.InvariantCulture)} {types} are counted again"
                    : ""
            )
            + (rest.Length is 0 ? "" : "; " + rest);
    }

    /// <summary>
    /// Asks the provider about the files' types, a batch at once, until done, out of budget, or the provider has no
    /// workspace or fails; a file is stored once all its types are answered. Returns why files are left over.
    /// </summary>
    private static async Task<(string? Waiting, bool Failed)> AskAsync(
        IMutationProvider? provider,
        SideEffectsPlan plan,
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
            foreach (var batch in plan.Questions.Chunk(provider.MutationsBatch))
            {
                var answers = await provider
                    .MutationsAsync([.. batch.Select(question => question.Target)], timeout.Token)
                    .ConfigureAwait(false);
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
}
