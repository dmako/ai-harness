using Harness.Core.Findings;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Architecture.DeadCode;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Architecture.Metrics;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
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
    public bool Waits
    {
        get => field || _deadCodeWaits;
        private set;
    }

    /// <summary>Set beside the reads that set <see cref="Waits"/>, on a thread of its own.</summary>
    private volatile bool _deadCodeWaits;

    /// <summary>What the background measurer has to ask the providers for this project; empty when nothing waits.</summary>
    public async Task<IReadOnlyList<MeasurePart>> PartsAsync(IProviderRegistry providers, CancellationToken token)
    {
        await providers.DiscoverAsync(token).ConfigureAwait(false);
        var settings = ArchitectureSettings();
        var dead = DeadCodeReadings.Providers(providers).Length > 0;
        var complexity = settings.Complexity.Metrics.Enabled && ExactComplexity.Provider(providers) is not null;
        var mutations = settings.Mutations.Enabled && SideEffects.Provider(providers) is not null;
        if (!complexity && !mutations && !dead)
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
        // the unused symbols first: one question, where the others may be minutes of them
        return
        [
            .. DeadCodeReadings.Parts(
                DeadCodeStore.For(globalConfigurationPath, projectId),
                providers,
                commit,
                DeadCodeInputs(repository)
            ),
            .. parts.OfType<MeasurePart>(),
        ];
    }

    /// <summary>
    /// Unused C# symbols: as last read in the background, else asked now by a sync that measures itself.
    /// </summary>
    private async Task<ProviderArchitectureRead> DeadCodeAsync(
        ArchitectureReader reader,
        IReadOnlyList<Finding> stored,
        IProviderRegistry? providers,
        CancellationToken token
    )
    {
        if (!InBackground || projectId.Length is 0 || root.Length is 0)
        {
            return await DeadCodeReader.ProviderDeadCodeAsync(providers, root, stored, token).ConfigureAwait(false);
        }

        try
        {
            var repository = await reader.RepositoryAsync(Current, token).ConfigureAwait(false);
            var store = DeadCodeStore.For(globalConfigurationPath, projectId);
            var (read, waits) = DeadCodeReadings.Stored(store, providers, root, stored, DeadCodeInputs(repository));
            _deadCodeWaits = waits;
            return read;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Without the store the findings taken before stay.
            return new([], false, [error.Message.Split('\n')[0]]);
        }
    }

    /// <summary>The state of the files a provider's reading is made of, computed once per provider and only if needed.</summary>
    private Func<string, string> DeadCodeInputs(AnalysisRepository repository)
    {
        Dictionary<string, string> hashes = new(StringComparer.Ordinal);
        return provider =>
        {
            if (!hashes.TryGetValue(provider, out var hash))
            {
                hash = DeadCodeReadings.Hash(root, repository.Files, provider + " " + Started(provider));
                hashes[provider] = hash;
            }

            return hash;
        };
    }

    /// <summary>How a provider is started (another version or server may answer otherwise); empty when unknown.</summary>
    private string Started(string provider)
    {
        try
        {
            var providers = ConfigurationLoader
                .LoadFiles(globalConfigurationPath, ConfigurationPaths.ProjectPath(root))
                .Value.Providers;
            return providers.TryGetValue(provider, out var configured)
                ? string.Join(' ', configured.Args.Prepend(configured.Command))
                : "";
        }
        catch (InvalidDataException)
        {
            // The commands that load configuration report its errors.
            return "";
        }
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
                && !MutationStore.For(globalConfigurationPath, projectId).Exists
            || DeadCodeReadings.Providers(providers).Length > 0
                && !DeadCodeStore.For(globalConfigurationPath, projectId).Exists;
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
