using System.Text.Json;

namespace Harness.Core.Providers;

public interface IProviderRegistry
{
    Task DiscoverAsync(CancellationToken cancellationToken = default);
    IReadOnlyList<IProvider> Providers();
    IReadOnlyList<CapabilityInfo> Capabilities();
    IReadOnlySet<string> IndexedProviders();
    Task<IReadOnlyList<ProviderResult>> CallAsync(
        ProviderRequest request,
        Func<string, bool>? skip = null,
        CancellationToken cancellationToken = default
    );
    Task<(
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>?> Structure,
        IReadOnlyList<string> Errors
    )> OverviewAsync(Func<string, bool>? skip = null, CancellationToken cancellationToken = default);

    /// <summary>Providers harness would offer but could not register here (built-in search without rg and fd).</summary>
    IReadOnlyList<UnavailableProvider> Unavailable() => [];
}

/// <summary>A provider left out of the registry: why, and how to make it available.</summary>
public sealed record UnavailableProvider(string Name, string Detail, string? Fix = null);

/// <summary>Context discovery must filter excluded adapters before any handshake or capability read.</summary>
public interface IContextProviderRegistry : IProviderRegistry
{
    bool InContext(string name);
    Task DiscoverContextAsync(CancellationToken cancellationToken = default);
    IReadOnlyList<CapabilityInfo> ContextCapabilities();
}

public sealed record ProviderProjectSnapshot(
    string Root = "",
    string ProjectId = "",
    string Branch = "",
    string Commit = "",
    string Stale = "",
    bool CrossBranch = false,
    JsonElement? Stack = null
);

/// <summary>Project metadata and optional historical observations, independent of provider adapters.</summary>
public interface IProviderProjectSession
{
    Task<ProviderProjectSnapshot> ReadProviderProjectAsync(CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, JsonElement>> ReadProviderStatisticsAsync(
        string provider,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Whether the provider's server is older than its newest release (codebase-memory-mcp, TASK-0279): the version
    /// it runs (<paramref name="serverVersion"/> when its server reported one), the newer one and where to get it;
    /// null when it is up to date, its version is unknown or harness does not follow its releases.
    /// </summary>
    Task<JsonElement?> ReadProviderUpdateAsync(
        string provider,
        string serverVersion,
        CancellationToken cancellationToken
    ) => Task.FromResult<JsonElement?>(null);

    /// <summary>
    /// The package ecosystems (nuget, npm, pub) whose manifests in the repository reference the package directly
    /// (TASK-0289): package_api's info asks that ecosystem's provider when only one does.
    /// </summary>
    Task<IReadOnlyList<string>> ReadPackageEcosystemsAsync(string package, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Why package_api must not ask any registry about a package name (or a search for just that name): the repository
    /// uses it only as a pub package from elsewhere than pub.dev, whose name would tell a public server of private
    /// code (TASK-0314). Empty when it may be asked.
    /// </summary>
    /// <param name="ecosystem">The ecosystem asked for; empty for none.</param>
    Task<string> ReadWithheldPackageAsync(
        string name,
        string ecosystem,
        bool search,
        CancellationToken cancellationToken
    ) => Task.FromResult("");

    /// <summary>The exact-complexity worker's state for HEAD, or null when it is not enabled.</summary>
    Task<Architecture.ComplexityMetricsStatus?> ReadComplexityMetricsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<Architecture.ComplexityMetricsStatus?>(null);
}
