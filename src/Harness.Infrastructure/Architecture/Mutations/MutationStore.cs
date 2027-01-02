using Harness.Core.Architecture;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>
/// A project's potential side effects, beside the exact complexity (metrics/&lt;project id&gt;/mutations.json next to the
/// global config): machine-specific and rebuilt by the next syncs, so not in the project database (TASK-0283).
/// </summary>
public sealed class MutationStore(string directory)
{
    private readonly MeasurementFile<MutationMeasurement> _file = new(directory, "mutations.json");

    /// <summary>Whether a sync has stored a measurement (a provider answered, or waits to, here).</summary>
    public bool Exists => _file.Exists;

    /// <summary>The file that changes with every answer stored.</summary>
    public string Watched => _file.FilePath;

    public static MutationStore For(string globalConfigurationPath, string projectId) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "metrics", projectId));

    public MutationMeasurement? Load() => _file.Load();

    public void Save(MutationMeasurement measurement) => _file.Save(measurement);

    /// <summary>
    /// Changes what is stored, one process at a time: a sync notes what waits while the background measurer adds its
    /// answers. The same measurement returned is not written again.
    /// </summary>
    public MutationMeasurement Update(Func<MutationMeasurement?, MutationMeasurement> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        using var held = StorageFiles.Hold(_file.FilePath + ".lock");
        var stored = _file.Load();
        var changed = change(stored);
        if (!ReferenceEquals(changed, stored))
        {
            _file.Save(changed);
        }

        return changed;
    }
}
