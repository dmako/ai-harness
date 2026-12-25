using Harness.Infrastructure.Projects;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// harness doctor's 'pub-registry' check (TASK-0314): whether pub.dev can be read for a project with a pubspec.yaml,
/// and how to fix it when it cannot. The request names no package.
/// </summary>
public static class PubRegistryCheck
{
    public const string Name = "pub-registry";

    /// <summary>The check, or null when there is nothing to check: no pubspec.yaml, lookups off, or offline.</summary>
    public static async Task<HealthCheck?> CheckAsync(
        string root,
        string globalConfigurationPath,
        HttpClient? http,
        CancellationToken token
    )
    {
        if (
            PubMetadata.Offline
            || !PackageSourcesCheck.Enabled(root, globalConfigurationPath)
            || !await RepositoryPackages.UsesPubAsync(root, token).ConfigureAwait(false)
        )
        {
            return null;
        }

        return
            await PubMetadata.For(globalConfigurationPath, http).CheckAsync(token).ConfigureAwait(false)
                is not { } problem
            ? new(Name, "ok", "pub versions and advisories are read from " + PubRegistry.Location)
            : new(
                Name,
                "warn",
                "pub package metadata cannot be read from "
                    + problem.Text
                    + "; Architecture shows no newer versions or vulnerabilities from it",
                problem.Fix
            );
    }
}
