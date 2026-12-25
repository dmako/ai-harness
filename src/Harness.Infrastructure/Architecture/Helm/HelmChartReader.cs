using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Finds the charts of a repository and loads one into memory, only through <see cref="AnalysisRepository"/>: a file
/// Git ignores, <c>.git</c> and <c>.harness</c> are never opened, and a link out of the chart is not followed.
/// </summary>
internal sealed class HelmChartReader(AnalysisRepository repository, HelmBudget budget)
{
    private const string ChartFile = "Chart.yaml";
    private const string Subfolder = "charts/";

    /// <summary>Charts within charts, as Helm.</summary>
    private const int MaxDepth = 30;

    /// <summary>What was left out of the chart, and why.</summary>
    public List<string> Notes { get; } = [];

    /// <summary>Templates and dependencies that are there and cannot be loaded; the chart is loaded without them.</summary>
    public List<HelmFailure> Failures { get; } = [];

    /// <summary>The repository's charts in path order; not those in another chart's <c>charts/</c>.</summary>
    public static IReadOnlyList<HelmChartInfo> Find(
        AnalysisRepository repository,
        HelmLimits limits,
        CancellationToken token
    )
    {
        var folders = repository
            .Files.Where(file => file is ChartFile || file.EndsWith("/" + ChartFile, StringComparison.Ordinal))
            .Select(file => file[..^ChartFile.Length].TrimEnd('/'))
            .ToHashSet(StringComparer.Ordinal);
        return
        [
            .. folders
                .Where(folder => !Subchart(folder, folders))
                .Order(StringComparer.Ordinal)
                .Select(folder => new HelmChartReader(repository, new(limits, token)).Describe(folder)),
        ];
    }

    /// <summary>Whether a folder lies in the <c>charts/</c> of one of the others.</summary>
    private static bool Subchart(string folder, HashSet<string> folders)
    {
        var path = $"/{folder}";
        for (
            var at = path.IndexOf("/" + Subfolder, StringComparison.Ordinal);
            at >= 0;
            at = path.IndexOf("/" + Subfolder, at + 1, StringComparison.Ordinal)
        )
        {
            if (folders.Contains(path[..at].TrimStart('/')))
            {
                return true;
            }
        }

        return false;
    }

    private HelmChartInfo Describe(string folder)
    {
        try
        {
            // only what says which charts are there: a chart at the repository's root covers all its files
            var chart = Load(
                folder,
                path =>
                    path is ChartFile or "requirements.yaml"
                    || (
                        path.StartsWith(Subfolder, StringComparison.Ordinal)
                        && (
                            path.EndsWith("/" + ChartFile, StringComparison.Ordinal)
                            || path.EndsWith(".tgz", StringComparison.Ordinal)
                        )
                    )
            );
            return new(folder, chart.Name, chart.Version)
            {
                AppVersion = Text(chart.Metadata, "appVersion"),
                Description = Text(chart.Metadata, "description"),
                Library = chart.Library,
                Dependencies = [.. chart.Declared.Select(declared => declared.Stand(chart.Subcharts, ""))],
                Error = Failures is [var failure, ..] ? $"{failure.File}: {failure.Reason}" : null,
            };
        }
        catch (HelmException error)
        {
            var name = folder[(folder.AsSpan().LastIndexOf('/') + 1)..];
            return new(folder, name, "")
            {
                Error = error.File.Length > 0 ? $"{error.File}: {error.Message}" : error.Message,
            };
        }
    }

    /// <summary>Loads a chart with its subcharts; throws <see cref="HelmException"/> when Helm could not either.</summary>
    public HelmChart Load(string folder, Func<string, bool>? wanted = null)
    {
        var prefix = folder.Length is 0 ? "" : folder + "/";
        var ignore = About(".helmignore", () => new HelmIgnore(Ignore(prefix, folder)));
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        foreach (var file in repository.Files)
        {
            if (!file.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var path = file[prefix.Length..];
            if (wanted?.Invoke(path) is not false && !ignore.Ignores(path) && Bytes(file, path, folder) is { } bytes)
            {
                files[path] = bytes;
            }
        }

        return Assemble(files, "", 0);
    }

    private byte[]? Ignore(string prefix, string folder) =>
        repository.Files.Contains(prefix + ".helmignore") ? Bytes(prefix + ".helmignore", ".helmignore", folder) : null;

    private byte[]? Bytes(string file, string path, string folder)
    {
        budget.File();
        try
        {
            var bytes = repository.ReadBytes(file, folder, budget.Limits.FileBytes);
            budget.Bytes(bytes.Length);
            return bytes is [0xEF, 0xBB, 0xBF, ..] ? bytes[3..] : bytes;
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            // a listed file that is gone, a linked folder, a link that leads out, a file over the limit
            if (path.StartsWith("templates/", StringComparison.Ordinal))
            {
                Failures.Add(new(path, HelmFailureKinds.Unknown, Reason(error)));
            }
            else
            {
                Notes.Add($"{path} is left out: {Reason(error)}");
            }

            return null;
        }
    }

    /// <summary>An operating system's message names the full path; the reader's own messages do not.</summary>
    private static string Reason(Exception error) =>
        error switch
        {
            InvalidDataException => error.Message,
            FileNotFoundException or DirectoryNotFoundException => "the file is not there",
            UnauthorizedAccessException => "it is a folder, or it may not be read",
            _ => "it cannot be read",
        };

    /// <summary>A packed chart that is supplied beside the repository.</summary>
    public HelmChart Unpack(byte[] archive)
    {
        budget.Bytes(archive.Length);
        return Assemble(HelmArchive.Unpack(archive, budget), "", 1) with { Supplied = true };
    }

    /// <summary>What a chart's own Chart.yaml declares, without loading the rest of it.</summary>
    public IReadOnlyList<HelmDeclared> Declared(string folder) =>
        Load(folder, path => path is ChartFile or "requirements.yaml").Declared;

    /// <summary>The versions a chart's lock file names, by dependency name; none without a readable one.</summary>
    public ILookup<string, string> Locked(string folder)
    {
        var prefix = folder.Length is 0 ? "" : folder + "/";
        foreach (var name in new string[] { "Chart.lock", "requirements.lock" })
        {
            if (!repository.Files.Contains(prefix + name) || Bytes(prefix + name, name, folder) is not { } content)
            {
                continue;
            }

            var locked = About(name, () => HelmYamlReader.Table(content, budget)).GetValueOrDefault("dependencies");
            return (locked as List<object?> ?? [])
                .OfType<Dictionary<string, object?>>()
                .ToLookup(entry => Text(entry, "name"), entry => Text(entry, "version"), StringComparer.Ordinal);
        }

        return Array.Empty<string>().ToLookup(name => name, StringComparer.Ordinal);
    }

    private HelmChart Assemble(Dictionary<string, byte[]> files, string place, int depth)
    {
        if (depth > MaxDepth)
        {
            throw HelmException.Limit($"charts are nested more than {MaxDepth} deep");
        }

        var metadata = About(place + ChartFile, () => Metadata(files));
        var (name, version) = (Text(metadata, "name"), Text(metadata, "version"));
        if (name.Length is 0 || !HelmVersionRange.IsVersion(version))
        {
            var error = HelmException.Chart(
                name.Length is 0 ? "the chart has no name" : "the chart has no valid version (such as 1.2.3)"
            );
            error.File = place + ChartFile;
            throw error;
        }

        var defaults = files.TryGetValue("values.yaml", out var values)
            ? About(place + "values.yaml", () => HelmYamlReader.Table(values, budget))
            : new(StringComparer.Ordinal);
        SortedDictionary<string, byte[]> templates = new(StringComparer.Ordinal);
        SortedDictionary<string, byte[]> others = new(StringComparer.Ordinal);
        SortedDictionary<string, Dictionary<string, byte[]>> nested = new(StringComparer.Ordinal);
        foreach (var (path, content) in files)
        {
            if (path.StartsWith("templates/", StringComparison.Ordinal))
            {
                templates.Add(path, content);
            }
            else if (path.StartsWith(Subfolder, StringComparison.Ordinal))
            {
                var inner = path[Subfolder.Length..];
                var end = inner.IndexOf('/', StringComparison.Ordinal);
                var folder = end < 0 ? inner : inner[..end];
                if (!nested.TryGetValue(folder, out var entries))
                {
                    entries = new(StringComparer.Ordinal);
                    nested.Add(folder, entries);
                }

                entries[end < 0 ? "" : inner[(end + 1)..]] = content;
            }
            else if (path is not (ChartFile or "Chart.lock" or "values.yaml" or "values.schema.json"))
            {
                others.Add(path, content);
            }
        }

        return new()
        {
            Name = name,
            Version = version,
            Metadata = metadata,
            Defaults = defaults,
            Declared = [.. Declared(metadata)],
            Templates = templates,
            Files = others,
            Subcharts = [.. nested.Select(entry => Nested(entry.Key, entry.Value, place, depth)).OfType<HelmChart>()],
        };
    }

    /// <summary>A subchart in a folder or packed; null for what is no chart, and for one that does not load.</summary>
    private HelmChart? Nested(string name, Dictionary<string, byte[]> files, string place, int depth)
    {
        var packed = files.TryGetValue("", out var archive);
        if (name[0] is '_' or '.' || (packed && !name.EndsWith(".tgz", StringComparison.Ordinal)))
        {
            return null;
        }

        var inside = $"{place}{Subfolder}{name}";
        try
        {
            return Assemble(packed ? HelmArchive.Unpack(archive!, budget) : files, inside + "/", depth + 1);
        }
        catch (HelmException error) when (error.Kind is not HelmFailureKinds.Limit)
        {
            Failures.Add(new(error.File.Length > 0 ? error.File : inside, error.Kind, error.Message));
            return null;
        }
    }

    private Dictionary<string, object?> Metadata(Dictionary<string, byte[]> files)
    {
        if (!files.TryGetValue(ChartFile, out var content))
        {
            throw HelmException.Chart("the chart has no Chart.yaml");
        }

        var metadata = HelmYamlReader.Table(content, budget);
        // Helm 2 kept the dependencies in a file of their own
        if (files.TryGetValue("requirements.yaml", out var requirements))
        {
            foreach (var (key, value) in HelmYamlReader.Table(requirements, budget))
            {
                metadata[key] = value;
            }
        }

        return metadata;
    }

    private static IEnumerable<HelmDeclared> Declared(Dictionary<string, object?> metadata)
    {
        foreach (var item in (metadata.GetValueOrDefault("dependencies") as List<object?>) ?? [])
        {
            if (item is not Dictionary<string, object?> table)
            {
                continue;
            }

            var source = HelmSource.Parse(Text(table, "repository"));
            yield return new(
                new(Text(table, "name"), Text(table, "version"), source.Shown)
                {
                    Host = source.Host,
                    Alias = Text(table, "alias") is { Length: > 0 } alias ? alias : null,
                    Condition = Text(table, "condition") is { Length: > 0 } condition ? condition : null,
                    Tags = [.. (table.GetValueOrDefault("tags") as List<object?> ?? []).Select(Text)],
                },
                source,
                [
                    .. (table.GetValueOrDefault("import-values") as List<object?> ?? [])
                        .Select(Import)
                        .OfType<HelmImport>(),
                ]
            );
        }
    }

    private static HelmImport? Import(object? value) =>
        value switch
        {
            string name => new("exports." + name, ""),
            Dictionary<string, object?> table => new(
                Text(table, "child"),
                Text(table, "parent") is "." ? "" : Text(table, "parent")
            ),
            _ => null,
        };

    private static string Text(Dictionary<string, object?> table, string key) => Text(table.GetValueOrDefault(key));

    private static string Text(object? value) =>
        value switch
        {
            string text => text,
            double number => HelmYamlReader.Number(number),
            bool flag => flag ? "true" : "false",
            _ => "",
        };

    /// <summary>Names the file an error is about.</summary>
    internal static T About<T>(string file, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (HelmException error)
        {
            error.File = error.File.Length > 0 ? error.File : file;
            throw;
        }
    }
}
