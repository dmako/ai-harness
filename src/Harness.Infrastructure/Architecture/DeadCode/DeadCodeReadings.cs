using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Measuring;

namespace Harness.Infrastructure.Architecture.DeadCode;

/// <summary>
/// Unused C# symbols read in the background (TASK-0322). The call makes the server compile the whole solution after a
/// change, and it used to run in every sync, just when agents asked. A sync now takes the last reading while the C# and
/// project files are the ones it was made of; after a change it leaves the findings as they are and has the background
/// measurer (TASK-0301) read again.
/// </summary>
internal static class DeadCodeReadings
{
    private const string InTheBackground = "read in the background";

    /// <summary>The files other than C# sources that decide what is compiled.</summary>
    private static readonly string[] ProjectFiles =
    [
        ".csproj",
        ".props",
        ".targets",
        ".sln",
        ".slnx",
        ".slnf",
        "global.json",
        "nuget.config",
        "packages.lock.json",
    ];

    internal static IProvider[] Providers(IProviderRegistry? providers) =>
        [
            .. (providers?.Providers() ?? []).Where(provider =>
                provider.Capabilities().Any(info => info.Capability is Capabilities.ArchDeadCode)
            ),
        ];

    /// <summary>
    /// The findings of what is stored, for a sync that leaves the reading to the background measurer; not answered, and
    /// waiting, when a provider has to read again: the findings taken before then stay.
    /// </summary>
    internal static (ProviderArchitectureRead Read, bool Waits) Stored(
        DeadCodeStore store,
        IProviderRegistry? providers,
        string root,
        IReadOnlyList<Finding> stored,
        Func<string, string> inputs
    )
    {
        var measurement = store.Load();
        var offering = Providers(providers);
        if (offering.Length is 0)
        {
            Mark(store, measurement, null);
            return (new([], false, []), false);
        }

        var readings = offering.Select(provider => Current(measurement, provider.Name, inputs)).ToArray();
        if (Array.Exists(readings, reading => reading is null))
        {
            Mark(store, measurement ?? new(), InTheBackground);
            return (new([], false, []), true);
        }

        Mark(store, measurement, null);
        var marked = DeadCodeReader.Marked(stored);
        var found = readings
            .OfType<DeadCodeReading>()
            .SelectMany(reading => DeadCodeReader.Findings(reading.Items, reading.Truncated, root, marked));
        return (new([.. found], true, []), false);
    }

    /// <summary>What the background measurer has to ask: one question per provider whose reading is out of date.</summary>
    internal static IEnumerable<MeasurePart> Parts(
        DeadCodeStore store,
        IProviderRegistry providers,
        string commit,
        Func<string, string> inputs
    )
    {
        var measurement = store.Load();
        return Providers(providers)
            .Where(provider => Current(measurement, provider.Name, inputs) is null)
            .Select(provider => new MeasurePart
            {
                What = "dead code",
                Provider = provider,
                Width = 1,
                Questions = [token => ReadAsync(store, providers, provider.Name, commit, inputs(provider.Name), token)],
                Save = (waiting, failed) => Mark(store, store.Load() ?? new(), waiting, failed),
            });
    }

    /// <summary>
    /// The C# and project files' content and how the provider is started, as one hash. A file that cannot be read now
    /// counts by its name.
    /// </summary>
    internal static string Hash(string root, IReadOnlyList<string> files, string provider)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(provider));
        foreach (var file in files.Where(Reads).Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes("\n" + file + "\n"));
            try
            {
                hash.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, file))));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // readable again, it is a change
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool Reads(string file)
    {
        var name = Path.GetFileName(file);
        return name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            || ProjectFiles.Any(known =>
                known.StartsWith('.', StringComparison.Ordinal)
                    ? name.EndsWith(known, StringComparison.OrdinalIgnoreCase)
                    : name.Equals(known, StringComparison.OrdinalIgnoreCase)
            );
    }

    private static DeadCodeReading? Current(
        DeadCodeMeasurement? measurement,
        string provider,
        Func<string, string> inputs
    ) =>
        measurement?.Readings.FirstOrDefault(reading =>
            reading.Provider == provider && reading.Inputs == inputs(provider)
        );

    /// <summary>Asks one provider and stores its answer; false when no server holds the workspace.</summary>
    private static async Task<bool> ReadAsync(
        DeadCodeStore store,
        IProviderRegistry providers,
        string provider,
        string commit,
        string inputs,
        CancellationToken token
    )
    {
        var answers = await providers
            .CallAsync(new(Capabilities.ArchDeadCode, Limit: DeadCodeReader.Asked), name => name != provider, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (answers is not [var answer] || answer.Skipped)
        {
            return false;
        }

        if (answer.Error is { } error)
        {
            throw error as ProviderException ?? new ProviderException(provider, error.Message, innerException: error);
        }

        var measurement = store.Load() ?? new();
        store.Save(
            measurement with
            {
                Readings =
                [
                    .. measurement.Readings.Where(reading => reading.Provider != provider),
                    new()
                    {
                        Provider = provider,
                        Inputs = inputs,
                        Commit = commit,
                        ReadAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        Truncated = answer.Truncated,
                        Items = answer.Items,
                    },
                ],
            }
        );
        return true;
    }

    /// <summary>Notes why a newer reading is still to come, or that none is, unless that is what the store says.</summary>
    private static void Mark(
        DeadCodeStore store,
        DeadCodeMeasurement? measurement,
        string? waiting,
        bool failed = false
    )
    {
        if (
            measurement is not null
            && (measurement.Waiting != waiting || measurement.Failed != failed || !store.Exists)
        )
        {
            store.Save(measurement with { Waiting = waiting, Failed = failed });
        }
    }
}
