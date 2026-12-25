using System.Globalization;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Harness.Infrastructure.Architecture.Kubernetes;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Argo;

/// <summary>
/// The files that Argo CD would take from a folder of this repository: those of the folder itself, those a kustomization
/// lists, or a chart, which is rendered and not listed here.
/// </summary>
/// <param name="Kind">One of <see cref="ArgoFolderKinds"/>.</param>
internal sealed record ArgoFolder(string Path, string Kind)
{
    /// <summary>Kustomizations within kustomizations.</summary>
    private const int MostDepth = 20;

    /// <summary>What a kustomization can do to the files it lists, and harness does not.</summary>
    private static readonly string[] Changes =
    [
        "namespace",
        "namePrefix",
        "nameSuffix",
        "labels",
        "commonLabels",
        "commonAnnotations",
        "images",
        "replicas",
        "patches",
        "patchesStrategicMerge",
        "patchesJson6902",
        "replacements",
        "vars",
        "configMapGenerator",
        "secretGenerator",
        "generators",
        "transformers",
        "helmCharts",
        "helmChartInflationGenerator",
    ];

    public IReadOnlyList<string> Files { get; init; } = [];

    /// <summary>What harness does not do with it.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>
    /// A path from the repository's root, or null when it leaves the repository. A file name that a link leads out of it
    /// is refused later, when the file is read.
    /// </summary>
    /// <param name="folder">Where a relative one starts; empty for the root.</param>
    public static string? Combine(string folder, string path)
    {
        if (path is ['/', ..] || path.AsSpan().ContainsAny('\\', ':'))
        {
            return null;
        }

        List<string> parts = [.. folder.Split('/', StringSplitOptions.RemoveEmptyEntries)];
        foreach (var part in path.Split('/'))
        {
            switch (part)
            {
                case "" or ".":
                    break;
                case "..":
                    if (parts.Count is 0)
                    {
                        return null;
                    }

                    parts.RemoveAt(parts.Count - 1);
                    break;
                default:
                    parts.Add(part);
                    break;
            }
        }

        return string.Join('/', parts);
    }

    /// <summary>Whether the repository has files below a folder; its root always counts.</summary>
    public static bool Exists(AnalysisRepository repository, string path) =>
        path.Length is 0 || repository.Files.Any(file => file.StartsWith(path + "/", StringComparison.Ordinal));

    /// <param name="source">The application's source, for how it reads the folder.</param>
    public static ArgoFolder Read(AnalysisRepository repository, string path, Table source, HelmBudget budget)
    {
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        if (source.Map("directory") is null)
        {
            if (files.Contains(Inside(path, "Chart.yaml")))
            {
                return new(path, ArgoFolderKinds.Chart);
            }

            if (Kustomization(files, path) is not null)
            {
                List<string> found = [];
                SortedSet<string> notes = new(StringComparer.Ordinal);
                Kustomize(repository, files, path, found, notes, [], budget);
                return new(path, ArgoFolderKinds.Kustomize)
                {
                    Files = [.. found.Distinct(StringComparer.Ordinal)],
                    Notes = [.. notes],
                };
            }
        }

        return Directory(repository, path, source.Map("directory"), budget);
    }

    private static string Inside(string folder, string file) => folder.Length > 0 ? $"{folder}/{file}" : file;

    private static ArgoFolder Directory(AnalysisRepository repository, string path, Table? options, HelmBudget budget)
    {
        var prefix = path.Length > 0 ? path + "/" : "";
        var recurse = options.At("recurse") is true;
        var (include, exclude) = (Glob(options.Text("include"), budget), Glob(options.Text("exclude"), budget));
        List<string> found = [];
        var (other, deeper) = (false, 0);
        foreach (var file in repository.Files.Where(file => file.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var inside = file[prefix.Length..];
            var yaml =
                inside.EndsWith(".yaml", StringComparison.Ordinal) || inside.EndsWith(".yml", StringComparison.Ordinal);
            if (!recurse && inside.Contains('/', StringComparison.Ordinal))
            {
                deeper += yaml ? 1 : 0;
                continue;
            }

            if (include?.IsMatch(inside) is false || exclude?.IsMatch(inside) is true)
            {
                continue;
            }

            other |= inside.EndsWith(".jsonnet", StringComparison.Ordinal);
            if (yaml)
            {
                found.Add(file);
            }
        }

        List<string> notes = [];
        if (other)
        {
            notes.Add("harness does not evaluate the .jsonnet files of the folder");
        }

        if (found.Count is 0 && deeper > 0)
        {
            notes.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"the YAML files are in folders below it ({deeper}), and without directory.recurse Argo CD does not read those"
                )
            );
        }

        return new(path, ArgoFolderKinds.Manifests) { Files = [.. found.Order(StringComparer.Ordinal)], Notes = notes };
    }

    /// <summary>Argo CD's patterns do not stop at a slash.</summary>
    private static Regex? Glob(string pattern, HelmBudget budget)
    {
        if (pattern.Length is 0)
        {
            return null;
        }

        try
        {
            return HelmGlob.Compile(pattern.Replace("*", "**", StringComparison.Ordinal), budget);
        }
        catch (HelmException)
        {
            return null;
        }
    }

    private static string? Kustomization(HashSet<string> files, string folder) =>
        new string[] { "kustomization.yaml", "kustomization.yml", "Kustomization" }
            .Select(name => Inside(folder, name))
            .FirstOrDefault(files.Contains);

    private static void Kustomize(
        AnalysisRepository repository,
        HashSet<string> files,
        string folder,
        List<string> found,
        SortedSet<string> notes,
        HashSet<string> seen,
        HelmBudget budget
    )
    {
        if (seen.Count >= MostDepth * MostDepth || !seen.Add(folder) || Kustomization(files, folder) is not { } name)
        {
            return;
        }

        Table table;
        try
        {
            table = HelmYamlReader.Table(repository.ReadBytes(name, "", budget.Limits.FileBytes), budget);
        }
        catch (Exception error)
            when (error
                    is HelmException
                        or IOException
                        or InvalidDataException
                        or UnauthorizedAccessException
                        or ArgumentException
            )
        {
            notes.Add($"harness cannot read {name}");
            return;
        }

        var changes = Changes.Where(key => table.At(key) is not null).ToArray();
        if (changes.Length > 0)
        {
            notes.Add($"harness shows the files that {name} lists, without applying its {string.Join(", ", changes)}");
        }

        foreach (
            var entry in table
                .List("resources")
                .Concat(table.List("bases"))
                .Concat(table.List("components"))
                .OfType<string>()
        )
        {
            var path = Combine(folder, entry);
            if (path is not null && files.Contains(path))
            {
                found.Add(path);
            }
            else if (path is not null && Kustomization(files, path) is not null)
            {
                Kustomize(repository, files, path, found, notes, seen, budget);
            }
            else
            {
                notes.Add(
                    $"{name} lists {HelmSource.Strip(KubernetesFields.Clip(entry))}, which is not in this repository"
                );
            }
        }
    }
}
