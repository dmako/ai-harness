using Harness.Core.Architecture;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.DeadCode;

/// <summary>
/// A project's unused C# symbols as last read, beside the exact complexity (metrics/&lt;project id&gt;/dead-code.json next
/// to the global config): machine-specific and read again after a change, so not in the project database (TASK-0322).
/// </summary>
public sealed class DeadCodeStore(string directory)
{
    private readonly MeasurementFile<DeadCodeMeasurement> _file = new(directory, "dead-code.json");

    public bool Exists => _file.Exists;

    public static DeadCodeStore For(string globalConfigurationPath, string projectId) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "metrics", projectId));

    public DeadCodeMeasurement? Load() => _file.Load();

    public void Save(DeadCodeMeasurement measurement) => _file.Save(measurement);
}
