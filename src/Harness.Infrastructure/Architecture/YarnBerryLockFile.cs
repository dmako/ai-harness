using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// <c>yarn.lock</c> of Yarn 2 and later: YAML, with <c>__metadata.version</c> 4 (Yarn 2 and 3.0), 5 (3.1), 6 (3.2 to
/// 3.8), 7 (4.0 release candidates) or 8 to 10 (Yarn 4), which have the same shape.
/// <para>
/// Each entry is keyed by the descriptors it satisfies (<c>"a@npm:^1.0.0, a@npm:^1.1.0"</c>; before Yarn 4 some lack
/// <c>npm:</c>) and names in <c>resolution</c> the locator installed: <c>a@npm:1.2.3</c>, <c>a@workspace:folder</c>,
/// <c>a@patch:…</c> of another locator, a git or tarball URL, <c>file:</c>, <c>link:</c>, <c>portal:</c> or
/// <c>exec:</c>. A dependency is looked up as Yarn resolves it: the root package.json's <c>resolutions</c> replace its
/// range, then a <c>catalog:</c> range is taken from the <c>.yarnrc.yml</c> beside the lock file, which the lock file
/// does not record. A patched package has the version of what it patches, whose own entry Yarn always writes.
/// </para>
/// </summary>
internal sealed partial class YarnBerryLock : NpmLockFile
{
    private const int OldestSupported = 4;
    private const int NewestSupported = 10;

    /// <summary>Patches of patches that are followed; a lock file has two at most (a user's on Yarn's own).</summary>
    private const int MostPatches = 8;

    private readonly AnalysisRepository _repository;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>The workspaces' names by folder ("" for the root).</summary>
    private readonly Dictionary<string, string> _workspaces = new(StringComparer.Ordinal);

    private List<Resolution>? _resolutions;

    /// <summary>Ranges by package name of each catalog; the default one is "".</summary>
    private Dictionary<string, Dictionary<string, string>>? _catalogs;

    private string? _catalogProblem;

    private YarnBerryLock(string path, AnalysisRepository repository)
        : base(path) => _repository = repository;

    private readonly record struct Entry(string Resolution, string Version);

    /// <summary>A <c>resolutions</c> field: <c>descriptor</c> or <c>from/descriptor</c>, and what replaces it.</summary>
    private sealed record Resolution(string? From, string? FromRange, string Name, string? Range, string Reference);

    public static YarnBerryLock Parse(string path, Stream stream, AnalysisRepository repository)
    {
        var lockFile = new YarnBerryLock(path, repository);
        using var reader = new StreamReader(stream, leaveOpen: true);
        lockFile.Problem = BoundedYaml.Read(reader, "Yarn does not write", lockFile.Load);
        if (lockFile.Problem is not null)
        {
            lockFile._entries.Clear();
            lockFile._workspaces.Clear();
        }

        return lockFile;
    }

    private string? Load(BoundedYaml yaml)
    {
        _ = yaml.Next(); // the stream's start
        if (yaml.Next() is not DocumentStart || yaml.Next() is not MappingStart)
        {
            return "is not a yarn lock file";
        }

        var versioned = false;
        while (yaml.Next() is var key and not MappingEnd)
        {
            var descriptors = yaml.Text(key);
            var value = yaml.Next();
            if (descriptors is "__metadata")
            {
                if (Metadata(yaml, value) is { } problem)
                {
                    return problem;
                }

                versioned = true;
            }
            else if (!Add(yaml, descriptors, value))
            {
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"is cut short or damaged: the entry at line {key.Start.Line} is incomplete"
                );
            }
        }

        _ = yaml.Next(); // the document's end
        if (yaml.Next() is not StreamEnd)
        {
            return "is damaged: it holds more than one YAML document";
        }

        if (!versioned)
        {
            return "has no __metadata version";
        }

        // Yarn writes an entry for the project's own root, so a file without any workspace has lost entries
        return _workspaces.Count is 0 ? "is cut short or damaged: it has no workspace entry" : null;
    }

    private static string? Metadata(BoundedYaml yaml, ParsingEvent value)
    {
        var version = "";
        if (value is MappingStart)
        {
            while (yaml.Next() is var field and not MappingEnd)
            {
                var label = yaml.Text(field);
                var content = yaml.Next();
                if (label is "version")
                {
                    version = yaml.Text(content);
                }
                else
                {
                    yaml.Skip(content);
                }
            }
        }
        else
        {
            yaml.Skip(value);
        }

        if (
            int.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            && number is >= OldestSupported and <= NewestSupported
        )
        {
            return null;
        }

        if (version.Length is 0)
        {
            return "has no __metadata version";
        }

        var shown = version.Length > 20 ? version[..20] + "…" : version;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"__metadata version {shown} is not supported ({OldestSupported} to {NewestSupported} are)"
        );
    }

    /// <summary>Takes one entry; false when it is not one as Yarn writes it.</summary>
    private bool Add(BoundedYaml yaml, string descriptors, ParsingEvent value)
    {
        if (value is not MappingStart)
        {
            yaml.Skip(value);
            return false;
        }

        var (resolution, version, linkType) = ("", "", "");
        while (yaml.Next() is var field and not MappingEnd)
        {
            var label = yaml.Text(field);
            var content = yaml.Next();
            switch (label)
            {
                case "resolution":
                    resolution = yaml.Text(content);
                    break;
                case "version":
                    version = yaml.Text(content);
                    break;
                case "linkType":
                    linkType = yaml.Text(content);
                    break;
                default:
                    yaml.Skip(content);
                    break;
            }
        }

        // linkType is the last field Yarn writes, so an entry cut short lacks it
        if (linkType is not ("hard" or "soft") || Split(resolution) is not var (name, reference))
        {
            return false;
        }

        if (reference.StartsWith("workspace:", StringComparison.Ordinal))
        {
            var folder = reference["workspace:".Length..];
            _workspaces[folder is "." ? "" : folder] = name;
        }

        var entry = new Entry(resolution, version);
        foreach (var descriptor in descriptors.Split(',', StringSplitOptions.TrimEntries))
        {
            if (Split(descriptor) is not var (ident, range))
            {
                return false;
            }

            _ = _entries.TryAdd(ident + "@" + Canonical(range), entry);
        }

        return true;
    }

    public override NpmLocked? Find(string folder, string key, string declared)
    {
        if (Expected(folder, key, declared.Trim()) is not { } range)
        {
            return null;
        }

        var ident = key;
        for (var patches = 0; patches <= MostPatches; patches++)
        {
            if (_entries.TryGetValue(ident + "@" + Canonical(range), out var entry))
            {
                return Located(entry);
            }

            if (Patched(range) is not var (source, sourceRange))
            {
                break;
            }

            (ident, range) = (source, sourceRange);
        }

        return null;
    }

    /// <summary>Whether a <c>resolutions</c> field replaces this dependency of the workspace at the folder.</summary>
    public bool Redirects(string folder, string key, string declared) =>
        Replacement(folder, key, declared.Trim()) is not null;

    /// <summary>
    /// What to say about the workspace's <c>catalog:</c> dependencies that <c>.yarnrc.yml</c> does not define, or null.
    /// </summary>
    public string? CatalogNote(string folder, IEnumerable<(string Key, string Spec)> dependencies)
    {
        var missing = dependencies
            .Where(dependency =>
                (Replacement(folder, dependency.Key, dependency.Spec.Trim()) ?? dependency.Spec.Trim()).StartsWith(
                    "catalog:",
                    StringComparison.Ordinal
                ) && Expected(folder, dependency.Key, dependency.Spec.Trim()) is null
            )
            .Select(dependency => dependency.Key)
            .ToArray();
        if (missing.Length is 0)
        {
            return null;
        }

        var configuration = Beside(".yarnrc.yml");
        if (_catalogProblem is not null)
        {
            return configuration + " " + _catalogProblem + "; catalog: ranges have no version in use";
        }

        var named = string.Join(", ", missing.Take(5)) + (missing.Length > 5 ? ", …" : "");
        return configuration + " defines no catalog range for " + named + "; no version in use is shown for them";
    }

    /// <summary>The range Yarn looks the dependency up with, or null when it cannot be told.</summary>
    private string? Expected(string folder, string key, string declared)
    {
        var range = Replacement(folder, key, declared) ?? declared;
        if (!range.StartsWith("catalog:", StringComparison.Ordinal))
        {
            return range;
        }

        return Catalogs().GetValueOrDefault(range["catalog:".Length..])?.GetValueOrDefault(key);
    }

    /// <summary>
    /// The reference of the first <c>resolutions</c> field that applies, by Yarn's rules: the name is the
    /// dependency's, its range (when given) is the declared one, and <c>from/</c> (when given) is the workspace itself,
    /// by name and, when given, <c>workspace:folder</c>. A field for the dependency of another package is not one for a
    /// direct dependency.
    /// </summary>
    private string? Replacement(string folder, string key, string declared)
    {
        foreach (var resolution in _resolutions ??= ReadResolutions())
        {
            if (
                resolution.From is { } from
                && (
                    !_workspaces.TryGetValue(folder, out var name)
                    || from != name
                    || resolution.FromRange is { } at
                        && Canonical(at) != "workspace:" + (folder.Length is 0 ? "." : folder)
                )
            )
            {
                continue;
            }

            if (
                resolution.Name == key
                && (resolution.Range is null || Canonical(resolution.Range) == Canonical(declared))
            )
            {
                return resolution.Reference;
            }
        }

        return null;
    }

    /// <summary>The <c>resolutions</c> of the root package.json, in its order. Glob patterns are not Yarn's.</summary>
    private List<Resolution> ReadResolutions()
    {
        List<Resolution> resolutions = [];
        var path = Beside("package.json");
        if (!_repository.Files.Contains(path))
        {
            return resolutions;
        }

        try
        {
            using var document = JsonDocument.Parse(_repository.Read(path));
            if (
                document.RootElement.ValueKind is not JsonValueKind.Object
                || !document.RootElement.TryGetProperty("resolutions", out var fields)
                || fields.ValueKind is not JsonValueKind.Object
            )
            {
                return resolutions;
            }

            foreach (var field in fields.EnumerateObject())
            {
                var match = Pattern().Match(field.Name);
                if (
                    field.Value.ValueKind is not JsonValueKind.String
                    || !match.Success
                    || field.Name.StartsWith('*', StringComparison.Ordinal)
                )
                {
                    continue;
                }

                var nested = match.Groups["name"].Success;
                var from = nested ? match.Groups["first"].Value : null;
                var fromRange = nested ? Value(match, "firstRange") : null;
                resolutions.Add(
                    new(
                        from,
                        fromRange,
                        match.Groups[nested ? "name" : "first"].Value,
                        Value(match, nested ? "range" : "firstRange"),
                        field.Value.GetString()!
                    )
                );
            }
        }
        catch (JsonException)
        {
            // the manifest's own note says it is not valid JSON
        }

        return resolutions;

        static string? Value(Match match, string group) =>
            match.Groups[group].Success ? match.Groups[group].Value : null;
    }

    private Dictionary<string, Dictionary<string, string>> Catalogs()
    {
        if (_catalogs is not null)
        {
            return _catalogs;
        }

        _catalogs = new(StringComparer.Ordinal);
        var path = Beside(".yarnrc.yml");
        if (!_repository.Files.Contains(path))
        {
            return _catalogs;
        }

        using var reader = new StringReader(_repository.Read(path));
        _catalogProblem = BoundedYaml.Read(reader, "harness does not follow", LoadCatalogs);
        if (_catalogProblem is not null)
        {
            _catalogs.Clear();
        }

        return _catalogs;
    }

    private string? LoadCatalogs(BoundedYaml yaml)
    {
        _ = yaml.Next(); // the stream's start
        if (yaml.Next() is not DocumentStart || yaml.Next() is not MappingStart)
        {
            return null;
        }

        while (yaml.Next() is var key and not MappingEnd)
        {
            var name = yaml.Text(key);
            var value = yaml.Next();
            if (name is "catalog")
            {
                Catalog(yaml, "", value);
            }
            else if (name is "catalogs" && value is MappingStart)
            {
                while (yaml.Next() is var catalog and not MappingEnd)
                {
                    Catalog(yaml, yaml.Text(catalog), yaml.Next());
                }
            }
            else
            {
                yaml.Skip(value);
            }
        }

        return null;
    }

    private void Catalog(BoundedYaml yaml, string catalog, ParsingEvent value)
    {
        if (value is not MappingStart)
        {
            yaml.Skip(value);
            return;
        }

        var ranges = _catalogs![catalog] = new(StringComparer.Ordinal);
        while (yaml.Next() is var key and not MappingEnd)
        {
            var name = yaml.Text(key);
            if (yaml.Text(yaml.Next()) is { Length: > 0 } range)
            {
                ranges[name] = range;
            }
        }
    }

    /// <summary>What an entry installs.</summary>
    private static NpmLocked? Located(Entry entry)
    {
        if (Split(entry.Resolution) is not var (name, reference))
        {
            return null;
        }

        for (var patches = 0; patches < MostPatches && Patched(reference) is var (source, patched); patches++)
        {
            (name, reference) = (source, patched);
        }

        if (reference.StartsWith("npm:", StringComparison.Ordinal))
        {
            return IsName(name) && NpmVersion.Parse(entry.Version) is { } version ? new(name, version.Text) : null;
        }

        if (reference.StartsWith("workspace:", StringComparison.Ordinal))
        {
            return Elsewhere(PackageSources.Workspace);
        }

        if (
            new[] { "file:", "link:", "portal:", "exec:" }.Any(protocol =>
                reference.StartsWith(protocol, StringComparison.Ordinal)
            )
        )
        {
            return Elsewhere(PackageSources.File);
        }

        if (
            reference.StartsWith("git", StringComparison.Ordinal)
            || reference.StartsWith("ssh:", StringComparison.Ordinal)
            || reference.Contains("#commit=", StringComparison.Ordinal)
            || reference.Contains(".git#", StringComparison.Ordinal)
            || reference.EndsWith(".git", StringComparison.Ordinal)
        )
        {
            return Elsewhere(PackageSources.Git);
        }

        // another protocol (jsr:, one of a plugin) is not the npm registry: no version is taken from it
        return
            reference.StartsWith("http:", StringComparison.Ordinal)
            || reference.StartsWith("https:", StringComparison.Ordinal)
            ? Elsewhere(PackageSources.Url)
            : null;
    }

    private static NpmLocked Elsewhere(string source) => new("", "", Source: source);

    /// <summary>What a <c>patch:</c> range or reference patches, or null for another protocol.</summary>
    private static (string Name, string Range)? Patched(string range)
    {
        if (!range.StartsWith("patch:", StringComparison.Ordinal))
        {
            return null;
        }

        // the patched descriptor or locator is percent-encoded up to the '#' before the patch files
        var end = range.IndexOf('#', StringComparison.Ordinal);
        return end < 0 ? null : Split(Uri.UnescapeDataString(range["patch:".Length..end]));
    }

    /// <summary><c>name@range</c> in its parts, or null.</summary>
    private static (string Name, string Range)? Split(string text)
    {
        var at = text.Length > 1 ? text.IndexOf('@', 1, StringComparison.Ordinal) : -1;
        return at < 0 || at == text.Length - 1 ? null : (text[..at], text[(at + 1)..]);
    }

    /// <summary>
    /// One spelling of a range, so that a declared one matches a key's: without <c>::</c> bindings, decoded, and with
    /// the <c>npm:</c> protocol a plain version range or tag may lack.
    /// </summary>
    private static string Canonical(string range)
    {
        var bound = range.IndexOf("::", StringComparison.Ordinal);
        var text = bound < 0 ? range : range[..bound];
        if (text.Contains('%', StringComparison.Ordinal))
        {
            text = Uri.UnescapeDataString(text);
        }

        return
            text.Contains(':', StringComparison.Ordinal)
            || text.Contains('/', StringComparison.Ordinal)
            || text.StartsWith('.', StringComparison.Ordinal)
            ? text
            : "npm:" + text;
    }

    private string Beside(string file) => Directory.Length is 0 ? file : Directory + "/" + file;

    /// <summary>Yarn's grammar of a <c>resolutions</c> key: <c>[name[@range]/]name[@range]</c>.</summary>
    [GeneratedRegex(
        @"^(?<first>(?:@[^/@]+/)?[^/@]+)(?:@(?<firstRange>[^/]+))?(?:/(?<name>(?:@[^/@]+/)?[^/@]+)(?:@(?<range>[^/]+))?)?$",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex Pattern();
}
