using System.Text.Json;
using Harness.Core.Serialization;

namespace Harness.Infrastructure.Storage;

/// <summary>One measurement of a project as a JSON file: unreadable counts as absent, and a write replaces it whole.</summary>
internal sealed class MeasurementFile<T>(string directory, string name)
    where T : class
{
    internal string FilePath => Path.Combine(directory, name);

    internal bool Exists => File.Exists(FilePath);

    internal T? Load()
    {
        try
        {
            return StorageFiles.ReadText(FilePath) is { } text ? HarnessJson.Deserialize<T>(text) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc cref="StorageFiles.Replace"/>
    internal void Save(T measurement, Action? wait = null)
    {
        StorageFiles.CreateDirectory(directory);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, HarnessJson.Serialize(measurement));
        StorageFiles.Replace(temporary, FilePath, wait);
        StorageFiles.OwnerOnly(FilePath);
    }
}
