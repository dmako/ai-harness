using Harness.Core.Architecture;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A package at the version in use, with the ecosystem that reads it.</summary>
public readonly record struct WantedPackage(PackageEcosystem Ecosystem, string Name, string Version)
{
    public string Key => Ecosystem.Key(Name, Version);
}

/// <summary>
/// Package lookups for a repository's package inventory, every ecosystem at once (TASK-0288): NuGet packages from the
/// sources the repository's NuGet configuration names, npm packages from the registries each package folder's npm
/// configuration names (the folders' settings loaded once each), pub packages from pub.dev (TASK-0314).
/// The answer's statuses are keyed by
/// <see cref="PackageEcosystem.Key"/>, so equal names in two ecosystems stay apart.
/// </summary>
public static class InventoryLookup
{
    /// <summary>
    /// The inventory's registry packages with a version in use, each once per ecosystem, name and version; the
    /// manifest folder of each npm one comes along so its npm configuration decides the registry.
    /// </summary>
    public static IEnumerable<(WantedPackage Package, string Manifest)> InUse(PackageInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return Used(inventory);
    }

    private static IEnumerable<(WantedPackage Package, string Manifest)> Used(PackageInventory inventory)
    {
        foreach (var manifest in inventory.Manifests)
        {
            var rules = manifest.Rules;
            foreach (var package in manifest.Packages)
            {
                if (
                    package.Source is PackageSources.Registry
                    && rules.InUse(package.Version, package.Unresolved) is { } version
                )
                {
                    yield return (new(rules, package.Name, version.Text), manifest.Path);
                }
            }
        }
    }

    /// <summary>
    /// The statuses of <paramref name="wanted"/> (every package in use when null): NuGet's read in
    /// <paramref name="nugetMode"/>, npm's in <paramref name="npmMode"/>, pub's in <paramref name="pubMode"/>; problems
    /// and notes of all together. A pub package is asked about only when the inventory itself has it from pub.dev at that
    /// version, whatever <paramref name="wanted"/> says: no other name leaves the machine.
    /// </summary>
    /// <param name="root">The repository's root: NuGet settings and each npm package folder are read below it.</param>
    /// <param name="nugetUserFile">The user's NuGet.Config: null for this system's, empty for none.</param>
    /// <param name="http">The client every ecosystem is read through: null for each one's own.</param>
    /// <param name="calls">Counts the requests made to registries; null for nobody.</param>
    /// <param name="clock">The time every ecosystem's answers are dated and aged by; null for the system's.</param>
    public static async Task<PackageLookup> LookupAsync(
        string root,
        PackageInventory inventory,
        IReadOnlyCollection<WantedPackage>? wanted,
        string globalConfigurationPath,
        string? nugetUserFile,
        PackageLookupMode nugetMode,
        PackageLookupMode npmMode,
        PackageLookupMode pubMode,
        CancellationToken token,
        HttpClient? http = null,
        RegistryCalls? calls = null,
        Func<DateTimeOffset>? clock = null
    )
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var began = clock?.Invoke() ?? DateTimeOffset.UtcNow;
        AnswerTimes times = new();
        var used = InUse(inventory).ToArray();
        var asked = wanted ?? [.. used.Select(use => use.Package)];
        var keys = asked.Select(package => package.Key).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, PackageStatus> statuses = new(StringComparer.Ordinal);
        List<PackageSourceProblem> problems = [];
        List<string> notes = [];

        var nuget = asked
            .Where(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.NuGet))
            .Select(package => (package.Name, package.Version))
            .ToArray();
        if (nuget.Length > 0)
        {
            var lookup = await PackageMetadata
                .For(globalConfigurationPath, http, calls, clock)
                .LookupAsync(NuGetSettings.Load(root, nugetUserFile), nuget, nugetMode, token)
                .ConfigureAwait(false);
            Merge(lookup, statuses, problems, notes, times);
        }

        // npm: each package with the settings of the first package folder using it, else the repository root's
        var npm = asked.Where(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.Npm)).ToArray();
        if (npm.Length > 0)
        {
            var folders = used.Where(use => keys.Contains(use.Package.Key))
                .GroupBy(use => use.Package.Key, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => Folder(root, group.First().Manifest),
                    StringComparer.Ordinal
                );
            var metadata = NpmMetadata.For(globalConfigurationPath, http, calls, clock);
            Dictionary<string, NpmSettings> settings = new(StringComparer.Ordinal);
            foreach (
                var group in npm.GroupBy(
                    package => folders.GetValueOrDefault(package.Key) ?? Folder(root, ""),
                    StringComparer.Ordinal
                )
            )
            {
                var folder = NpmSettings.ProjectFolder(group.Key);
                if (!settings.TryGetValue(folder, out var loaded))
                {
                    loaded = NpmSettings.Load(folder);
                    settings[folder] = loaded;
                    notes.AddRange(loaded.Errors.Select(error => "npm configuration: " + error));
                }

                var lookup = await metadata
                    .LookupAsync(
                        loaded,
                        group.Select(package => (package.Name, package.Version)),
                        npmMode,
                        token,
                        began
                    )
                    .ConfigureAwait(false);
                Merge(lookup, statuses, problems, notes, times);
            }
        }

        var ours = used.Select(use => use.Package.Key).ToHashSet(StringComparer.Ordinal);
        var pub = asked
            .Where(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.Pub) && ours.Contains(package.Key))
            .Select(package => (package.Name, package.Version))
            .ToArray();
        if (pub.Length > 0)
        {
            var lookup = await PubMetadata
                .For(globalConfigurationPath, http, calls, clock)
                .LookupAsync(pub, pubMode, token)
                .ConfigureAwait(false);
            Merge(lookup, statuses, problems, notes, times);
        }

        return new(
            statuses,
            problems.DistinctBy(problem => problem.Location, StringComparer.OrdinalIgnoreCase).ToArray(),
            notes.Distinct(StringComparer.Ordinal).ToArray()
        )
        {
            Checked = times.Oldest,
        };
    }

    /// <summary>What a lookup gives within <paramref name="limit"/>; null when its sources did not answer by then.</summary>
    public static async Task<PackageLookup?> WithinAsync(
        TimeSpan limit,
        Func<CancellationToken, Task<PackageLookup>> lookup,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(lookup);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(limit);
        try
        {
            return await lookup(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    private static string Folder(string root, string manifest) =>
        Path.GetFullPath(Path.Combine(root, Path.GetDirectoryName(manifest) ?? ""));

    private static void Merge(
        PackageLookup lookup,
        Dictionary<string, PackageStatus> statuses,
        List<PackageSourceProblem> problems,
        List<string> notes,
        AnswerTimes times
    )
    {
        foreach (var (key, status) in lookup.Packages)
        {
            statuses.TryAdd(key, status);
        }

        problems.AddRange(lookup.Problems);
        notes.AddRange(lookup.Notes);
        times.Add(lookup.Checked);
    }
}
