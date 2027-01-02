using Harness.Cli.Memory;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;

namespace Harness.Cli;

internal sealed class MeasureSettings
{
    /// <summary>The name of this run, given by whoever starts it.</summary>
    public string Instance { get; init; } = "";
}

/// <summary>
/// The machine's background measurer (TASK-0301), started detached by a sync, harness ui or harness doctor
/// (<see cref="BackgroundMeasuring"/>): it measures the projects that wait, one after another, and ends.
/// </summary>
internal sealed class MeasureCommand(ProjectLifecycle lifecycle, BuildInformation information, CliErrorOutput error)
{
    public async Task<int> ExecuteAsync(MeasureSettings settings, CancellationToken cancellationToken)
    {
        var projects = new ProjectMeasurer(
            lifecycle,
            location => new SyncProviders(lifecycle, location, SharedServerUse.Measuring),
            SharedServerListing.Files(lifecycle.GlobalConfigurationPath),
            TimeProvider.System,
            error.Writer
        );
        await new BackgroundMeasurer(
            MeasureQueue.For(lifecycle.GlobalConfigurationPath),
            settings.Instance.Length > 0 ? settings.Instance : Guid.NewGuid().ToString("N"),
            information.Version,
            projects.MeasureAsync,
            error.Writer
        ).RunAsync(cancellationToken);
        return 0;
    }

    /// <summary>How this harness hands projects to the measurer.</summary>
    public static BackgroundMeasuring Background(string globalConfigurationPath, string version)
    {
        var self = SharedServers.Self();
        var queue = MeasureQueue.For(globalConfigurationPath);
        return new(
            queue,
            self with
            {
                Environment = new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    // the measurer runs in another folder: a relative configuration folder stays the same one
                    ["HARNESS_CONFIG_DIR"] = Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath)),
                },
            },
            version
        );
    }
}
