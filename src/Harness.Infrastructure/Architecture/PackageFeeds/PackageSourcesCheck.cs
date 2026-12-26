using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// harness doctor's 'package-sources' check (TASK-0141): whether the package sources the repository's NuGet
/// configuration names can be read for newer versions and vulnerabilities, and how to fix one that cannot; also
/// whether package source mapping leaves packages the projects reference without a source (TASK-0316).
/// </summary>
public static class PackageSourcesCheck
{
    public const string Name = "package-sources";

    /// <summary>The check, or null when there is nothing to check: no .NET project, lookups off, or offline.</summary>
    public static async Task<HealthCheck?> CheckAsync(
        string root,
        string globalConfigurationPath,
        string? userFile,
        HttpClient? http,
        CancellationToken token
    )
    {
        if (PackageMetadata.Offline || !UsesNuGet(root) || !Enabled(root, globalConfigurationPath))
        {
            return null;
        }

        var settings = NuGetSettings.Load(root, userFile);
        var read = settings.Sources.Where(source => source.Enabled).Select(source => source.Key).ToArray();
        List<PackageSourceProblem> problems = [];
        if (settings.Mapping.Count > 0)
        {
            var packages = Referenced(root);
            if (PackageSourceProblem.Unmapped(settings, packages) is { } unmapped)
            {
                problems.Add(unmapped);
            }

            read = Mapped(settings, packages);
        }

        problems.AddRange(
            await PackageMetadata
                .For(globalConfigurationPath, http)
                .CheckSourcesAsync(settings, token)
                .ConfigureAwait(false)
        );
        return Health(read, problems);
    }

    /// <summary>The ids the repository's projects reference directly; none when they cannot be read.</summary>
    private static string[] Referenced(string root)
    {
        try
        {
            return [.. PackageReferences.Direct(root).Select(package => package.Id)];
        }
        catch (Exception error)
            when (Workspaces.WorkspaceEvidenceReader.ReadError(error) || error is InvalidOperationException)
        {
            return [];
        }
    }

    /// <summary>
    /// The enabled sources package source mapping lets a referenced package come from (without a referenced package,
    /// those it names).
    /// </summary>
    private static string[] Mapped(NuGetSettings settings, string[] packages) =>
        [
            .. settings
                .Sources.Where(source =>
                    source.Enabled
                    && (
                        packages.Length is 0
                            ? settings.Mapping.ContainsKey(source.Key)
                            : packages.Any(id => settings.SourcesFor(id).Contains(source))
                    )
                )
                .Select(source => source.Key),
        ];

    /// <summary>The check from what reading the sources gave.</summary>
    public static HealthCheck Health(IReadOnlyList<string> sources, IReadOnlyList<PackageSourceProblem> problems)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(problems);
        if (problems.Count is 0)
        {
            return new(
                Name,
                "ok",
                sources.Count is 0
                    ? "no package source is enabled: no upgrades or vulnerabilities are looked up"
                    : "upgrades and vulnerabilities are read from " + string.Join(", ", sources)
            );
        }

        return new(Name, "warn", Warning(problems), Fixes(problems));
    }

    /// <summary>What Architecture cannot show and why: packages without a source, then sources that cannot be read.</summary>
    private static string Warning(IReadOnlyList<PackageSourceProblem> problems)
    {
        var unread = problems.Where(problem => !problem.IsMapping).Select(problem => problem.Text).ToArray();
        var parts = problems
            .Where(problem => problem.IsMapping)
            .Select(problem => problem.Text + "; Architecture shows no upgrades or vulnerabilities for them");
        if (unread.Length > 0)
        {
            parts = parts.Append(
                "package metadata cannot be read from "
                    + string.Join("; ", unread)
                    + "; Architecture shows no upgrades or vulnerabilities from it"
            );
        }

        return string.Join("; ", parts);
    }

    /// <summary>Each source's fix on its own line, named when there are several.</summary>
    internal static string Fixes(IReadOnlyList<PackageSourceProblem> problems) =>
        problems.Count is 1
            ? problems[0].Fix
            : string.Join("\n", problems.Select(problem => problem.Label + ": " + problem.Fix));

    internal static bool Enabled(string root, string globalConfigurationPath)
    {
        try
        {
            return ConfigurationLoader
                .LoadFiles(globalConfigurationPath, ConfigurationPaths.ProjectPath(root))
                .Value.Architecture.Packages.Enabled;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Whether the repository has a .csproj or packages.config within four folders of its root.</summary>
    private static bool UsesNuGet(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 4,
            IgnoreInaccessible = true,
        };
        try
        {
            return Directory.Exists(root)
                && (
                    Directory.EnumerateFiles(root, "*.csproj", options).Any()
                    || Directory.EnumerateFiles(root, "packages.config", options).Any()
                );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
