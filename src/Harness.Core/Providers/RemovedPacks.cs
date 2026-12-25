namespace Harness.Core.Providers;

/// <summary>
/// Provider packs harness no longer ships, and what replaced them. A table still using one does not stop the
/// configuration from loading: it is kept as a provider of type <see cref="ProviderType"/>, which nothing starts and
/// which provider_status, Health and the Providers page name as unavailable, so every other provider still serves.
/// </summary>
public static class RemovedPacks
{
    /// <summary>The type a table using a removed pack gets in the loaded configuration.</summary>
    public const string ProviderType = "removed";

    private static readonly Dictionary<string, string> Replacements = new(StringComparer.Ordinal)
    {
        ["graphify-csharp"] =
            "use the roslyn-backed-mcp pack for C# callers, references and impact instead "
            + "([providers.roslyn-backed-mcp]; it starts the server with dnx, which needs the .NET 10 SDK)",
    };

    public static bool Contains(string pack) => Replacements.ContainsKey(pack);

    /// <summary>Every removed pack: calls recorded under these names are dropped by 'harness migrate'.</summary>
    public static IReadOnlyCollection<string> Names => Replacements.Keys;

    /// <summary>
    /// The providers a project's reports speak of (TASK-0246): its enabled providers whose pack still ships, the
    /// built-in search and the built-in package providers (nuget, npm, pub) unless a table turns one off. Calls recorded
    /// for any other name (a removed pack, a deleted or disabled table) are history.
    /// </summary>
    public static IReadOnlySet<string> Serving(IReadOnlyDictionary<string, ProviderConfiguration> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var names = providers
            .Where(pair => pair.Value.IsEnabled() && pair.Value.Type is not ProviderType && !Contains(pair.Value.Pack))
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        names.Add(SearchTools.ProviderName);
        foreach (var builtIn in PackageTools.All.Where(builtIn => !providers.ContainsKey(builtIn.Name)))
        {
            names.Add(builtIn.Name);
        }

        return names;
    }

    /// <summary>Why the provider does not serve: its pack was removed.</summary>
    public static string Detail(string pack) => $"the {pack} pack was removed";

    /// <summary>What to do instead, and how to stop being told: remove the table or turn it off.</summary>
    public static string Fix(string name, string pack) =>
        (Replacements.TryGetValue(pack, out var replacement) ? replacement + "; " : "")
        + $"delete [providers.{name}] or set enabled = false in it";

    /// <summary>The whole message: the pack was removed, and what to do instead.</summary>
    public static string Message(string name, string pack) => $"providers.{name}: {Detail(pack)}: {Fix(name, pack)}";
}
