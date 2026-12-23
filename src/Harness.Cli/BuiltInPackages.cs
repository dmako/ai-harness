using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;

namespace Harness.Cli;

/// <summary>
/// The built-in package providers' factory for <c>ConfiguredProviders.Build</c> (TASK-0268, TASK-0289): they live
/// beside the package feeds in Harness.Infrastructure, which Harness.Providers may not reference, so the composition
/// hands them in as the built-in search's tools are. They share the package checks' switches: [architecture.packages]
/// enabled, the user-level NuGet.Config, HARNESS_NUGET_OFFLINE and HARNESS_NPM_OFFLINE.
/// </summary>
internal static class BuiltInPackages
{
    public static Func<string, ProviderConfiguration, IProvider> Factory(
        ProjectLifecycle lifecycle,
        string root,
        HarnessConfiguration configuration
    ) =>
        (name, _) =>
            name == PackageTools.NpmProviderName
                ? new NpmPackageProvider(
                    name,
                    root,
                    new(
                        lifecycle.GlobalConfigurationPath,
                        configuration.Architecture.Packages.Enabled,
                        NpmMetadata.Offline
                    )
                )
                : new NuGetPackageProvider(
                    name,
                    root,
                    new(
                        lifecycle.GlobalConfigurationPath,
                        lifecycle.NuGetUserFile,
                        configuration.Architecture.Packages.Enabled,
                        PackageMetadata.Offline,
                        NuGetCatalog.DefaultGlobalPackages()
                    )
                );
}
