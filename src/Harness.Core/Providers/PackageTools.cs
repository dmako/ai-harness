namespace Harness.Core.Providers;

/// <summary>
/// One built-in package provider (type builtin): its registered name, which is also its ecosystem's name in
/// package_api's <c>ecosystem</c> argument, the languages it serves by default and the capabilities it offers.
/// </summary>
public sealed record BuiltInPackageProvider(
    string Name,
    string Display,
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> Offered
);

/// <summary>
/// The built-in package providers (type builtin): 'nuget' answers package_api's search, info, types,
/// type_definition and skills over NuGet V3 from the sources the repository's nuget.config resolves to (TASK-0268);
/// 'npm' answers search and info from the registries the package folder's npm configuration names (TASK-0289);
/// 'pub' answers search and info from pub.dev (TASK-0314). nuget serves C# repositories, npm TypeScript/JavaScript
/// and pub Dart ones by default; [providers.&lt;name&gt;] enabled = false
/// turns one off, and a table of another type is a provider of the user's own that takes its place.
/// </summary>
public static class PackageTools
{
    /// <summary>The built-in NuGet provider's name.</summary>
    public const string ProviderName = "nuget";

    /// <summary>The built-in npm provider's name.</summary>
    public const string NpmProviderName = "npm";

    /// <summary>The built-in pub provider's name.</summary>
    public const string PubProviderName = "pub";

    /// <summary>The keys a built-in package provider's table takes: no command, args or mapping.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    ["type", "enabled", "timeout_ms", "only", "languages", "context"];

    /// <summary>The languages the NuGet provider serves unless [providers.nuget] languages says otherwise.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["csharp"];

    /// <summary>How long one call may take unless timeout_ms says otherwise: a first download can be large.</summary>
    public const int DefaultTimeoutMs = 60_000;

    /// <summary>The capabilities the NuGet provider offers.</summary>
    public static IReadOnlyList<string> Offered { get; } =
    [
        Capabilities.PackageSearch,
        Capabilities.PackageInfo,
        Capabilities.PackageTypes,
        Capabilities.PackageTypeDefinition,
        Capabilities.PackageSkills,
    ];

    /// <summary>The built-in NuGet provider.</summary>
    public static BuiltInPackageProvider NuGet { get; } = new(ProviderName, "NuGet", Languages, Offered);

    /// <summary>The built-in npm provider: search and info; types, definitions and skills are NuGet's alone.</summary>
    public static BuiltInPackageProvider Npm { get; } =
        new(NpmProviderName, "npm", ["typescript"], [Capabilities.PackageSearch, Capabilities.PackageInfo]);

    /// <summary>The built-in pub provider: search and info, as npm's.</summary>
    public static BuiltInPackageProvider Pub { get; } =
        new(PubProviderName, "pub", ["dart"], [Capabilities.PackageSearch, Capabilities.PackageInfo]);

    /// <summary>Every built-in package provider, NuGet first.</summary>
    public static IReadOnlyList<BuiltInPackageProvider> All { get; } = [NuGet, Npm, Pub];

    /// <summary>The ecosystems package_api's ecosystem argument takes: the built-in providers' names.</summary>
    public static IReadOnlyList<string> Ecosystems { get; } = [.. All.Select(provider => provider.Name)];

    /// <summary>The built-in package provider of that name, or null.</summary>
    public static BuiltInPackageProvider? Find(string name) => All.FirstOrDefault(provider => provider.Name == name);

    /// <summary>
    /// Whether [providers.nuget] is (or defaults to) the built-in provider: no table, or a table of type builtin.
    /// A table of another type is a provider of the user's own that takes its place.
    /// </summary>
    public static bool BuiltIn(IReadOnlyDictionary<string, ProviderConfiguration> providers) =>
        BuiltIn(providers, NuGet);

    /// <summary>Whether [providers.&lt;name&gt;] is (or defaults to) that built-in package provider.</summary>
    public static bool BuiltIn(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        BuiltInPackageProvider provider
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(provider);
        return providers.GetValueOrDefault(provider.Name) is not { } table || table.Type is SearchTools.ProviderType;
    }

    /// <summary>The built-in NuGet provider's settings: its table, or the defaults, serving C# by default.</summary>
    public static ProviderConfiguration Settings(IReadOnlyDictionary<string, ProviderConfiguration> providers) =>
        Settings(providers, NuGet);

    /// <summary>A built-in package provider's settings: its table, or the defaults, with its own languages.</summary>
    public static ProviderConfiguration Settings(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        BuiltInPackageProvider provider
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(provider);
        var table =
            providers.GetValueOrDefault(provider.Name) ?? new ProviderConfiguration { Type = SearchTools.ProviderType };
        return table with
        {
            Type = SearchTools.ProviderType,
            Languages = table.Languages.Length > 0 ? table.Languages : [.. provider.Languages],
            TimeoutMs = table.TimeoutMs > 0 ? table.TimeoutMs : DefaultTimeoutMs,
        };
    }

    /// <summary>
    /// The built-in package providers that join a registry: each whose table is (or defaults to) the built-in one,
    /// where the table names it or the repository has one of its languages. A table that turns it off still joins,
    /// as the registry leaves out what is not enabled.
    /// </summary>
    public static IEnumerable<(BuiltInPackageProvider Provider, ProviderConfiguration Settings)> Serving(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        IReadOnlyList<string> languages
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(languages);
        return All.Where(provider =>
                BuiltIn(providers, provider)
                && (
                    providers.ContainsKey(provider.Name)
                    || languages.Intersect(provider.Languages, StringComparer.Ordinal).Any()
                )
            )
            .Select(provider => (provider, Settings(providers, provider)))
            .ToArray();
    }
}
