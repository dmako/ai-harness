using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>
/// A project's potential side effects, beside the exact complexity (metrics/&lt;project id&gt;/mutations.json next to the
/// global config): machine-specific and rebuilt by the next syncs, so not in the project database (TASK-0283).
/// </summary>
public sealed class MutationStore(string directory)
{
    /// <summary>What to run when answers wait for a server: it loads the workspace in one.</summary>
    public const string Fix = Metrics.ComplexityStore.Fix;

    private string FilePath => Path.Combine(directory, "mutations.json");

    public static MutationStore For(string globalConfigurationPath, string projectId) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "metrics", projectId));

    public MutationMeasurement? Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? HarnessJson.Deserialize<MutationMeasurement>(File.ReadAllText(FilePath))
                : null;
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    public void Save(MutationMeasurement measurement)
    {
        StorageFiles.CreateDirectory(directory);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, HarnessJson.Serialize(measurement));
        File.Move(temporary, FilePath, overwrite: true);
        StorageFiles.OwnerOnly(FilePath);
    }
}
