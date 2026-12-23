using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// harness doctor's 'npm-registries' check (TASK-0287): whether the registries the npm configuration of the
/// repository's package folders names can be read for newer versions, deprecations and vulnerabilities, whether each
/// answers npm's advisories endpoint, and how to fix one that cannot be read. It never prints a credential.
/// </summary>
public static class NpmRegistriesCheck
{
    public const string Name = "npm-registries";

    /// <summary>Package folders looked at, at most.</summary>
    private const int MostFolders = 20;

    /// <summary>
    /// The check, or null when there is nothing to check: no package.json, lookups off, or offline
    /// (HARNESS_NPM_OFFLINE).
    /// </summary>
    /// <param name="userFile">The user's .npmrc: null for this system's, empty for none.</param>
    /// <param name="globalFile">The global npmrc: null for this system's, empty for none.</param>
    /// <param name="environment">The environment npm settings are read with: null for this process's.</param>
    public static async Task<HealthCheck?> CheckAsync(
        string root,
        string globalConfigurationPath,
        string? userFile,
        string? globalFile,
        HttpClient? http,
        CancellationToken token,
        IReadOnlyDictionary<string, string>? environment = null
    )
    {
        if (NpmMetadata.Offline || !PackageSourcesCheck.Enabled(root, globalConfigurationPath))
        {
            return null;
        }

        var folders = PackageFolders(root);
        if (folders.Count is 0)
        {
            return null;
        }

        var metadata = NpmMetadata.For(globalConfigurationPath, http);
        List<NpmRegistryState> states = [];
        List<string> errors = [];
        foreach (var folder in folders)
        {
            var settings = NpmSettings.Load(folder, userFile, globalFile, environment);
            errors.AddRange(settings.Errors);
            var unread = settings
                .Registries.Where(registry =>
                    !states.Any(state =>
                        string.Equals(state.Registry.Location, registry.Location, StringComparison.OrdinalIgnoreCase)
                    )
                )
                .ToArray();
            if (unread.Length is 0)
            {
                continue;
            }

            states.AddRange(await metadata.CheckRegistriesAsync(settings, token, unread).ConfigureAwait(false));
        }

        return Health(states, errors);
    }

    /// <summary>The check from how each registry answered, with the configuration's errors.</summary>
    public static HealthCheck Health(IReadOnlyList<NpmRegistryState> states, IReadOnlyList<string> errors)
    {
        ArgumentNullException.ThrowIfNull(states);
        ArgumentNullException.ThrowIfNull(errors);
        var read = states.Where(item => item.Problem is null).ToArray();
        var withoutAdvisories = read.Where(item => item.Advisories is false)
            .Select(item => Label(item.Registry))
            .ToArray();
        var configuration =
            errors.Count > 0
                ? "; npm configuration: " + string.Join("; ", errors.Distinct(StringComparer.Ordinal))
                : "";
        var advisories =
            withoutAdvisories.Length > 0
                ? "; no vulnerabilities from "
                    + string.Join(", ", withoutAdvisories)
                    + ", which does not answer npm's advisories endpoint"
                : "";
        var failed = states.Select(item => item.Problem).OfType<PackageSourceProblem>().ToArray();
        if (failed.Length is 0)
        {
            return new(
                Name,
                errors.Count > 0 ? "warn" : "ok",
                "npm versions and advisories are read from "
                    + string.Join(", ", read.Select(item => Label(item.Registry)))
                    + advisories
                    + configuration,
                errors.Count > 0
                    ? "correct those settings of the npm configuration: set the variables they name, and point cafile "
                        + "at a PEM file with the registry's root CA certificate; or remove them"
                    : null
            );
        }

        return new(
            Name,
            "warn",
            "npm package metadata cannot be read from "
                + string.Join("; ", failed.Select(problem => problem.Text))
                + "; Architecture shows no newer versions or vulnerabilities from it"
                + advisories
                + configuration,
            PackageSourcesCheck.Fixes(failed)
        );
    }

    private static string Label(NpmRegistryEntry registry) =>
        $"{PackageSourceProblem.Shown(registry.Location)} ({registry.Key})";

    /// <summary>
    /// The folders holding a package.json within four folders of the root, the root first; node_modules, hidden
    /// folders, bin and obj are not entered.
    /// </summary>
    private static List<string> PackageFolders(string root)
    {
        List<string> found = [];
        Queue<(string Folder, int Depth)> queue = new([(root, 0)]);
        while (queue.TryDequeue(out var item) && found.Count < MostFolders)
        {
            try
            {
                if (File.Exists(Path.Combine(item.Folder, "package.json")))
                {
                    found.Add(item.Folder);
                }

                if (item.Depth >= 4)
                {
                    continue;
                }

                foreach (
                    var child in Directory
                        .EnumerateDirectories(item.Folder)
                        .Where(child =>
                            Path.GetFileName(child) is not ("node_modules" or "bin" or "obj") and not ['.', ..]
                        )
                        .Order(StringComparer.Ordinal)
                )
                {
                    queue.Enqueue((child, item.Depth + 1));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // a folder that cannot be read is skipped
            }
        }

        return found;
    }
}
