using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Core.Tasks;
using Tomlyn;
using Tomlyn.Model;

namespace Harness.Infrastructure.Configuration;

public static class ConfigurationLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        IgnoreReadOnlyProperties = true,
    };
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static LoadedConfiguration Load(string root) =>
        LoadFiles(
            ConfigurationPaths.GlobalPath(),
            string.IsNullOrEmpty(root) ? "" : ConfigurationPaths.ProjectPath(root)
        );

    public static LoadedConfiguration LoadFiles(string globalPath, string projectPath) =>
        LoadFiles(globalPath, projectPath, null);

    /// <summary>Loads the layers, reading a file's planned text instead of the file when one is given (a dry run).</summary>
    internal static LoadedConfiguration LoadFiles(
        string globalPath,
        string projectPath,
        IReadOnlyDictionary<string, string>? planned
    )
    {
        var effective = HarnessJson.SerializeToNode(new HarnessConfiguration(), JsonOptions)!.AsObject();
        var sources = new string[2];
        var paths = new[] { globalPath, projectPath };
        for (var index = 0; index < paths.Length; index++)
        {
            var path = paths[index];
            sources[index] = "";
            if (path.Length == 0)
            {
                continue;
            }

            try
            {
                var text = planned?.GetValueOrDefault(path)
                    ?? StrictUtf8.GetString(Storage.StorageFiles.ReadBytes(path));
                var layer = Parse(text.StartsWith('\uFEFF', StringComparison.Ordinal) ? text[1..] : text);
                // Validate unknown keys and types before pack expansion can obscure the source.
                _ = HarnessJson.Deserialize<HarnessConfiguration>(layer, JsonOptions);
                ExpandPacks(layer);
                foreach (var (key, value) in layer)
                {
                    if (effective[key] is JsonObject destination && value is JsonObject incoming)
                    {
                        foreach (var (name, setting) in incoming)
                        {
                            // This deliberately replaces a provider's entire table.
                            destination[name] = setting?.DeepClone();
                        }
                    }
                    else
                    {
                        effective[key] = value?.DeepClone();
                    }
                }

                ConfigurationValidation.Validate(
                    HarnessJson.Deserialize<HarnessConfiguration>(effective, JsonOptions)!
                );
                sources[index] = path;
            }
            catch (FileNotFoundException)
            {
                // Missing layers are optional; existing malformed layers are never ignored.
            }
            catch (DirectoryNotFoundException)
            {
                // Same semantics when the optional parent directory does not exist.
            }
            catch (Exception exception)
                when (exception
                        is IOException
                            or InvalidDataException
                            or UnauthorizedAccessException
                            or JsonException
                            or TomlException
                            or ArgumentException
                )
            {
                throw new InvalidDataException($"config {path}: {exception.Message}", exception);
            }
        }

        return new LoadedConfiguration(
            HarnessJson.Deserialize<HarnessConfiguration>(effective, JsonOptions)!,
            new ConfigurationSources(sources[0], sources[1])
        );
    }

    public static IReadOnlyList<string> Packs { get; } =
        typeof(ConfigurationLoader)
            .Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("Harness.Packs.", StringComparison.Ordinal))
            .Select(name => name["Harness.Packs.".Length..^".toml".Length])
            .Order(StringComparer.Ordinal)
            .ToArray();

    /// <summary>A built-in pack's own provider table, as a table naming only the pack gets it; null for no pack.</summary>
    public static ProviderConfiguration? PackDefaults(string pack)
    {
        if (!Packs.Contains(pack, StringComparer.Ordinal))
        {
            return null;
        }

        var layer = new JsonObject { ["providers"] = new JsonObject { [pack] = new JsonObject { ["pack"] = pack } } };
        ExpandPacks(layer);
        return HarnessJson.Deserialize<HarnessConfiguration>(layer, JsonOptions)!.Providers[pack];
    }

    /// <summary>
    /// The model prices: harness's shipped table (Configuration/Pricing/pricing.toml) with the configuration's
    /// [pricing.&lt;model&gt;] entries over it.
    /// </summary>
    public static PriceTable Prices(HarnessConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        Dictionary<string, ModelPrice> prices = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (model, price) in ShippedPricing.Value)
        {
            prices[model] = price;
        }
        foreach (var (model, price) in configuration.Pricing)
        {
            prices[model] = Price(price, prices.GetValueOrDefault(model));
        }
        return new(prices);
    }

    /// <summary>A configured price; what it leaves out comes from the shipped entry, else from its input price.</summary>
    private static ModelPrice Price(PriceConfiguration price, ModelPrice? shipped)
    {
        var input = price.Input ?? shipped?.Input ?? 0;
        return new(
            input,
            price.CachedInput ?? shipped?.CachedInput ?? input,
            price.CacheWrite ?? shipped?.CacheWrite ?? input,
            // An entry with its own input price is another price list: the shipped 1-hour rate is no part of it.
            price.CacheWriteHour
                ?? (price.Input is null ? shipped?.CacheWriteHour : null)
                ?? 2 * input,
            price.Output ?? shipped?.Output ?? 0
        );
    }

    private static readonly Lazy<IReadOnlyDictionary<string, ModelPrice>> ShippedPricing = new(() =>
    {
        using var stream = typeof(ConfigurationLoader).Assembly.GetManifestResourceStream("Harness.Pricing.toml")!;
        using var reader = new StreamReader(stream, StrictUtf8);
        var shipped = HarnessJson.Deserialize<HarnessConfiguration>(Parse(reader.ReadToEnd()), JsonOptions)!;
        return shipped.Pricing.ToDictionary(
            pair => pair.Key,
            pair => Price(pair.Value, null),
            StringComparer.OrdinalIgnoreCase
        );
    });

    private static JsonObject Parse(string text) =>
        HarnessJson
            .SerializeToNode(
                TomlSerializer.Deserialize(
                    text,
                    Harness.Infrastructure.Configuration.ConfigurationTomlContext.Default.TomlTable
                )
            )!
            .AsObject();

    /// <summary>
    /// A table using a removed pack, as the loaded configuration keeps it: a provider of type
    /// <see cref="RemovedPacks.ProviderType"/> naming the pack, which nothing starts and which is named unavailable
    /// instead of failing the whole configuration; its enabled stays: one turned off is kept, so harness ui can list it
    /// and switch it back on, and nothing reports it.
    /// </summary>
    private static JsonObject Removed(string pack, JsonObject table)
    {
        JsonObject removed = new() { ["type"] = RemovedPacks.ProviderType, ["pack"] = pack };
        if (table["enabled"] is { } enabled)
        {
            removed["enabled"] = enabled.DeepClone();
        }
        return removed;
    }

    /// <summary>The tool runner a pack may start its server through, its args naming the package.</summary>
    internal const string LauncherCommand = "dnx";

    /// <summary>
    /// The provider tables one config.toml text sets args in, as written there: the table's name, its command (the
    /// table's own, else its pack's) and the args. A text that is not valid TOML has none.
    /// </summary>
    /// <summary>A provider's table as one config file writes it (no pack or other layer merged); null without one.</summary>
    internal static JsonObject? ProviderTable(string text, string name)
    {
        try
        {
            return Parse(text.StartsWith('\uFEFF', StringComparison.Ordinal) ? text[1..] : text)["providers"]?[name]
                as JsonObject;
        }
        catch (TomlException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<(string Name, string Command, IReadOnlyList<string> Args)> ProviderArgs(string text)
    {
        JsonObject layer;
        try
        {
            layer = Parse(text.StartsWith('﻿', StringComparison.Ordinal) ? text[1..] : text);
        }
        catch (TomlException)
        {
            return [];
        }

        if (layer["providers"] is not JsonObject providers)
        {
            return [];
        }

        List<(string, string, IReadOnlyList<string>)> found = [];
        foreach (var (name, value) in providers)
        {
            if (value is not JsonObject table || table["args"] is not JsonArray args)
            {
                continue;
            }

            var pack = PackOf(name, table);
            var command = table["command"]?.GetValue<string>()
                ?? (Packs.Contains(pack, StringComparer.Ordinal) ? PackDefaults(pack)?.Command : null)
                ?? "";
            found.Add(
                (
                    name,
                    command,
                    args.Select(arg =>
                            arg is JsonValue scalar && scalar.TryGetValue<string>(out var argument) ? argument : ""
                        )
                        .ToArray()
                )
            );
        }

        return found;
    }

    /// <summary>
    /// Replaces each provider table that names a pack (by pack, or by its own name without a type) with the pack's
    /// mapping and the table's own settings over it; a removed pack becomes a provider named unavailable.
    /// </summary>
    private static void ExpandPacks(JsonObject layer)
    {
        if (layer["providers"] is not JsonObject providers)
        {
            return;
        }

        foreach (var (name, value) in providers.ToArray())
        {
            var table = value!.AsObject();
            if (RetiredNuGetPack.BuiltIn(name, table))
            {
                // the nuget pack's table is the built-in NuGet provider's now; what only the pack used is left out
                providers[name] = RetiredNuGetPack.Loaded(table);
                continue;
            }

            var pack = PackOf(name, table);
            if (pack.Length == 0)
            {
                Unpacked(name, table);
                continue;
            }

            if (RemovedPacks.Contains(pack))
            {
                // a removed pack still in use fails only its own provider, not the whole configuration
                providers[name] = Removed(pack, table);
                continue;
            }

            providers[name] = Expanded(name, pack, table);
        }
    }

    /// <summary>The pack a table names: its pack key, else its own name when it has no type and a pack has it.</summary>
    private static string PackOf(string name, JsonObject table)
    {
        if (table["pack"]?.GetValue<string>() is { Length: > 0 } pack)
        {
            return pack;
        }

        if (!string.IsNullOrEmpty(table["type"]?.GetValue<string>()))
        {
            return "";
        }

        return Packs.Contains(name, StringComparer.Ordinal) || RemovedPacks.Contains(name) ? name : "";
    }

    /// <summary>
    /// A table without a pack: [providers.search] without a type is the built-in search, and [providers.npm] or
    /// [providers.pub] without a type is that built-in package provider while it sets only the keys that provider takes
    /// (one with a command or any other key of its own is the user's own MCP server, as before the built-in provider).
    /// </summary>
    private static void Unpacked(string name, JsonObject table)
    {
        if (!string.IsNullOrEmpty(table["type"]?.GetValue<string>()))
        {
            return;
        }

        if (
            name == SearchTools.ProviderName
            || name is PackageTools.NpmProviderName or PackageTools.PubProviderName
                && table.All(pair => PackageTools.Keys.Contains(pair.Key, StringComparer.Ordinal))
        )
        {
            table["type"] = SearchTools.ProviderType;
        }
    }

    /// <summary>The pack's mapping with the table's settings over it.</summary>
    private static JsonObject Expanded(string name, string pack, JsonObject table)
    {
        if (pack == PackageTools.ProviderName)
        {
            throw new InvalidDataException(
                $"providers.{name}.pack: the nuget pack was removed: harness serves package_api itself as "
                    + $"[providers.{PackageTools.ProviderName}]; delete [providers.{name}]"
            );
        }

        if (!Packs.Contains(pack, StringComparer.Ordinal))
        {
            throw new InvalidDataException($"providers.{name}.pack: unknown provider pack '{pack}'");
        }

        using var stream = typeof(ConfigurationLoader).Assembly.GetManifestResourceStream(
            $"Harness.Packs.{pack}.toml"
        )!;
        using var reader = new StreamReader(stream, StrictUtf8);
        var expanded = Parse(reader.ReadToEnd());
        if (DropsLauncherArguments(table, expanded))
        {
            expanded.Remove("args");
        }

        foreach (var (key, setting) in table)
        {
            Merge(expanded, key, setting);
        }

        expanded["pack"] = pack;
        return expanded;
    }

    /// <summary>
    /// A pack started through dnx names its package in args: another command (an installed tool,
    /// command = "roslynmcp") takes none of them unless it gives its own.
    /// </summary>
    private static bool DropsLauncherArguments(JsonObject table, JsonObject pack) =>
        table["command"]?.GetValue<string>() is { } command
        && command != LauncherCommand
        && !table.ContainsKey("args")
        && pack["command"]?.GetValue<string>() is LauncherCommand;

    /// <summary>A capability or variable set in the table replaces the pack's; any other setting replaces it whole.</summary>
    private static void Merge(JsonObject expanded, string key, JsonNode? setting)
    {
        if (key is not ("capabilities" or "env") || expanded[key] is not JsonObject merged)
        {
            expanded[key] = setting?.DeepClone();
            return;
        }

        foreach (var (entry, entrySetting) in setting!.AsObject())
        {
            merged[entry] = entrySetting?.DeepClone();
        }
    }
}
