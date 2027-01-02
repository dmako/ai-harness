using Harness.Core.Providers;
using Harness.Core.Telemetry;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Telemetry;
using Harness.Providers.Mcp;
using Harness.Providers.Packs;
using Harness.Providers.Registry;

namespace Harness.Cli;

/// <summary>
/// A project's providers for harness's own work, a sync or the background measuring: the calls it makes count in their
/// statistics as harness's own, apart from agents' questions (TASK-0265).
/// </summary>
internal sealed class SyncProviders : IMeasuringProviders
{
    private readonly TelemetryRecorder _calls;

    public SyncProviders(
        ProjectLifecycle lifecycle,
        ProjectLocation location,
        SharedServerUse use = SharedServerUse.OwnWork
    )
    {
        var configuration = location.Configuration.Value;
        _calls = new(location.DatabasePath, configuration.Storage.BusyTimeoutMs);
        Registry = ConfiguredProviders.Build(
            configuration.Providers,
            location.Root,
            new ProviderProcessFactory(SharedServers.Machine?.For(use)),
            // A provider that answered it does not know this repository is not started again for it (TASK-0103).
            notIndexed: new NotIndexedMemo(
                Path.Combine(
                    Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!,
                    "providers",
                    "not-indexed"
                )
            ),
            observations: new ProviderObservations(
                ProviderObservations.DirectoryFor(lifecycle.GlobalConfigurationPath)
            ),
            workspaces: new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath)),
            projectNames: new ProjectNameMemo(ProjectNameMemo.DirectoryFor(lifecycle.GlobalConfigurationPath))
        );
        Registry.SetObserver(
            (answer, request) =>
                _calls.Observe(
                    ProviderCallResults.IsInternal(answer.Capability)
                        ? answer
                        : answer with
                        {
                            Capability = ProviderCallResults.Internal + "sync." + answer.Capability,
                        },
                    request
                )
        );
    }

    public ProviderRegistry Registry { get; }

    IProviderRegistry IMeasuringProviders.Registry => Registry;

    public async ValueTask DisposeAsync()
    {
        // the providers first: their last calls are still counted
        await Registry.DisposeAsync();
        await _calls.DisposeAsync();
    }
}
