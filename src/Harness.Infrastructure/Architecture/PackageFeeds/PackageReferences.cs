using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A package a project of the repository references directly, at the version it is restored at.</summary>
/// <param name="Id">The package id as the project writes it.</param>
/// <param name="Version">The version in use; empty when the project gives none harness can know (a property it
/// cannot resolve, a floating version or an open range).</param>
/// <param name="Declared">The version as written, for a note when it is not known.</param>
public sealed record PackageReferenceInUse(string Id, string Version, string Declared);

/// <summary>
/// The packages the repository's projects reference directly, read statically as the package checks (TASK-0141)
/// read them (<see cref="StaticMsBuild"/>: PackageReference with Version or VersionOverride, central package
/// management through Directory.Packages.props, Directory.Build.props and .targets), never by running MSBuild.
/// </summary>
public static class PackageReferences
{
    /// <summary>
    /// Each directly referenced package once per version in use (a package no project gives a known version to once,
    /// without one), ordered by id and then version.
    /// </summary>
    public static IReadOnlyList<PackageReferenceInUse> Direct(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var projects = PackageFrameworks
            .BuildFiles(root)
            .Where(PackageFrameworks.Project)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (projects.Length is 0)
        {
            return [];
        }

        var repository = new AnalysisRepository(root, projects);
        var build = new StaticMsBuild(repository);
        List<PackageReferenceInUse> found = [];
        foreach (var project in projects)
        {
            foreach (var package in build.Evaluate(project).Packages.Where(package => package.Name.Length > 0))
            {
                var version = NuGetVersion.InUse(package.Version, package.Unresolved);
                found.Add(new(package.Name, version?.Text ?? "", package.Version));
            }
        }

        var known = found
            .Where(package => package.Version.Length > 0)
            .Select(package => package.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. found
                .Where(package => package.Version.Length > 0 || !known.Contains(package.Id))
                .DistinctBy(package => PackageCheck.Key(package.Id, package.Version))
                .OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
                .ThenBy(package => NuGetVersion.Parse(package.Version)),
        ];
    }

    /// <summary>
    /// The version of a package the repository uses: the newest known version its projects reference, empty when they
    /// do not reference it (or give no known version).
    /// </summary>
    public static string VersionOf(IReadOnlyList<PackageReferenceInUse> references, string id)
    {
        ArgumentNullException.ThrowIfNull(references);
        return references
                .Where(package =>
                    package.Version.Length > 0 && package.Id.Equals(id, StringComparison.OrdinalIgnoreCase)
                )
                .MaxBy(package => NuGetVersion.Parse(package.Version))
                ?.Version
            ?? "";
    }
}
