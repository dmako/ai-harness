namespace Harness.Core.Providers;

/// <summary>
/// The built-in NuGet provider (type builtin, registered as 'nuget'): package_api's search, info, types,
/// type_definition and skills read by harness itself over NuGet V3 from the sources the repository's nuget.config resolves to.
/// It serves C# repositories by default; [providers.nuget] enabled = false turns it off.
/// </summary>
public static class PackageTools
{
    public const string ProviderName = "nuget";

    /// <summary>The keys [providers.nuget] takes: no command, args or mapping, nothing to start.</summary>
    public static IReadOnlyList<string> Keys { get; } =
    ["type", "enabled", "timeout_ms", "only", "languages", "context"];

    /// <summary>The languages it serves unless [providers.nuget] languages says otherwise.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["csharp"];

    /// <summary>How long one call may take unless timeout_ms says otherwise: a first download can be large.</summary>
    public const int DefaultTimeoutMs = 60_000;

    /// <summary>The capabilities it offers.</summary>
    public static IReadOnlyList<string> Offered { get; } =
    [
        Capabilities.PackageSearch,
        Capabilities.PackageInfo,
        Capabilities.PackageTypes,
        Capabilities.PackageTypeDefinition,
        Capabilities.PackageSkills,
    ];

    /// <summary>
    /// Whether [providers.nuget] is (or defaults to) the built-in provider: no table, or a table of type builtin.
    /// A table of another type is a provider of the user's own that takes its place.
    /// </summary>
    public static bool BuiltIn(IReadOnlyDictionary<string, ProviderConfiguration> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        return providers.GetValueOrDefault(ProviderName) is not { } table || table.Type is SearchTools.ProviderType;
    }

    /// <summary>The built-in provider's settings: its table, or the defaults, serving C# unless it says otherwise.</summary>
    public static ProviderConfiguration Settings(IReadOnlyDictionary<string, ProviderConfiguration> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var table =
            providers.GetValueOrDefault(ProviderName) ?? new ProviderConfiguration { Type = SearchTools.ProviderType };
        return table with
        {
            Type = SearchTools.ProviderType,
            Languages = table.Languages.Length > 0 ? table.Languages : [.. Languages],
            TimeoutMs = table.TimeoutMs > 0 ? table.TimeoutMs : DefaultTimeoutMs,
        };
    }
}
