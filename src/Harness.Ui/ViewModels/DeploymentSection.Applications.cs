using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Controls;

namespace Harness.Ui.ViewModels;

/// <summary>One source of an application: what it takes, where from, and what harness does not do with it.</summary>
public sealed record SourceRow(string Title, string Where, string? Note, string? Href, string? Project)
{
    public bool HasNote => Note is { Length: > 0 };
    public bool HasLink => Href is not null;
    public string LinkLabel => $"Open the Helm Chart of {Project}";
}

/// <summary>Another application, and the address of its page.</summary>
public sealed record PlaceRow(string Label, string Href);

/// <summary>What an application says about itself, above the graph of what it deploys.</summary>
public sealed record ApplicationFacts(
    string Name,
    string Kind,
    string File,
    IReadOnlyList<FactRow> Facts,
    IReadOnlyList<SourceRow> Sources,
    IReadOnlyList<PlaceRow> Related
)
{
    public string Place => File + ":1";
    public string SourcesHead => Sources.Count is 1 ? "Source" : $"Sources ({Sources.Count})";
    public bool HasSources => Sources.Count > 0;
    public bool HasRelated => Related.Count > 0;
}

public sealed partial class DeploymentSection
{
    /// <summary>The cluster an application is in itself, as Argo CD writes it.</summary>
    private const string OwnCluster = "https://kubernetes.default.svc";

    private IReadOnlyList<ArgoProjectLink> _links = [];

    /// <summary>The application shown, or null for anything else.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApplication))]
    public partial ApplicationFacts? Application { get; private set; }

    /// <summary>The application's own document is shown.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DocumentLabel))]
    public partial bool HasDocument { get; private set; }

    /// <summary>The application's own YAML, read when asked for.</summary>
    public DeployedPanel Document { get; } = new();

    public bool HasApplication => Application is not null;
    public bool CanGoUp => HasOverview && !IsOverview;
    public string DocumentLabel => HasDocument ? "Hide its YAML" : "Show its YAML";

    private bool IsChosen(ArgoApplication one) =>
        _choice.From is { Kind: DeployedKind.Application, Id: var id } && one.Id == id;

    /// <summary>
    /// All there is, as nodes: the applications in a row per sync wave, the first wave first, then the charts and the
    /// folders of manifests of this repository, with lines from each application to those it deploys.
    /// </summary>
    private void TakeOverview(Choice choice)
    {
        _drawn = choice;
        (DrawError, CompareError) = (null, null);
        (DownloadNote, DownloadError) = (null, null);
        _refused.Clear();
        (_deployment, _comparison) = (null, null);
        (_nodes, _byId) = ([], new(StringComparer.Ordinal));
        (LinkedOf, Selected) = (null, null);
        Explain(null, fresh: true);
        Differ(null);
        Filter();
        IsOverview = true;
        NodeWidth = OverviewWidth;
        ShowApplication(fresh: true);
        Summary = OverviewLine();
        AllHidden = false;

        var rows = new List<(string Label, GraphNode[] Nodes)>(
            _applications
                .GroupBy(one => one.Wave)
                .OrderBy(group => group.Key)
                .Select(group => (WaveOf(group.Key), group.Select(NodeOf).ToArray()))
        )
        {
            ("Charts", [.. _charts.Select(NodeOf)]),
            ("Manifests", [.. _folders.Select(NodeOf)]),
        };
        var edges = _applications.SelectMany(LinesOf).Distinct().ToArray();
        Big = true; // a line passes behind the rows between: only the one pointed at shows its own
        Edges = edges;
        Rows =
        [
            .. rows.Where(row => row.Nodes.Length > 0)
                .Select((row, index) => new GraphRow(row.Label, row.Nodes, index % 2 is 0)),
        ];
    }

    private string OverviewLine()
    {
        string[] parts =
        [
            _applications.Count > 0
                ? $"{Shell.Plural(_applications.Count, "application")} of Argo CD, in the order it syncs them: the lowest wave first."
                : "",
            _folders.Count > 0
                ? $"{Shell.Plural(_folders.Sum(one => one.Resources), "manifest")} outside of charts, in {Shell.Plural(_folders.Count, "folder")}."
                : "",
            "Select one to see what it deploys.",
        ];
        return string.Join(' ', parts.Where(part => part.Length > 0));
    }

    private static string WaveOf(int wave) => "Wave " + wave.ToString(CultureInfo.InvariantCulture);

    private GraphNode NodeOf(ArgoApplication one)
    {
        var project = _links.FirstOrDefault(link => link.Application == one.Id)?.Name;
        var goes = "to " + Target(one);
        var detail = project is null ? goes : $"{goes} · project {project}";
        var source = SourceOf(one);
        return new(
            HrefOf(new(DeployedKind.Application, one.Id)),
            one.Name,
            source,
            Tip: $"{one.Name}\n{source}\n{detail}\n{SyncOf(one)}",
            Role: one.Sources.Any(source => source.Kind is "local") ? "logic" : null,
            Detail: detail
        );
    }

    private GraphNode NodeOf(HelmChartEntry one)
    {
        var (chart, place) = (one.Chart, Place(one.Chart.Path));
        var name = chart.Name.Length > 0 ? chart.Name : place;
        var what = chart.Library ? "library chart" : "chart";
        var others = one.Environments.Count - 1;
        var environments = others > 0 ? "with " + Shell.Plural(others, "environment") : "with its own values";
        return new(
            HrefOf(new(DeployedKind.Chart, chart.Path, one.Environments.Count > 0 ? one.Environments[0].Id : null)),
            name,
            $"{what} {chart.Version}".TrimEnd(),
            Tip: $"{name}\n{what} in {place}\n{environments}",
            Role: "logic",
            Detail: $"{place}, {environments}"
        );
    }

    private GraphNode NodeOf(ManifestFolder one)
    {
        var (name, files) = (Place(one.Path), "in " + Shell.Plural(one.Files, "file"));
        var count = Shell.Plural(one.Resources, "manifest");
        return new(
            HrefOf(new(DeployedKind.Manifests, one.Path)),
            name,
            count,
            Tip: $"{name}\n{count} {files}",
            Role: "logic",
            Detail: files
        );
    }

    /// <summary>To the applications it declares, and to the chart or the manifests of this repository it deploys.</summary>
    private IEnumerable<GraphEdge> LinesOf(ArgoApplication one)
    {
        var from = HrefOf(new(DeployedKind.Application, one.Id));
        foreach (var other in one.Deploys.Where(id => id != one.Id))
        {
            yield return new(from, HrefOf(new(DeployedKind.Application, other)));
        }
        foreach (var path in one.Sources.Where(source => source.Kind is "local").Select(source => source.Path ?? ""))
        {
            if (_charts.FirstOrDefault(chart => chart.Chart.Path == path) is { } chart)
            {
                yield return new(from, NodeOf(chart).Id);
            }
            else if (_folders.FirstOrDefault(folder => folder.Path == path) is { } folder)
            {
                yield return new(from, NodeOf(folder).Id);
            }
        }
    }

    /// <summary>Its source in a few words: the first one that deploys something, and how many more there are.</summary>
    private static string SourceOf(ArgoApplication one)
    {
        var sources = one.Sources.Where(source => source.Kind is not "values").ToArray();
        if (sources is not [var first, ..])
        {
            return one.IsSet ? "ApplicationSet" : "no source";
        }
        var more = sources.Length > 1 ? $", and {sources.Length - 1} more" : "";
        var what = first.Kind switch
        {
            "chart" => $"chart {first.Chart} {first.Revision}".TrimEnd(),
            "local" => "in this repository: " + (first.Path is { Length: > 0 } path ? path : "its root"),
            _ => "from elsewhere: " + Elsewhere(first),
        };
        return (one.IsSet ? "ApplicationSet, " : "") + what + more;
    }

    private static string Elsewhere(ArgoSource source) =>
        source.Path is { Length: > 0 } path ? $"{source.Repository}, {path}" : source.Repository;

    private static string Target(ArgoApplication one)
    {
        var space = one.Namespace.Length > 0 ? "namespace " + one.Namespace : "the namespaces its resources name";
        return ClusterOf(one) is { } cluster ? $"{space} on {cluster}" : space;
    }

    /// <summary>The cluster when it is another than Argo CD's own.</summary>
    private static string? ClusterOf(ArgoApplication one) =>
        one.Cluster is "" or OwnCluster or "in-cluster" ? null : one.Cluster;

    private static string SyncOf(ArgoApplication one)
    {
        if (!one.Automated)
        {
            return "synced by hand";
        }
        var more = (one.Prune, one.SelfHeal) switch
        {
            (true, true) => ", removes what is gone and undoes changes made in the cluster",
            (true, false) => ", removes what is gone",
            (false, true) => ", undoes changes made in the cluster",
            _ => "",
        };
        return "automated" + more;
    }

    /// <summary>The strip above the graph; a <paramref name="fresh"/> application starts without its YAML.</summary>
    private void ShowApplication(bool fresh)
    {
        OnPropertyChanged(nameof(CanGoUp));
        if (fresh)
        {
            HasDocument = false;
            Document.Write(null);
        }
        Application =
            _drawn?.From.Kind is DeployedKind.Application ? FactsOf(_applications.FirstOrDefault(IsDrawn)) : null;
        if (!fresh && HasDocument)
        {
            _ = ReadDocumentAsync(); // a sync may have changed it
        }

        bool IsDrawn(ArgoApplication one) => one.Id == _drawn?.From.Id;
    }

    private ApplicationFacts? FactsOf(ArgoApplication? one)
    {
        if (one is null)
        {
            return null;
        }
        List<FactRow> facts =
        [
            new("Order", "sync wave " + one.Wave.ToString(CultureInfo.InvariantCulture)),
            new(
                "Deploys to",
                (one.Namespace.Length > 0 ? $"namespace {one.Namespace}" : "the namespaces its resources name")
                    + (ClusterOf(one) is { } cluster ? $", cluster {cluster}" : ", the cluster Argo CD runs in")
            ),
            new("Sync", SyncOf(one)),
        ];
        if (one.Project.Length > 0)
        {
            facts.Add(new("Project", one.Project));
        }
        if (one.Generators.Count > 0)
        {
            facts.Add(new("Generators", string.Join(", ", one.Generators)));
        }
        var parents = _applications.Where(other => other.Id != one.Id && other.Deploys.Contains(one.Id));
        var children = _applications.Where(other => other.Id != one.Id && one.Deploys.Contains(other.Id));
        return new(
            one.Name,
            one.Kind,
            one.File,
            facts,
            [.. one.Sources.Select((source, at) => RowOf(one, source, at))],
            [
                .. parents.Select(other => new PlaceRow(
                    "Deployed by " + other.Name,
                    HrefOf(new(DeployedKind.Application, other.Id))
                )),
                .. children.Select(other => new PlaceRow(
                    "Deploys " + other.Name,
                    HrefOf(new(DeployedKind.Application, other.Id))
                )),
            ]
        );
    }

    private SourceRow RowOf(ArgoApplication one, ArgoSource source, int at)
    {
        var link = _links.FirstOrDefault(link => link.Application == one.Id && link.Source == at);
        var revision = source.Revision.Length > 0 ? source.Revision : "no version named";
        var (title, where) = source.Kind switch
        {
            "chart" => ($"{source.Chart} {source.Revision}".TrimEnd(), $"a chart from {source.Repository}"),
            "local" => (
                Place(source.Path ?? ""),
                source.Assumed
                    ? $"taken from this repository, which has this folder; the address is {source.Repository}"
                    : "in this repository"
            ),
            "values" => ("Value files only", $"from {source.Repository}, {revision}"),
            _ => (Elsewhere(source), $"not in this repository, so it is not drawn; {revision}"),
        };
        if (source is { Kind: "local" })
        {
            where += source.Holds switch
            {
                "chart" => "; a chart",
                "kustomize" => "; a kustomization",
                _ => "; manifests",
            };
        }
        string[] notes =
        [
            source.ValueFiles.Count > 0 ? "Value files: " + string.Join(", ", source.ValueFiles) + "." : "",
            source.Inline ? "It gives values of its own, which harness uses and does not show." : "",
            source.Note is { Length: > 0 } note ? char.ToUpperInvariant(note[0]) + note[1..] + "." : "",
        ];
        return new(
            title,
            where,
            string.Join(' ', notes.Where(part => part.Length > 0)),
            link is null ? null : HrefOf(link.Project, new(DeployedKind.Chart, link.Chart)),
            link?.Name
        );
    }

    /// <summary>
    /// Asks once which charts are those of a project on this machine; the page is there before it. That it fails is no
    /// loss worth a word: the links are missing, and nothing else.
    /// </summary>
    private async Task LinkAsync()
    {
        if (!_unlinked || Held)
        {
            return;
        }
        Stop(ref _linking);
        var stop = _linking = new();
        try
        {
            var links = (await _services.Api.ArgoLinksAsync(ProjectId!, stop.Token)).Links;
            if (_linking != stop)
            {
                return;
            }
            (_links, _unlinked) = (links, false);
            if (IsOverview && !Drawing && _drawn is { } overview)
            {
                TakeOverview(overview);
            }
            else
            {
                ShowApplication(fresh: false);
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            _unlinked = false;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        { /* The page was left; asked again on coming back. */
        }
        finally
        {
            if (_linking == stop)
            {
                Stop(ref _linking);
            }
        }
    }

    [RelayCommand]
    private void ShowOverview() => Open(HrefOf(new(DeployedKind.Overview, "")));

    [RelayCommand]
    private void ToggleDocument()
    {
        HasDocument = !HasDocument;
        if (HasDocument && Document.YamlText is null)
        {
            _ = ReadDocumentAsync();
        }
    }

    private async Task ReadDocumentAsync()
    {
        if (_drawn is not { From: { Kind: DeployedKind.Application } from })
        {
            return;
        }
        if (Document.YamlText is null)
        {
            Document.YamlNote = "Reading…";
        }
        ResourceText? text = null;
        string? error = null;
        try
        {
            text = await _services.Api.DeployedResourceAsync(ProjectId!, from, null, CancellationToken.None);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            error = "Could not read it: " + exception.Message;
        }
        if (_drawn?.From != from)
        {
            return; // another one is shown by now
        }
        Document.Write(text);
        if (error is not null)
        {
            Document.YamlNote = error;
        }
    }
}
