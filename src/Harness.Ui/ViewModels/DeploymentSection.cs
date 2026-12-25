using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>An environment to choose, or none (an empty id) for the comparison; a layer names what it lies over.</summary>
public sealed record EnvironmentPick(string Id, string Name, string Detail)
{
    public string Label => Detail.Length > 0 ? $"{Name}, {Detail}" : Name;
}

/// <summary>A dependency that is not here as the chart wants it, and why.</summary>
public sealed record NeededChartRow(string Name, string State, string? Reason, string? Fix)
{
    public bool HasReason => Reason is not null;
    public bool HasFix => Fix is { Length: > 0 };
    public string? FixLine => HasFix ? "Fix: " + Fix : null;
}

/// <summary>A template or value file that failed: whose fault it is, which, and why.</summary>
public sealed record FailureRow(string Lead, string File, string Reason);

/// <summary>
/// What a repository deploys, as a graph (TASK-0306): the resources of a chart in one environment, in rows from entry to
/// storage, with the selected one's facts and YAML beside them, compared with another environment when asked. Argo CD
/// applications and folders of plain manifests are drawn the same way, and an overview has all of them, the applications
/// in the order they are synced (TASK-0308). The server renders; nothing here reads YAML or asks a chart repository, but
/// <see cref="DownloadCommand"/> after a question. The choices are in the address and the last ones are kept for the
/// project. What is asked for ends with the choice it was for, and with leaving the page.
/// </summary>
public sealed partial class DeploymentSection : SectionViewModel, ILiveSection
{
    /// <summary>More nodes than this, and lines show only for the one in focus.</summary>
    private const int Crowded = 24;

    /// <summary>The least width of a resource's node, and of one of the overview.</summary>
    private const double ResourceWidth = 170;

    private const double OverviewWidth = 260;

    /// <summary>Secrets named in the line that says their values were not compared.</summary>
    private const int NamedSecrets = 8;

    private static readonly (string Group, string Label, string? Role)[] Groups =
    [
        ("entry", "Entry", "api"),
        ("service", "Services", "hooks"),
        ("workload", "Workloads", "logic"),
        ("configuration", "Configuration", "data"),
        ("storage", "Storage", "model"),
        ("access", "Access", "test"),
        ("other", "Other", null),
    ];

    private readonly UiServices _services;
    private readonly Dictionary<string, bool> _kinds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HelmDependencyProblem> _refused = new(StringComparer.Ordinal);
    private IReadOnlyList<HelmChartEntry> _charts = [];
    private IReadOnlyList<ArgoApplication> _applications = [];
    private IReadOnlyList<ManifestFolder> _folders = [];
    private IReadOnlyList<Node> _nodes = [];
    private Dictionary<string, Node> _byId = new(StringComparer.Ordinal);
    private Deployment? _deployment;
    private DeploymentComparison? _comparison;

    /// <summary>What is chosen, or wished for until it is known what there is.</summary>
    private Choice _choice;

    /// <summary>What the graph shows.</summary>
    private Choice? _drawn;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _drawing;
    private CancellationTokenSource? _reading;
    private CancellationTokenSource? _linking;
    private CancellationTokenSource? _download;
    private bool _unread;
    private bool _undrawn;
    private bool _unlinked;
    private bool _taking;

    public DeploymentSection(UiServices services, string projectId)
        : base("", projectId, ["sync"])
    {
        _services = services;
        var kept = new Route { Options = services.Host.Preferences.Get(Preference(projectId)) ?? "" };
        _choice = (Wished(kept, default) ?? default) with { Compare = null };
    }

    /// <summary>The preference that keeps a project's last choice.</summary>
    public static string Preference(string projectId) => "deployment." + projectId;

    public ObservableCollection<FilterChip> Chips { get; } = [];
    public Capped<NeededChartRow> Dependencies { get; } = new(5);
    public Capped<FailureRow> Failures { get; } = new(3);
    public Capped<string> Notes { get; } = new(2);
    public DeployedPanel Panel { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicks))]
    public partial IReadOnlyList<DeployedPick> Picks { get; private set; } = [];

    /// <summary>What the picks are: charts, or more than charts.</summary>
    [ObservableProperty]
    public partial string PickLabel { get; private set; } = "Chart";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEnvironments))]
    public partial IReadOnlyList<EnvironmentPick> Environments { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComparisons))]
    public partial IReadOnlyList<EnvironmentPick> Comparisons { get; private set; } = [];

    [ObservableProperty]
    public partial DeployedPick? Picked { get; set; }

    [ObservableProperty]
    public partial EnvironmentPick? Environment { get; set; }

    [ObservableProperty]
    public partial EnvironmentPick? Compare { get; set; }

    /// <summary>Only what differs is drawn.</summary>
    [ObservableProperty]
    public partial bool OnlyDifferences { get; set; }

    /// <summary>What was asked for is gone, and what is shown in its place.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; private set; }

    /// <summary>The chart is being rendered.</summary>
    [ObservableProperty]
    public partial bool Drawing { get; private set; }

    [ObservableProperty]
    public partial string DrawingLine { get; private set; } = "";

    /// <summary>The graph still shows the earlier choice.</summary>
    [ObservableProperty]
    public partial bool Stale { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDrawError))]
    public partial string? DrawError { get; private set; }

    /// <summary>Why there is nothing, or little, to see.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEmpty))]
    public partial string? Empty { get; private set; }

    /// <summary>The names harness assumed, how many resources there are, and where the dependencies are.</summary>
    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial string DependenciesHead { get; private set; } = "";

    [ObservableProperty]
    public partial string FailuresHead { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDifferences))]
    public partial string? Differences { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIncomplete))]
    public partial string? Incomplete { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUncompared))]
    public partial string? Uncompared { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCompareError))]
    public partial string? CompareError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    public partial bool HasDownload { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    public partial bool Downloading { get; private set; }

    [ObservableProperty]
    public partial string DownloadLine { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadNote))]
    public partial string? DownloadNote { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDownloadError))]
    public partial string? DownloadError { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows))]
    public partial IReadOnlyList<GraphRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<GraphEdge> Edges { get; private set; } = [];

    /// <summary>The least width of a node: one of the overview has more to say.</summary>
    [ObservableProperty]
    public partial double NodeWidth { get; private set; } = ResourceWidth;

    /// <summary>All there is, to choose from; no resource and no panel.</summary>
    [ObservableProperty]
    public partial bool IsOverview { get; private set; }

    [ObservableProperty]
    public partial bool Big { get; private set; }

    /// <summary>The resource the graph is limited to, with all that leads to it and all it leads to; null for all.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLinkedOf), nameof(LinkedLine))]
    public partial string? LinkedOf { get; private set; }

    /// <summary>The filter leaves nothing of what there is.</summary>
    [ObservableProperty]
    public partial bool AllHidden { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial string? Selected { get; set; }

    public bool HasPicks => Picks.Count > 1;
    public bool HasEnvironments => Environments.Count > 0;
    public bool HasComparisons => Comparisons.Count > 1;
    public bool HasNotice => Notice is not null;
    public bool HasDrawError => DrawError is not null;
    public bool HasEmpty => Empty is not null;
    public bool HasDifferences => Differences is not null;
    public bool HasIncomplete => Incomplete is not null;
    public bool HasUncompared => Uncompared is not null;
    public bool HasCompareError => CompareError is not null;
    public bool HasDownloadNote => DownloadNote is not null;
    public bool HasDownloadError => DownloadError is not null;
    public bool CanDownload => HasDownload && !Downloading;
    public bool HasLinkedOf => LinkedOf is not null;
    public string LinkedLine =>
        LinkedOf is { } id && _byId.TryGetValue(id, out var node)
            ? $"Only what is linked with {node.Resource.Kind} {node.Resource.Name} is shown."
            : "";
    public bool HasRows => Rows.Count > 0;
    public bool HasChips => Chips.Count > 0;
    public bool HasSelection => Selected is not null;

    /// <summary>The page waits for the graph too, though the combos are there before it.</summary>
    bool ILiveSection.Loading => Loading || (Drawing && _drawn is null);

    /// <summary>Brings a node into view, one picked in the panel; set by the view.</summary>
    public Action<string>? Reveal { get; set; }

    protected override CancellationToken LoadToken() => (_load ??= new()).Token;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        _unread = true;
        var list = await _services.Api.HelmChartsAsync(ProjectId!, token);
        (_charts, _applications, _folders) = (list.Charts, list.Applications, list.Manifests);
        _unread = false;
        _unlinked = _applications
            .SelectMany(one => one.Sources)
            .Any(one => one.Assumed || one.Kind is "chart" or "external");
        Settle();
        _ = LinkAsync();
        // the combos are there at once; a chart may take seconds
        _ = DrawAsync();
    }

    protected override void Paused()
    {
        Stop(ref _load);
        _undrawn |= Drawing;
        Stop(ref _drawing);
        Drawing = false;
        Stop(ref _reading);
        Stop(ref _linking);
        Stop(ref _download);
    }

    protected override void Resumed()
    {
        if (HasContent)
        {
            Readdress(); // an address without a choice may have led back here
        }
        if (_unread)
        {
            _ = LoadAsync();
            return;
        }
        _ = LinkAsync();
        if (_undrawn)
        {
            _ = DrawAsync();
        }
        else if (Selected is not null && Panel.YamlText is null)
        {
            _ = ReadAsync();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Stop(ref _load);
            Stop(ref _drawing);
            Stop(ref _reading);
            Stop(ref _linking);
            Stop(ref _download);
        }
        base.Dispose(disposing);
    }

    /// <summary>Ends a request, whose answer then changes nothing.</summary>
    private static void Stop(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    /// <summary>Renders the choice and draws it; a newer choice ends this one, whose answer then changes nothing.</summary>
    private async Task DrawAsync()
    {
        Stop(ref _drawing);
        _undrawn = Held;
        var choice = _choice;
        if (
            Held
            || choice.From is { Kind: DeployedKind.None or DeployedKind.Overview }
            || choice is { Chart: not null, From.Environment: null }
        )
        {
            Drawing = false;
            Stale = false;
            if (!Held && choice.From.Kind is DeployedKind.Overview)
            {
                TakeOverview(choice);
            }
            return;
        }
        var stop = _drawing = new();
        var token = stop.Token;
        Drawing = true;
        DrawingLine = choice.From.Kind switch
        {
            DeployedKind.Application => "Reading what the application deploys…",
            DeployedKind.Manifests => "Reading the manifests…",
            _ => "Rendering the chart…",
        };
        Stale = _drawn is not null && _drawn != choice;
        if (_drawn != choice)
        {
            // what is said about the earlier choice is not said about this one
            DrawError = null;
            (DownloadNote, DownloadError) = (null, null);
            _refused.Clear();
        }
        try
        {
            var comparing = CompareAsync(choice, token);
            var deployment = await _services.Api.DeploymentAsync(ProjectId!, choice.From, token);
            var (comparison, error) = await comparing;
            if (_drawing == stop)
            {
                CompareError = error;
                Take(choice, deployment, comparison);
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (_drawing == stop)
            {
                Take(choice, null, null);
                DrawError = "Could not draw it: " + exception.Message;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { /* Another choice, or the page was left. */
        }
        finally
        {
            if (_drawing == stop)
            {
                Stop(ref _drawing); // also the comparison of a deployment that failed
                Drawing = false;
                Stale = false;
            }
        }
    }

    /// <summary>What differs from the other environment, or why that is not known: the graph is drawn all the same.</summary>
    private async Task<(DeploymentComparison? Comparison, string? Error)> CompareAsync(
        Choice choice,
        CancellationToken token
    )
    {
        if (choice is not { Compare: { } other, From: { Id: { } chart, Environment: { } environment } })
        {
            return (null, null);
        }
        try
        {
            return (await _services.Api.CompareDeploymentsAsync(ProjectId!, chart, other, environment, token), null);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            return (null, "Could not compare them: " + exception.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private void Take(Choice choice, Deployment? deployment, DeploymentComparison? comparison)
    {
        var fresh = _drawn?.From != choice.From;
        _drawn = choice;
        DrawError = null;
        IsOverview = false;
        NodeWidth = ResourceWidth;
        ShowApplication(fresh);
        Panel.Plain = choice.Chart is null;
        (_deployment, _comparison) = (deployment, comparison);
        _nodes = NodesOf(deployment, comparison);
        _byId = _nodes.ToDictionary(node => node.Resource.Id, StringComparer.Ordinal);
        if (LinkedOf is { } root && !_byId.ContainsKey(root))
        {
            LinkedOf = null;
        }
        Explain(deployment, fresh);
        Differ(comparison);
        Filter();
        Draw();
        if (Selected is { } selected)
        {
            if (_byId.ContainsKey(selected))
            {
                ShowPanel(fresh: false);
                _ = ReadAsync();
            }
            else
            {
                Selected = null;
            }
        }
    }

    /// <summary>The resources with how each differs; those only the other environment has come with their name alone.</summary>
    private static IReadOnlyList<Node> NodesOf(Deployment? deployment, DeploymentComparison? comparison)
    {
        var changes = (comparison?.Changes ?? [])
            .Where(change => change.ToId is not null)
            .ToDictionary(change => change.ToId!, StringComparer.Ordinal);
        var nodes = (deployment?.Resources ?? []).Select(one => new Node(one, changes.GetValueOrDefault(one.Id)));
        var removed = (comparison?.Changes ?? [])
            .Where(change => change.ToId is null)
            .Select(change => new Node(
                new DeployedResource
                {
                    // the same name may still be referred to here, as a resource from elsewhere
                    Id = "removed:" + change.FromId,
                    Kind = change.Kind,
                    Name = change.Name,
                    Group = change.Group,
                },
                change
            ));
        return [.. nodes.Concat(removed)];
    }

    [RelayCommand]
    private Task DrawAgainAsync() => DrawAsync();

    /// <summary>A resource and how it differs from the other environment, if they are compared.</summary>
    private sealed record Node(DeployedResource Resource, ResourceChange? Change);
}
