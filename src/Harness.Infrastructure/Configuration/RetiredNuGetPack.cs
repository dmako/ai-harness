using System.Text.Json.Nodes;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Configuration;

/// <summary>
/// The nuget pack (DimonSmart.NugetMcpServer started through dnx) that harness shipped until TASK-0268, and its
/// [providers.nuget] tables: harness now serves package_api itself as the built-in NuGet provider, which takes the
/// table's enabled and routing keys (<see cref="PackageTools.Keys"/>). Loading leaves the pack's own keys out; init and
/// 'harness migrate' delete a table that only set up the pack, and migrate reports one with settings of the user's.
/// </summary>
public static class RetiredNuGetPack
{
    /// <summary>The table harness wrote for the pack.</summary>
    public const string Table = "providers." + PackageTools.ProviderName;

    /// <summary>The server package the pack started.</summary>
    public const string Server = "DimonSmart.NugetMcpServer";

    /// <summary>The pack's own keys, which only started and mapped its server.</summary>
    private static readonly string[] PackKeys = ["pack", "command", "args", "dir", "timeout_ms", "languages"];

    /// <summary>
    /// Whether a provider table is the built-in NuGet provider's: [providers.nuget] without a type (or of type
    /// builtin), naming no pack or the retired nuget pack.
    /// </summary>
    public static bool BuiltIn(string name, JsonObject table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return name == PackageTools.ProviderName
            && Text(table, "type") is "" or SearchTools.ProviderType
            && Text(table, "pack") is "" or PackageTools.ProviderName;
    }

    /// <summary>The table as the built-in provider takes it: type builtin and the keys it has, nothing else.</summary>
    public static JsonObject Loaded(JsonObject table)
    {
        ArgumentNullException.ThrowIfNull(table);
        JsonObject loaded = new() { ["type"] = SearchTools.ProviderType };
        foreach (var (key, value) in table)
        {
            if (key is not "type" && PackageTools.Keys.Contains(key, StringComparer.Ordinal))
            {
                loaded[key] = value?.DeepClone();
            }
        }

        return loaded;
    }

    /// <summary>The keys of a built-in table that the built-in provider does not take (the pack's, left out).</summary>
    public static IReadOnlyList<string> Ignored(JsonObject table)
    {
        ArgumentNullException.ThrowIfNull(table);
        return
        [
            .. table.Select(pair => pair.Key).Where(key => !PackageTools.Keys.Contains(key, StringComparer.Ordinal)),
        ];
    }

    /// <summary>
    /// Whether one config.toml's [providers.nuget] only set up the retired pack: the server started through dnx (or
    /// by name) with its own keys, and nothing the user chose for package_api (enabled = false, only, context, other
    /// languages or keys). Such a table is deleted; any other is kept and reported.
    /// </summary>
    public static bool PackOnly(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (
            ConfigurationLoader.ProviderTable(text, PackageTools.ProviderName) is not { } table
            || !BuiltIn(PackageTools.ProviderName, table)
        )
        {
            return false;
        }

        var command = Text(table, "command");
        var args = table["args"] is JsonArray list
            ? list.Select(arg => arg is JsonValue value && value.TryGetValue<string>(out var text) ? text : "")
                .ToArray()
            : [];
        var server =
            command.Length > 0
                ? IsCommand(command)
                    && (args.Length is 0 || args.Any(arg => arg.StartsWith(Server, StringComparison.OrdinalIgnoreCase)))
                : args.Length is 0 && table.ContainsKey("pack");
        return server
            && table.All(pair => PackKeys.Contains(pair.Key, StringComparer.Ordinal) || pair.Key is "enabled")
            && (
                table["enabled"] is null
                || table["enabled"] is JsonValue enabled && enabled.TryGetValue<bool>(out var on) && on
            )
            && Text(table, "dir") is "" or "project"
            && (table["languages"] is null || CSharpOnly(table["languages"]));
    }

    private static bool CSharpOnly(JsonNode? languages) =>
        languages is JsonArray { Count: 1 } list
        && list[0] is JsonValue language
        && language.TryGetValue<string>(out var only)
        && only == "csharp";

    /// <summary>
    /// What 'harness migrate' says of a [providers.nuget] it keeps: the pack's keys it still sets, which the built-in
    /// provider leaves out; null when the table has none (or is not the built-in provider's, or is deleted).
    /// </summary>
    public static string? Report(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (
            ConfigurationLoader.ProviderTable(text, PackageTools.ProviderName) is not { } table
            || !BuiltIn(PackageTools.ProviderName, table)
            || PackOnly(text)
            || Ignored(table) is not { Count: > 0 } ignored
        )
        {
            return null;
        }

        return $"[{Table}] sets {string.Join(", ", ignored)} for the removed nuget pack (NugetMcpServer): harness "
            + "serves package_api itself now and leaves them out; delete them (the table takes "
            + string.Join(", ", PackageTools.Keys.Where(key => key is not "type"))
            + ")";
    }

    private static bool IsCommand(string command)
    {
        var name = Path.GetFileNameWithoutExtension(command.Replace('\\', '/').Split('/')[^1]);
        return name.Equals(ConfigurationLoader.LauncherCommand, StringComparison.OrdinalIgnoreCase)
            || name.Equals("NugetMcpServer", StringComparison.OrdinalIgnoreCase);
    }

    private static string Text(JsonObject table, string key) =>
        table[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
