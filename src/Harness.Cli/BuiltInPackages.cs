using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;

namespace Harness.Cli;

/// <summary>
/// The built-in NuGet provider's factory for <c>ConfiguredProviders.Build</c> (TASK-0268): it lives beside the package
/// feeds in Harness.Infrastructure, which Harness.Providers may not reference, so the composition hands it in as the
/// built-in search's tools are. It shares the package checks' switches: [architecture.packages] enabled, the
/// user-level NuGet.Config and HARNESS_NUGET_OFFLINE.
/// </summary>
internal static class BuiltInPackages
{
    public static Func<ProviderConfiguration, IProvider> Factory(
        ProjectLifecycle lifecycle,
        string root,
        HarnessConfiguration configuration
    ) =>
        _ => new NuGetPackageProvider(
            PackageTools.ProviderName,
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
