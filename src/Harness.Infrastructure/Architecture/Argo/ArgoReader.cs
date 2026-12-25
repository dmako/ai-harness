using System.Globalization;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Kubernetes;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Argo;

/// <summary>
/// An application as it may be answered, beside the document it was read from. The document can hold secret values and
/// logins: it is not kept longer than the request that reads it.
/// </summary>
internal sealed record ArgoDeclared(ArgoApplication View, Table Document)
{
    /// <summary>The document of each source, in the order of <see cref="ArgoApplication.Sources"/>.</summary>
    public required IReadOnlyList<Table> Sources { get; init; }

    public bool Set => View.Kind is ArgoReader.SetKind;

    public override string ToString() => $"ArgoDeclared {{ {View.File} {View.Name} }}";
}

/// <summary>
/// Reads the <c>Application</c> and <c>ApplicationSet</c> documents of a repository, and tells of each source whether it
/// is a folder of this repository, a chart of a registry, or something harness only names. It sends no request.
/// </summary>
internal sealed class ArgoReader
{
    public const string SetKind = "ApplicationSet";
    private const string Wave = "argocd.argoproj.io/sync-wave";

    private readonly AnalysisRepository _repository;
    private readonly HelmBudget _budget;
    private readonly IReadOnlyList<string> _remotes;

    private ArgoReader(AnalysisRepository repository, HelmBudget budget)
    {
        (_repository, _budget) = (repository, budget);
        _remotes = RepositoryAddress.Remotes(repository.Root);
    }

    /// <summary>The applications in the order Argo CD syncs them: by wave, then by name.</summary>
    public static IReadOnlyList<ArgoDeclared> Read(AnalysisRepository repository, HelmBudget budget)
    {
        if (repository.Manifests.Applications.Count is 0)
        {
            return [];
        }

        var reader = new ArgoReader(repository, budget);
        var all = repository
            .Manifests.Applications.SelectMany(reader.File)
            .OrderBy(one => one.View.Wave)
            .ThenBy(one => one.View.Name, StringComparer.Ordinal)
            .ThenBy(one => one.View.File, StringComparer.Ordinal)
            .ToList();
        return reader.Deploys(Named(all));
    }

    private IEnumerable<ArgoDeclared> File(string file)
    {
        List<ArgoDeclared> found = [];
        foreach (var document in Documents(_repository, file, _budget).Where(ManifestIndex.IsApplication))
        {
            try
            {
                if (HelmYamlReader.Read(document, _budget) is Table table && ArgoSecrets.Is(table))
                {
                    found.Add(Application(file, table));
                }
            }
            catch (HelmException)
            {
                // it is listed as what it says it is, without what cannot be read
                found.Add(
                    new(new("", "Application", "(unreadable)", file), new(StringComparer.Ordinal)) { Sources = [] }
                );
            }
        }

        return found;
    }

    /// <summary>The documents of a file; none for one that may not be read.</summary>
    public static IEnumerable<string> Documents(AnalysisRepository repository, string file, HelmBudget budget)
    {
        try
        {
            budget.File();
            var content = repository.ReadBytes(file, "", budget.Limits.FileBytes);
            budget.Bytes(content.Length);
            return ManifestIndex.Split(ManifestIndex.Text(content));
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>Gives each its id: the name, with the file before it where a name occurs more than once.</summary>
    private static List<ArgoDeclared> Named(List<ArgoDeclared> all)
    {
        var often = all.CountBy(one => one.View.Name, StringComparer.Ordinal)
            .Where(pair => pair.Value > 1)
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> taken = new(StringComparer.Ordinal);
        return all.ConvertAll(one =>
        {
            var plain = often.Contains(one.View.Name) ? $"{one.View.File}#{one.View.Name}" : one.View.Name;
            var id = plain;
            var number = 1;
            while (!taken.Add(id))
            {
                number++;
                id = string.Create(CultureInfo.InvariantCulture, $"{plain}~{number}");
            }

            return one with
            {
                View = one.View with { Id = id },
            };
        });
    }

    /// <summary>Adds which applications another one declares by its folder.</summary>
    private List<ArgoDeclared> Deploys(List<ArgoDeclared> all)
    {
        var byFile = all.ToLookup(one => one.View.File, one => one.View.Id, StringComparer.Ordinal);
        return all.ConvertAll(one =>
            one with
            {
                View = one.View with
                {
                    Deploys =
                    [
                        .. one
                            .View.Sources.Zip(one.Sources)
                            .Where(pair => pair.First is { Kind: ArgoSourceKinds.Local, Path: not null } && !one.Set)
                            .SelectMany(pair =>
                                ArgoFolder.Read(_repository, pair.First.Path!, pair.Second, _budget).Files
                            )
                            .SelectMany(file => byFile[file])
                            .Where(id => id != one.View.Id)
                            .Distinct(StringComparer.Ordinal),
                    ],
                },
            }
        );
    }

    private ArgoDeclared Application(string file, Table document)
    {
        var kind = document.Text("kind").Trim();
        var set = kind is SetKind;
        var spec = set ? document.Map("spec", "template", "spec") : document.Map("spec");
        // several sources win over the single one, as in Argo CD
        List<Table> sources = [.. spec.Maps("sources")];
        if (sources.Count is 0 && spec.Map("source") is { } single)
        {
            sources.Add(single);
        }

        var automated = spec.Map("syncPolicy", "automated");
        var name = document.Text("metadata", "name");
        return new(
            new("", kind, name.Length > 0 ? name : "(unnamed)", file)
            {
                Project = spec.Text("project"),
                Wave = int.TryParse(
                    document.Text("metadata", "annotations", Wave),
                    NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture,
                    out var wave
                )
                    ? wave
                    : 0,
                Cluster = HelmSource.Strip(
                    KubernetesFields.Filled(spec.Text("destination", "name")) ?? spec.Text("destination", "server")
                ),
                Namespace = spec.Text("destination", "namespace"),
                Automated = automated is not null && automated.At("enabled") is not false,
                Prune = automated.At("prune") is true,
                SelfHeal = automated.At("selfHeal") is true,
                Generators = set
                    ? [.. document.Maps("spec", "generators").SelectMany(one => one.Keys).Where(Generator).Distinct()]
                    : [],
                Sources = [.. sources.Select(one => Source(one, set))],
            },
            document
        )
        {
            Sources = sources,
        };
    }

    /// <summary>A generator may have a selector beside it.</summary>
    private static bool Generator(string key) => key is not ("selector" or "template");

    private ArgoSource Source(Table source, bool set)
    {
        var helm = source.Map("helm");
        var (address, chart, path) = (source.Text("repoURL").Trim(), source.Text("chart"), source.Text("path").Trim());
        var revision = source.Text("targetRevision");
        var plain = new ArgoSource(ArgoSourceKinds.External, HelmSource.Strip(address))
        {
            Chart = KubernetesFields.Filled(chart),
            Revision = revision,
            Path = KubernetesFields.Filled(path),
            Ref = KubernetesFields.Filled(source.Text("ref")),
            ValueFiles =
            [
                .. helm.List("valueFiles").OfType<string>().Select(one => HelmSource.Strip(KubernetesFields.Clip(one))),
            ],
            Inline =
                helm.At("valuesObject") is Table { Count: > 0 }
                || helm.At("values") is string { Length: > 0 }
                || helm.List("parameters").Count > 0,
        };
        if (set && $"{address} {chart} {path} {revision}".Contains("{{", StringComparison.Ordinal))
        {
            return plain with
            {
                Kind = chart.Length > 0 ? ArgoSourceKinds.Chart : ArgoSourceKinds.External,
                Note = "its generators fill in what is in {{ }}",
            };
        }

        if (chart.Length > 0)
        {
            return plain with { Kind = ArgoSourceKinds.Chart };
        }

        var here = Here(address);
        if (path.Length is 0 && plain.Ref is not null)
        {
            return plain with { Kind = ArgoSourceKinds.Values, Assumed = !here };
        }

        if (source.Map("plugin") is not null)
        {
            return plain with { Note = "a plugin of Argo CD makes its manifests, which harness does not run" };
        }

        var folder = ArgoFolder.Combine("", path);
        if (folder is null)
        {
            return plain with { Note = "its path leads out of the repository" };
        }

        // the root exists in every repository, so there the address has to say that it is this one
        if (folder.Length > 0 ? !ArgoFolder.Exists(_repository, folder) : !here)
        {
            return plain with { Note = here ? "this repository has no such folder" : null };
        }

        return plain with
        {
            Kind = ArgoSourceKinds.Local,
            Path = folder,
            Holds = ArgoFolder.Read(_repository, folder, source, _budget).Kind,
            Assumed = !here,
        };
    }

    /// <summary>
    /// Whether an address is this repository's: that of one of its remotes, or one with the same name at its end, as the
    /// artifact has that a pipeline pushes to a registry.
    /// </summary>
    private bool Here(string address)
    {
        var wanted = RepositoryAddress.Of(address);
        if (wanted.Length is 0)
        {
            return false;
        }

        return _remotes.Contains(wanted, StringComparer.Ordinal)
            || _remotes
                .Select(RepositoryAddress.Last)
                .Append(Path.GetFileName(_repository.Root))
                .Contains(RepositoryAddress.Last(wanted), StringComparer.OrdinalIgnoreCase);
    }
}
