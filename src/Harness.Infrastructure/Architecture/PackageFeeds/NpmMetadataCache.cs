using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A cached package document; Found is false when the registry does not have the package.</summary>
public sealed record CachedPackument(DateTimeOffset Fetched, bool Found, NpmPackument Packument);

/// <summary>A package's cached advisories, with the versions they were asked for.</summary>
public sealed record CachedNpmAdvisories(
    DateTimeOffset Fetched,
    IReadOnlyList<string> Versions,
    IReadOnlyList<NpmAdvisory> Advisories
);

/// <summary>
/// npm registry answers on disk beside the machine's harness configuration (cache/npm), a folder per registry (named
/// by a hash of its URL): registry.json (whether it answers the advisories endpoint), packuments/ (versions,
/// dist-tags and deprecations only, never the whole document), advisories/ (per package, with the versions asked),
/// and for package_api manifests/ and search/ (dated by the file). Files are named by the package name and a hash of
/// it and replaced whole; a file that cannot be read counts as missing. No credential is ever written. pub.dev's answers
/// are kept the same way in cache/pub, as documents alone (<see cref="PubMetadata"/>).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "Hashes and registry URLs are kept in lower case."
)]
public sealed class NpmMetadataCache(string directory)
{
    public string Directory => directory;

    public static NpmMetadataCache For(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "cache", "npm"));

    /// <summary>A registry's folder: the first 16 hex digits of the SHA-256 of its lower-case URL.</summary>
    public string RegistryDirectory(string registry) =>
        Path.Combine(directory, Hash(registry.Trim().ToLowerInvariant()));

    public CachedPackument? Packument(string registry, string name) =>
        Read(
            NamePath(registry, "packuments", name),
            node => new CachedPackument(
                Time(node),
                node["found"]?.GetValue<bool>() ?? false,
                new(name, Strings(node["versions"]), Map(node["tags"]), Map(node["deprecations"]))
            )
        );

    public void SavePackument(string registry, CachedPackument packument)
    {
        ArgumentNullException.ThrowIfNull(packument);
        Write(
            NamePath(registry, "packuments", packument.Packument.Name),
            new JsonObject
            {
                ["name"] = packument.Packument.Name,
                ["fetched"] = Stamp(packument.Fetched),
                ["found"] = packument.Found,
                ["versions"] = Array(packument.Packument.Versions),
                ["tags"] = Object(packument.Packument.Tags),
                ["deprecations"] = Object(packument.Packument.Deprecations),
            }
        );
    }

    public CachedNpmAdvisories? Advisories(string registry, string name) =>
        Read(
            NamePath(registry, "advisories", name),
            node => new CachedNpmAdvisories(
                Time(node),
                Strings(node["versions"]),
                node["advisories"] is JsonArray list
                    ? list.OfType<JsonObject>()
                        .Select(item => new NpmAdvisory(
                            Text(item, "severity"),
                            Text(item, "url"),
                            Text(item, "title"),
                            Text(item, "versions")
                        ))
                        .ToArray()
                    : []
            )
        );

    public void SaveAdvisories(string registry, string name, CachedNpmAdvisories advisories)
    {
        ArgumentNullException.ThrowIfNull(advisories);
        Write(
            NamePath(registry, "advisories", name),
            new JsonObject
            {
                ["name"] = name,
                ["fetched"] = Stamp(advisories.Fetched),
                ["versions"] = Array(advisories.Versions),
                ["advisories"] = new JsonArray([
                    .. advisories.Advisories.Select(advisory =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["severity"] = advisory.Severity,
                                ["url"] = advisory.Link,
                                ["title"] = advisory.Title,
                                ["versions"] = advisory.Versions,
                            }
                    ),
                ]),
            }
        );
    }

    /// <summary>Whether the registry answered the advisories endpoint, and when that was learnt; null when unknown.</summary>
    public (DateTimeOffset Fetched, bool Offered)? AdvisoriesOffered(string registry) =>
        Read(
            Path.Combine(RegistryDirectory(registry), "registry.json"),
            node => new Offered(Time(node), node["advisories"]?.GetValue<bool>() ?? false)
        )
            is { } read
            ? (read.Fetched, read.Answers)
            : null;

    private sealed record Offered(DateTimeOffset Fetched, bool Answers);

    public void SaveAdvisoriesOffered(string registry, DateTimeOffset fetched, bool offered) =>
        Write(
            Path.Combine(RegistryDirectory(registry), "registry.json"),
            new JsonObject
            {
                ["registry"] = registry,
                ["fetched"] = Stamp(fetched),
                ["advisories"] = offered,
            }
        );

    /// <summary>
    /// A document package_api or pub's lookups stored (kind manifests, search or packages, under a key), with when it
    /// was written.
    /// </summary>
    public (DateTimeOffset Fetched, string Text)? Document(string registry, string kind, string key)
    {
        var path = NamePath(registry, kind, key);
        try
        {
            return File.Exists(path)
                ? (new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero), File.ReadAllText(path))
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Stores a document; its file time records <paramref name="fetched"/>, which Document reads back.</summary>
    public void SaveDocument(string registry, string kind, string key, string text, DateTimeOffset fetched)
    {
        var path = NamePath(registry, kind, key);
        WriteText(path, text);
        try
        {
            if (File.Exists(path))
            {
                File.SetLastWriteTimeUtc(path, fetched.UtcDateTime);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* The file's own time then stands for when it was fetched. */
        }
    }

    /// <summary>
    /// When the cache's packuments and advisories last changed, from their folders' times: part of what decides
    /// whether stored findings are still current.
    /// </summary>
    public string Stamp()
    {
        try
        {
            if (!System.IO.Directory.Exists(directory))
            {
                return "-";
            }

            var newest = new DirectoryInfo(directory)
                .EnumerateDirectories("*", SearchOption.AllDirectories)
                .Where(folder => folder.Name is not ("manifests" or "search"))
                .Select(folder => folder.LastWriteTimeUtc)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
            return newest.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "-";
        }
    }

    /// <summary>A package's file: its name made safe (a scoped name's '@' and '/' as '_') and a hash of the name.</summary>
    private string NamePath(string registry, string kind, string name) =>
        Path.Combine(
            RegistryDirectory(registry),
            kind,
            new string([.. name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_')])
                + "-"
                + Hash(name)[..8]
                + ".json"
        );

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    private static JsonArray Array(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)value)]);

    private static JsonObject Object(IReadOnlyDictionary<string, string> values)
    {
        JsonObject node = [];
        foreach (var (key, value) in values)
        {
            node[key] = value;
        }

        return node;
    }

    private static string[] Strings(JsonNode? node) =>
        node is JsonArray list
            ? list.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : "")
                .Where(text => text.Length > 0)
                .ToArray()
            : [];

    private static Dictionary<string, string> Map(JsonNode? node) =>
        node is JsonObject map
            ? map.Where(pair => pair.Value is JsonValue value && value.TryGetValue<string>(out _))
                .ToDictionary(pair => pair.Key, pair => pair.Value!.GetValue<string>(), StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

    private static T? Read<T>(string path, Func<JsonObject, T> read)
        where T : class
    {
        try
        {
            return File.Exists(path) && JsonNode.Parse(File.ReadAllText(path)) is JsonObject node ? read(node) : null;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or JsonException
                        or InvalidOperationException
                        or FormatException
            )
        {
            return null;
        }
    }

    private static void Write(string path, JsonObject node) => WriteText(path, node.ToJsonString());

    /// <summary>Replaces a file whole (written beside it, then moved); a cache that cannot be written stays as it was.</summary>
    private static void WriteText(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            StorageFiles.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, text, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            { /* A leftover temporary file is harmless. */
            }
        }
    }

    private static string Stamp(DateTimeOffset time) =>
        time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset Time(JsonObject node) =>
        DateTimeOffset.Parse(Text(node, "fetched"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}
