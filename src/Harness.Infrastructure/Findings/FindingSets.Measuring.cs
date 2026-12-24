using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Architecture.Metrics;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Git;

namespace Harness.Infrastructure.Findings;

public sealed partial class FindingSets
{
    /// <summary>
    /// Whether what the C# server measures is left to the background measurer (TASK-0301): the findings then come from
    /// what is stored, and <see cref="Waits"/> says whether there is something to measure.
    /// </summary>
    public bool InBackground { get; init; }

    /// <summary>Whether files wait for the background measurer, once the findings are taken.</summary>
    public bool Waits { get; private set; }

    /// <summary>What the background measurer has to ask the providers for this project; empty when nothing waits.</summary>
    public async Task<IReadOnlyList<MeasurePart>> PartsAsync(IProviderRegistry providers, CancellationToken token)
    {
        var settings = ArchitectureSettings();
        var complexity = settings.Complexity.Metrics.Enabled && ExactComplexity.Provider(providers) is not null;
        var mutations = settings.Mutations.Enabled && SideEffects.Provider(providers) is not null;
        if (!complexity && !mutations)
        {
            return [];
        }

        var repository = await new ArchitectureReader([Current]).RepositoryAsync(Current, token).ConfigureAwait(false);
        var commit = await CommitAsync(token).ConfigureAwait(false);
        MeasurePart?[] parts =
        [
            complexity
                ? ExactComplexity.Part(
                    ComplexityStore.For(globalConfigurationPath, projectId),
                    providers,
                    root,
                    commit,
                    Measured(repository)
                )
                : null,
            mutations
                ? SideEffects.Part(
                    MutationStore.For(globalConfigurationPath, projectId),
                    providers,
                    root,
                    commit,
                    Asked(repository)
                )
                : null,
        ];
        return [.. parts.OfType<MeasurePart>()];
    }

    /// <summary>
    /// Whether a provider could measure here and never did (it was enabled since the findings were taken): they are then
    /// computed again, which asks for it.
    /// </summary>
    private bool NeverMeasured(IProviderRegistry? providers)
    {
        if (!InBackground || projectId.Length is 0)
        {
            return false;
        }

        var settings = ArchitectureSettings();
        return settings.Complexity.Metrics.Enabled
                && ExactComplexity.Provider(providers) is not null
                && !ComplexityStore.For(globalConfigurationPath, projectId).Exists
            || settings.Mutations.Enabled
                && SideEffects.Provider(providers) is not null
                && !MutationStore.For(globalConfigurationPath, projectId).Exists;
    }

    private async Task<string> CommitAsync(CancellationToken token) =>
        (
            await (await GitRepository.DiscoverAsync(root, token).ConfigureAwait(false))
                .ReadHeadAsync(token)
                .ConfigureAwait(false)
        ).Commit;

    /// <summary>The C# files whose complexity is measured.</summary>
    private static string[] Measured(AnalysisRepository repository) =>
        repository
            .Files.Where(file => file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && CloneExtractor.Reads(file))
            .ToArray();

    /// <summary>The C# files whose types are asked about.</summary>
    private static string[] Asked(AnalysisRepository repository) =>
        repository.Files.Where(MutationTargets.Reads).ToArray();
}
