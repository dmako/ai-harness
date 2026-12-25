using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Finds what a chart can be rendered with from the files beside it: its defaults, <c>values-dev.yaml</c>, and folders of
/// value files. Any other folder with YAML can lie there too (rules a template reads, manifests, workflows), so the files
/// of a folder have to look like values of this chart.
/// </summary>
internal sealed partial class HelmEnvironments
{
    public const string Default = "default";

    /// <summary>How many a chart may have; a repository with more is not made of environments.</summary>
    private const int Most = 200;

    private static readonly HashSet<string> OwnFolders = new(
        ["templates", "charts", "crds"],
        StringComparer.OrdinalIgnoreCase
    );

    /// <summary>Names of files that say of themselves to be only a part.</summary>
    private static readonly HashSet<string> LayerNames = new(
        ["base", "common", "shared", "default", "defaults", "layer", "overlay", "override", "overrides"],
        StringComparer.OrdinalIgnoreCase
    );

    private readonly AnalysisRepository _repository;
    private readonly HelmBudget _budget;
    private readonly string _prefix;

    private HelmEnvironments(AnalysisRepository repository, string chart, HelmBudget budget)
    {
        _repository = repository;
        _budget = budget;
        _prefix = chart.Length is 0 ? "" : chart + "/";
    }

    /// <summary>The defaults, then files, folders and layers, each by name.</summary>
    public static IReadOnlyList<HelmEnvironment> Find(
        AnalysisRepository repository,
        HelmChartInfo chart,
        HelmBudget budget
    )
    {
        HelmEnvironment defaults = new(Default, Default, HelmEnvironmentKinds.Defaults);
        return chart.Library || chart.Error is not null
            ? [defaults]
            : [defaults, .. new HelmEnvironments(repository, chart.Path, budget).Beside(chart).Take(Most)];
    }

    /// <param name="Keys">The keys of its files, and the keys under those as <c>key.inner</c>.</param>
    private sealed record Folder(string Name, List<string> Files, HashSet<string> Keys);

    private IEnumerable<HelmEnvironment> Beside(HelmChartInfo chart)
    {
        List<string> beside =
        [
            .. _repository
                .Files.Where(file => file.StartsWith(_prefix, StringComparison.Ordinal))
                .Select(file => file[_prefix.Length..])
                .Order(StringComparer.Ordinal),
        ];
        foreach (var file in beside)
        {
            if (ValueFile().Match(file) is { Success: true } match)
            {
                yield return new(file, match.Groups[1].Value, HelmEnvironmentKinds.File)
                {
                    ValueFiles = [_prefix + file],
                };
            }
        }

        var folders = Folders(chart, beside);
        var whole = folders.Where(folder => !IsLayer(folder)).ToList();
        List<HelmEnvironment> layers = [];
        foreach (var folder in folders)
        {
            var under = IsLayer(folder) ? Under(folder, whole) : null;
            if (under is null)
            {
                yield return new(folder.Name + "/", folder.Name, HelmEnvironmentKinds.Folder)
                {
                    ValueFiles = folder.Files,
                };
                continue;
            }

            layers.Add(
                new(folder.Name + "/", folder.Name, HelmEnvironmentKinds.Layer)
                {
                    ValueFiles = [.. under.Files, .. folder.Files],
                    Over = under.Name + "/",
                }
            );
        }

        foreach (var layer in layers)
        {
            yield return layer;
        }
    }

    private static bool IsLayer(Folder folder) =>
        folder.Files.TrueForAll(file => LayerNames.Contains(Path.GetFileNameWithoutExtension(file)));

    /// <summary>The folder a layer changes most of: the one that has most of its keys, and at least half of them.</summary>
    private static Folder? Under(Folder layer, List<Folder> whole) =>
        whole
            .Select(folder => (Folder: folder, Shared: layer.Keys.Count(folder.Keys.Contains)))
            .Where(one => one.Shared > 0 && one.Shared * 2 >= layer.Keys.Count)
            .OrderByDescending(one => one.Shared)
            .Select(one => one.Folder)
            .FirstOrDefault();

    private List<Folder> Folders(HelmChartInfo chart, List<string> beside)
    {
        var candidates = beside
            .Select(file => file.Split('/'))
            .Where(parts => parts.Length is 2 && parts[0] is not ['.', ..] && !OwnFolders.Contains(parts[0]))
            .GroupBy(parts => parts[0], parts => parts[1], StringComparer.Ordinal)
            .Where(group => !group.Contains("Chart.yaml") && !group.Contains("kustomization.yaml"))
            .Select(group => (Name: group.Key, Files: group.Where(IsYaml).ToList()))
            .Where(folder => folder.Files.Count > 0)
            .Take(Most)
            .ToList();
        if (candidates.Count is 0)
        {
            return [];
        }

        List<Folder> folders = [];
        try
        {
            var (known, read) = Asked(chart, beside);
            foreach (var (name, files) in candidates.Where(one => !read.Contains(one.Name)))
            {
                List<string> paths = [.. files.Select(file => $"{_prefix}{name}/{file}")];
                if (Keys(paths) is { } keys && keys.Overlaps(known))
                {
                    folders.Add(new(name, paths, keys));
                }
            }
        }
        catch (HelmException)
        {
            // over a limit: what was found so far
        }

        return folders;
    }

    private static bool IsYaml(string file) =>
        file.EndsWith(".yaml", StringComparison.Ordinal) || file.EndsWith(".yml", StringComparison.Ordinal);

    /// <summary>
    /// The top-level values the chart knows (its defaults, what its templates read, its dependencies), and the folders
    /// its templates read as files.
    /// </summary>
    private (HashSet<string> Known, HashSet<string> Read) Asked(HelmChartInfo chart, List<string> beside)
    {
        HashSet<string> known = new(["global"], StringComparer.Ordinal);
        HashSet<string> read = new(StringComparer.Ordinal);
        known.UnionWith(chart.Dependencies.Select(one => one.Alias ?? one.Name));
        known.UnionWith(Values(_prefix + "values.yaml")?.Keys ?? Enumerable.Empty<string>());
        foreach (var file in beside.Where(one => one.StartsWith("templates/", StringComparison.Ordinal)))
        {
            var text = GoText.Decode(Bytes(_prefix + file) ?? []);
            known.UnionWith(Value().Matches(text).Select(match => match.Groups[1].Value + match.Groups[2].Value));
            if (text.Contains(".Files", StringComparison.Ordinal))
            {
                read.UnionWith(FilePath().Matches(text).Select(match => match.Groups[1].Value));
            }
        }

        return (known, read);
    }

    /// <summary>The keys of a folder's files; null when one of them is no value file.</summary>
    private HashSet<string>? Keys(List<string> files)
    {
        HashSet<string> keys = new(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (Values(file) is not { } table)
            {
                // a mistake in a value file must not hide its environment: rendering it says what is wrong
                continue;
            }

            if (table.GetValueOrDefault("apiVersion") is string && table.GetValueOrDefault("kind") is string)
            {
                return null;
            }

            foreach (var (key, value) in table)
            {
                keys.Add(key);
                keys.UnionWith((value as Table)?.Keys.Select(inner => $"{key}.{inner}") ?? []);
            }
        }

        return keys;
    }

    private Table? Values(string file)
    {
        try
        {
            return Bytes(file) is { } content ? HelmYamlReader.Table(content, _budget) : null;
        }
        catch (HelmException error) when (error.Kind is not HelmFailureKinds.Limit)
        {
            return null;
        }
    }

    private byte[]? Bytes(string file)
    {
        _budget.File();
        try
        {
            var bytes = _repository.ReadBytes(file, "", _budget.Limits.FileBytes);
            _budget.Bytes(bytes.Length);
            return bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes;
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\Avalues[-.]([^/]+)\.ya?ml\z", RegexOptions.CultureInvariant)]
    private static partial Regex ValueFile();

    /// <summary><c>.Values.name</c>, or <c>index .Values "name"</c> for a name with a dash.</summary>
    [GeneratedRegex("""\.Values(?:\.([A-Za-z_][A-Za-z0-9_]*)|[ \t]+"([^"\r\n]+)")""", RegexOptions.CultureInvariant)]
    private static partial Regex Value();

    [GeneratedRegex("""["`]([^"`/\r\n]+)/""", RegexOptions.CultureInvariant)]
    private static partial Regex FilePath();
}
