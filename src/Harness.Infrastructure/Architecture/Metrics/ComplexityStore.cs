using System.Globalization;
using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Metrics;

/// <summary>
/// A project's exact C# complexity, beside the global config (metrics/&lt;project id&gt;/complexity.json): machine-specific
/// and rebuilt by the next syncs, so not in the project database (TASK-0245).
/// </summary>
public sealed class ComplexityStore(string directory)
{
    /// <summary>What to run when exact values wait for a server: it loads the workspace in one.</summary>
    public const string Fix = "harness doctor --fix workspace";

    public string Directory => directory;

    private string FilePath => Path.Combine(directory, "complexity.json");

    /// <summary>Whether a sync has stored a measurement (a provider measured, or waits to measure, C# here).</summary>
    public bool Exists => File.Exists(FilePath);

    /// <summary>The file that changes with every value stored.</summary>
    public string Watched => FilePath;

    public static ComplexityStore For(string globalConfigurationPath, string projectId) =>
        new(Path.Combine(MachineDirectory(globalConfigurationPath), "metrics", projectId));

    public ComplexityMeasurement? Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? HarnessJson.Deserialize<ComplexityMeasurement>(File.ReadAllText(FilePath))
                : null;
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the measurement and removes what the former Metrics.exe worker left behind.</summary>
    public void Save(ComplexityMeasurement measurement)
    {
        StorageFiles.CreateDirectory(directory);
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, HarnessJson.Serialize(measurement));
        File.Move(temporary, FilePath, overwrite: true);
        StorageFiles.OwnerOnly(FilePath);
        RemoveLeftovers();
    }

    /// <summary>The exact values as doctor and provider_status show them.</summary>
    /// <param name="state">What the background measurer does about the project now.</param>
    public ComplexityMetricsStatus Status(MeasureState state = MeasureState.None)
    {
        if (Load() is not { } measurement)
        {
            return state is MeasureState.None
                ? new("waiting", "C# complexity was not measured yet; the next sync has it measured", Fix)
                : new("waiting", "C# complexity is about to be measured in the background", null);
        }

        var measured = measurement.Files.Count.ToString(CultureInfo.InvariantCulture);
        var total = measurement.Total.ToString(CultureInfo.InvariantCulture);
        if (state is not MeasureState.None && measurement.Files.Count < measurement.Total)
        {
            return new(
                "partial",
                $"exact for {measured} of {total} C# files; the rest are counted from source while they are measured in"
                    + " the background",
                null,
                measurement.Commit
            );
        }

        var commit = measurement.Commit.Length > 7 ? measurement.Commit[..7] : measurement.Commit;
        if (measurement.Failed)
        {
            return new(
                "failed",
                $"exact for {measured} of {total} C# files; the rest are counted from source: {measurement.Waiting}",
                Fix,
                measurement.Commit
            );
        }

        if (measurement.Files.Count < measurement.Total)
        {
            var server = measurement.Waiting?.Contains("server", StringComparison.Ordinal) is true;
            return new(
                "partial",
                $"exact for {measured} of {total} C# files ({measurement.Source}); the rest are counted from source"
                    + $" until a sync measures them: {measurement.Waiting}",
                server ? Fix : null,
                measurement.Commit
            );
        }

        return new(
                "ready",
                $"exact for all {total} C# files ({measurement.Source}), measured {measurement.MeasuredAt} at {commit}",
                null,
                measurement.Commit
            );
    }

    /// <summary>Runs, reports and logs of the Microsoft.CodeAnalysis.Metrics worker, and its tool cache.</summary>
    private void RemoveLeftovers()
    {
        try
        {
            foreach (var name in new[] { "runs" })
            {
                var path = Path.Combine(directory, name);
                if (System.IO.Directory.Exists(path))
                {
                    System.IO.Directory.Delete(path, recursive: true);
                }
            }

            foreach (var name in new[] { "worker.json", "worker.lock", "report.xml", "worker.log" })
            {
                File.Delete(Path.Combine(directory, name));
            }

            var tools = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(directory)!)!, "tools");
            if (System.IO.Directory.Exists(tools))
            {
                foreach (var old in System.IO.Directory.EnumerateDirectories(tools, "metrics-*"))
                {
                    System.IO.Directory.Delete(old, recursive: true);
                }

                if (!System.IO.Directory.EnumerateFileSystemEntries(tools).Any())
                {
                    System.IO.Directory.Delete(tools);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Another process may still hold one: the next save tries again.
        }
    }

    private static string MachineDirectory(string globalConfigurationPath) =>
        Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!;
}
