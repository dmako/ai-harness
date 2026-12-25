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

/// <summary>A chart to choose: its folder, its name, and the folder in words.</summary>
public sealed record ChartPick(string Path, string Name, string Detail)
{
    public string Label => Detail.Length > 0 ? $"{Name}, {Detail}" : Name;
}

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
/// storage, with the selected one's facts and YAML beside them, compared with another environment when asked. The server
/// renders; nothing here reads YAML or asks a chart repository, but <see cref="DownloadCommand"/> after a question. The
/// choices are in the address and the last ones are kept for the project. What is asked for ends with the choice it was
/// for, and with leaving the page.
/// </summary>
public sealed partial class DeploymentSection : SectionViewModel, ILiveSection
{
    /// <summary>More nodes than this, and lines show only for the one in focus.</summary>
    private const int Crowded = 24;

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
    private IReadOnlyList<Node> _nodes = [];
    private Dictionary<string, Node> _byId = new(StringComparer.Ordinal);
    private Deployment? _deployment;
    private DeploymentComparison? _comparison;

    /// <summary>What is chosen, or wished for until the charts are known.</summary>
    private Choice _choice;

    /// <summary>What the graph shows.</summary>
    private Choice? _drawn;
    private CancellationTokenSource? _load;
    private CancellationTokenSource? _drawing;
    private CancellationTokenSource? _reading;
    private CancellationTokenSource? _download;
    private bool _unread;
    private bool _undrawn;
    private bool _taking;

    public DeploymentSection(UiServices services, string projectId)
        : base("", projectId, ["sync"])
    {
        _services = services;
        var kept = new Route { Options = services.Host.Preferences.Get(Preference(projectId)) ?? "" };
        _choice = new(kept.Option("chart"), kept.Option("environment"), null);
    }

    /// <summary>The preference that keeps a project's last chart and environment.</summary>
    public static string Preference(string projectId) => "deployment." + projectId;

    public ObservableCollection<FilterChip> Chips { get; } = [];
    public Capped<NeededChartRow> Dependencies { get; } = new(5);
    public Capped<FailureRow> Failures { get; } = new(3);
    public Capped<string> Notes { get; } = new(2);
    public DeployedPanel Panel { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCharts))]
    public partial IReadOnlyList<ChartPick> Charts { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<EnvironmentPick> Environments { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComparisons))]
    public partial IReadOnlyList<EnvironmentPick> Comparisons { get; private set; } = [];

    [ObservableProperty]
    public partial ChartPick? Chart { get; set; }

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

    public bool HasCharts => Charts.Count > 1;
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

    /// <summary>Takes the choices the address names; those it does not name stay as they are.</summary>
    public void Show(Route route)
    {
        var chart = route.Option("chart");
        var environment = route.Option("environment");
        var compare = route.Option("compare");
        if (chart is null && environment is null && compare is null)
        {
            if (HasContent)
            {
                Readdress();
            }
            return;
        }
        var same = chart is null || chart == _choice.Chart;
        Choose(new(chart ?? _choice.Chart, environment ?? (same ? _choice.Environment : null), compare));
    }

    protected override CancellationToken LoadToken() => (_load ??= new()).Token;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        _unread = true;
        _charts = (await _services.Api.HelmChartsAsync(ProjectId!, token)).Charts;
        _unread = false;
        Settle();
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
        }
        else if (_undrawn)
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

    private void Choose(Choice wanted)
    {
        if (wanted == _choice)
        {
            return;
        }
        _choice = wanted;
        if (!HasContent)
        {
            return; // settled once the charts are known
        }
        Settle();
        if (_choice != _drawn)
        {
            _ = DrawAsync();
        }
    }

    /// <summary>
    /// Makes the choice one that exists: what is gone gives way to the chart's own values, with a word about it. Then
    /// the combos, the address and what is remembered follow.
    /// </summary>
    private void Settle()
    {
        Notice = null;
        var chart = _charts.FirstOrDefault(one => one.Chart.Path == _choice.Chart);
        if (chart is null)
        {
            chart =
                _charts.FirstOrDefault(one => one.Chart is { Library: false, Error: null })
                ?? (_charts.Count > 0 ? _charts[0] : null);
            if (_choice.Chart is { } gone && chart is not null)
            {
                Notice = $"There is no chart in “{Place(gone)}” any more, so this is {chart.Chart.Name}.";
                _choice = new(null, null, null);
            }
        }
        var environments = chart?.Environments ?? [];
        var environment = environments.FirstOrDefault(one => one.Id == _choice.Environment);
        if (environment is null)
        {
            environment = environments.Count > 0 ? environments[0] : null;
            if (_choice.Environment is { } gone && environment is not null)
            {
                Notice = $"There is no environment “{gone}” any more, so this is {environment.Name}.";
            }
        }
        var compare = environments.FirstOrDefault(one => one.Id == _choice.Compare && one.Id != environment?.Id);
        if (_choice.Compare is { } missing && compare is null && missing != environment?.Id)
        {
            Notice = $"{Notice} There is no environment “{missing}” to compare with.".TrimStart();
        }
        _choice = new(chart?.Chart.Path, environment?.Id, compare?.Id);
        Offer(environments);
        if (chart is not null && environment is not null)
        {
            _services.Host.Preferences.Set(
                Preference(ProjectId!),
                Route.OptionsOf(("chart", _choice.Chart), ("environment", _choice.Environment))
            );
        }
        Readdress();
    }

    private static string Place(string folder) => folder.Length > 0 ? folder : "the repository's root";

    /// <summary>Fills the combos with what there is and sets them to the choice.</summary>
    private void Offer(IReadOnlyList<HelmEnvironment> environments)
    {
        _taking = true;
        ChartPick[] charts =
        [
            .. _charts.Select(one => new ChartPick(
                one.Chart.Path,
                one.Chart.Name.Length > 0 ? one.Chart.Name : Place(one.Chart.Path),
                one.Chart.Library ? $"{Place(one.Chart.Path)}, a library" : Place(one.Chart.Path)
            )),
        ];
        var names = environments.ToDictionary(one => one.Id, one => one.Name, StringComparer.Ordinal);
        EnvironmentPick[] picks = [.. environments.Select(one => new EnvironmentPick(one.Id, one.Name, Detail(one)))];
        if (!Charts.SequenceEqual(charts))
        {
            Charts = charts;
        }
        if (!Environments.SequenceEqual(picks))
        {
            Environments = picks;
        }
        EnvironmentPick[] others = [new("", "nothing", ""), .. picks.Where(one => one.Id != _choice.Environment)];
        if (!Comparisons.SequenceEqual(others))
        {
            Comparisons = others;
        }
        Chart = Charts.FirstOrDefault(one => one.Path == _choice.Chart);
        Environment = Environments.FirstOrDefault(one => one.Id == _choice.Environment);
        Compare = Comparisons.FirstOrDefault(one => one.Id == (_choice.Compare ?? ""));
        _taking = false;

        string Detail(HelmEnvironment one) =>
            one.Kind switch
            {
                "defaults" => "the chart's own values",
                "layer" => "a layer over " + names.GetValueOrDefault(one.Over ?? "", one.Over ?? "the chart's values"),
                _ => "",
            };
    }

    partial void OnChartChanged(ChartPick? value)
    {
        if (_taking || value is null || value.Path == _choice.Chart)
        {
            return;
        }
        // an environment of the same name is what someone comparing charts wants; without one, the chart's own values
        var there = _charts.First(one => one.Chart.Path == value.Path).Environments.Select(one => one.Id).ToArray();
        Choose(new(value.Path, Known(_choice.Environment), Known(_choice.Compare)));

        string? Known(string? id) => there.Contains(id) ? id : null;
    }

    partial void OnEnvironmentChanged(EnvironmentPick? value)
    {
        if (_taking || value is null || value.Id == _choice.Environment)
        {
            return;
        }
        // choosing the one compared with turns the comparison round
        var compare = _choice.Compare == value.Id ? _choice.Environment : _choice.Compare;
        Choose(_choice with { Environment = value.Id, Compare = compare });
    }

    partial void OnCompareChanged(EnvironmentPick? value)
    {
        if (!_taking && value is not null)
        {
            Choose(_choice with { Compare = value.Id.Length > 0 ? value.Id : null });
        }
    }

    /// <summary>
    /// The address names what is chosen, so that it can be shared and survives a reload; the history gets no entry for
    /// it. After this turn: the shell may be in the middle of showing the address.
    /// </summary>
    private void Readdress() =>
        Dispatcher.UIThread.Post(() =>
        {
            var navigation = _services.Host.Navigation;
            if (
                Held
                || _choice.Environment is null
                || navigation.Current is not { Page: "project", View: "architecture", Item: "" or "deployment" } route
                || route.Id != ProjectId
            )
            {
                return;
            }
            var wanted = route with
            {
                Item = "deployment",
                Options = Route.OptionsOf(
                    ("chart", _charts.Count > 1 ? _choice.Chart : null),
                    ("environment", _choice.Environment),
                    ("compare", _choice.Compare)
                ),
            };
            if (wanted.Href != route.Href)
            {
                navigation.Replace(wanted.Href);
            }
        });

    /// <summary>Renders the choice and draws it; a newer choice ends this one, whose answer then changes nothing.</summary>
    private async Task DrawAsync()
    {
        Stop(ref _drawing);
        _undrawn = Held;
        if (Held || _choice is not { Chart: { } chart, Environment: { } environment } choice)
        {
            Drawing = false;
            return;
        }
        var stop = _drawing = new();
        var token = stop.Token;
        Drawing = true;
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
            var comparing = CompareAsync(chart, environment, choice.Compare, token);
            var deployment = await _services.Api.DeploymentAsync(ProjectId!, chart, environment, token);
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

    /// <summary>What differs from <paramref name="other"/>, or why that is not known: the graph is drawn all the same.</summary>
    private async Task<(DeploymentComparison? Comparison, string? Error)> CompareAsync(
        string chart,
        string environment,
        string? other,
        CancellationToken token
    )
    {
        if (other is null)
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
        var fresh = _drawn?.Chart != choice.Chart || _drawn?.Environment != choice.Environment;
        _drawn = choice;
        DrawError = null;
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

    /// <summary>What is missing, what failed and what harness assumed: a thin graph must not look like a whole one.</summary>
    private void Explain(Deployment? deployment, bool fresh)
    {
        var chart = _charts.FirstOrDefault(one => one.Chart.Path == _choice.Chart)?.Chart;
        var dependencies = deployment?.Dependencies ?? [];
        var missing = dependencies.Count(one => one.State is "missing");
        var lacking = dependencies.Where(one => one.Problem is not null || one.State is "missing" or "wrong-version");
        Dependencies.Show([.. lacking.Select(RowOf)], fresh);
        DependenciesHead = missing switch
        {
            0 => "Charts this one needs are not as it asks for them",
            1 => "A chart this one needs is not here, so what it would add is not drawn",
            _ => $"{missing} charts this one needs are not here, so what they would add is not drawn",
        };
        HasDownload = deployment?.Downloads.Count > 0;
        var failures = deployment?.Failures ?? [];
        Failures.Show(
            [
                .. failures
                    .OrderBy(one => Order(one.Kind))
                    .Select(one => new FailureRow(Lead(one.Kind), one.File, one.Reason)),
            ],
            fresh
        );
        FailuresHead =
            $"{Shell.Plural(failures.Count, "file")} could not be rendered, so the graph may lack what {(failures.Count is 1 ? "it declares" : "they declare")}";
        var cut = deployment is { Cut: true }
            ? new[] { "There are more resources or links than harness lists; the rest is left out." }
            : [];
        Notes.Show([.. cut, .. deployment?.Notes ?? []], fresh);
        Empty = deployment is { Resources.Count: 0 } ? EmptyReason(chart, missing, failures) : null;
        Summary = deployment is null || chart is { Library: true } ? "" : SummaryOf(deployment);
    }

    private NeededChartRow RowOf(HelmDependency one)
    {
        var failed = one.Problem is null ? _refused.GetValueOrDefault(KeyOf(one)) : null;
        var problem = one.Problem ?? failed;
        var name = one.Alias is { Length: > 0 } alias && alias != one.Name ? $"{one.Name} (as {alias})" : one.Name;
        var by = one.Parent.Length > 0 ? $", needed by {one.Parent}" : "";
        var from = one.Host is { Length: > 0 } host ? $", from {host}" : "";
        var state = one.State switch
        {
            "missing" => "missing" + from + by,
            "wrong-version" =>
                $"version {one.Version} is in the chart, outside what it asks for; used all the same, as Helm does{by}",
            var other => other + by,
        };
        return new(
            $"{name} {one.Range}".TrimEnd(),
            state,
            failed is not null ? "The download failed: " + failed.Reason : problem?.Reason,
            problem?.Fix
        );
    }

    private static string KeyOf(HelmDependency one) => $"{one.Parent}\n{one.Name}\n{one.Alias}";

    /// <summary>The chart's own errors first: they are what someone can fix in the repository.</summary>
    private static int Order(string kind) =>
        kind switch
        {
            "chart" => 0,
            "dependency" => 1,
            "unsupported" => 2,
            "limit" => 3,
            _ => 4,
        };

    private static string Lead(string kind) =>
        kind switch
        {
            "chart" => "The chart stops here",
            "dependency" => "Needs a chart that is not here",
            "unsupported" => "Harness's renderer cannot do this yet; the chart may be fine",
            "limit" => "Harness stopped at one of its own limits",
            _ => "Harness could not render this",
        };

    private static string EmptyReason(HelmChart? chart, int missing, IReadOnlyList<HelmFailure> failures)
    {
        if (chart is { Error: { } error })
        {
            return "The chart's Chart.yaml cannot be read: " + error;
        }
        if (chart is { Library: true })
        {
            return "This is a library chart: it offers templates to other charts and deploys nothing itself.";
        }
        if (missing > 0 && failures.Count > 0)
        {
            return "Nothing to draw yet: a chart this one needs is missing, and its templates failed without it.";
        }
        if (missing > 0)
        {
            return "Nothing to draw yet: what this environment deploys comes from a chart that is missing.";
        }
        return failures.Count > 0
            ? "Nothing to draw: the templates failed, as listed above."
            : "The chart renders no resource with these values. A tool that deploys it may switch more on.";
    }

    private static string SummaryOf(Deployment deployment)
    {
        var declared = deployment.Resources.Count(one => one.Origin is "declared");
        var parts = new List<string>
        {
            $"{Shell.Plural(declared, "resource")}, rendered as release “{deployment.Release}” in namespace “{deployment.Namespace}”: harness assumes these two, as only the real installation names them.",
        };
        var here = deployment.Dependencies.Count(one => one.State is "vendored");
        var cached = deployment.Dependencies.Count(one => one.State is "cached");
        var off = deployment.Dependencies.Count(one => one.State is "disabled");
        var states = new[]
        {
            here > 0 ? $"{here.ToString(CultureInfo.InvariantCulture)} in the repository" : "",
            cached > 0 ? $"{cached.ToString(CultureInfo.InvariantCulture)} downloaded" : "",
            off > 0 ? $"{off.ToString(CultureInfo.InvariantCulture)} switched off here" : "",
        }
            .Where(part => part.Length > 0)
            .ToArray();
        if (states.Length > 0)
        {
            parts.Add($"Charts it needs: {string.Join(", ", states)}.");
        }
        return string.Join(' ', parts);
    }

    private void Differ(DeploymentComparison? comparison)
    {
        if (comparison is null)
        {
            (Differences, Incomplete, Uncompared) = (null, null, null);
            return;
        }
        int Count(string state) => comparison.Changes.Count(one => one.State == state);
        var other = Compare?.Name;
        Differences =
            $"Against {other}: {Count("added")} added (only here), {Count("removed")} removed (only in {other}), {Count("changed")} changed, {comparison.Same} the same.";
        Incomplete = comparison.Incomplete
            ? "Some of this may be no real difference: in one of the two a file could not be rendered, a chart is missing or a limit was reached."
            : null;
        var secrets = comparison.Secrets.Select(id => id[(id.IndexOf('/', StringComparison.Ordinal) + 1)..]).ToArray();
        var more = secrets.Length > NamedSecrets ? $" and {secrets.Length - NamedSecrets} more" : "";
        Uncompared =
            secrets.Length > 0
                ? $"Not compared are the values of {Shell.Plural(secrets.Length, "Secret")}, only the keys: {string.Join(", ", secrets.Take(NamedSecrets))}{more}."
                : null;
    }

    /// <summary>
    /// The kinds there are, with their counts. Access and other resources are off until asked for, unless they are what
    /// differs; what was switched by hand stays so in every environment.
    /// </summary>
    private void Filter()
    {
        var kinds = _nodes
            .GroupBy(node => node.Resource.Kind, StringComparer.Ordinal)
            .Select(group =>
                (
                    Kind: group.Key,
                    Group: GroupOf(group.First().Resource),
                    Count: group.Count(),
                    Differs: group.Any(node => node.Change is not null)
                )
            )
            .OrderBy(one => one.Group)
            .ThenBy(one => one.Kind, StringComparer.Ordinal)
            .ToArray();
        _taking = true;
        Lists.Sync(
            Chips,
            kinds,
            one => one.Kind,
            chip => chip.Key,
            one => new FilterChip(one.Kind, Label(one.Kind, one.Count), one.Count, Toggled) { On = On(one) },
            (chip, one) =>
            {
                chip.Label = Label(one.Kind, one.Count);
                chip.Count = one.Count;
                chip.On = On(one);
            }
        );
        _taking = false;
        OnPropertyChanged(nameof(HasChips));

        static string Label(string kind, int count) => $"{kind} {count.ToString(CultureInfo.InvariantCulture)}";

        bool On((string Kind, int Group, int Count, bool Differs) one) =>
            _kinds.TryGetValue(one.Kind, out var on)
                ? on
                : one.Differs || Groups[one.Group].Group is not ("access" or "other");
    }

    private static int GroupOf(DeployedResource one)
    {
        var at = Array.FindIndex(Groups, group => group.Group == one.Group);
        return at < 0 ? Groups.Length - 1 : at;
    }

    private void Toggled(FilterChip chip)
    {
        if (_taking)
        {
            return;
        }
        _kinds[chip.Key] = chip.On;
        Draw();
    }

    [RelayCommand]
    private void AllKinds() => Switch(true);

    [RelayCommand]
    private void NoKinds() => Switch(false);

    private void Switch(bool on)
    {
        _taking = true;
        foreach (var chip in Chips)
        {
            _kinds[chip.Key] = chip.On = on;
        }
        _taking = false;
        Draw();
    }

    partial void OnOnlyDifferencesChanged(bool value) => Draw();

    /// <summary>The rows and lines of what the filter leaves.</summary>
    private void Draw()
    {
        var on = Chips.Where(chip => chip.On).Select(chip => chip.Key).ToHashSet(StringComparer.Ordinal);
        var only = OnlyDifferences && _comparison is not null;
        var linked = LinkedOf is { } root ? LinkedWith(root) : null;
        var shown = _nodes
            .Where(node => on.Contains(node.Resource.Kind) && (!only || node.Change is not null))
            .Where(node => linked is null || linked.Contains(node.Resource.Id))
            .ToArray();
        var ids = shown.Select(node => node.Resource.Id).ToHashSet(StringComparer.Ordinal);
        if (Selected is { } selected && !ids.Contains(selected))
        {
            Selected = null;
        }
        Big = shown.Length > Crowded;
        Edges =
        [
            .. (_deployment?.Links ?? [])
                .Where(link => ids.Contains(link.From) && ids.Contains(link.To))
                .Select(link => new GraphEdge(link.From, link.To, link.Optional)),
        ];
        Rows =
        [
            .. shown
                .GroupBy(node => GroupOf(node.Resource))
                .OrderBy(group => group.Key)
                .Select(
                    (group, index) =>
                        new GraphRow(
                            Groups[group.Key].Label,
                            [
                                .. group
                                    .OrderBy(node => node.Resource.Kind, StringComparer.Ordinal)
                                    .ThenBy(node => node.Resource.Name, StringComparer.Ordinal)
                                    .Select(node => NodeOf(node, Groups[group.Key].Role)),
                            ],
                            index % 2 is 0
                        )
                ),
        ];
        AllHidden = shown.Length is 0 && _nodes.Count > 0;
    }

    /// <summary>The resource, all it leads to and all that leads to it, over any number of links.</summary>
    private HashSet<string> LinkedWith(string root)
    {
        var links = _deployment?.Links ?? [];
        var to = links.ToLookup(link => link.From, link => link.To, StringComparer.Ordinal);
        var from = links.ToLookup(link => link.To, link => link.From, StringComparer.Ordinal);
        HashSet<string> all = new(StringComparer.Ordinal);
        foreach (var next in new[] { to, from })
        {
            HashSet<string> seen = new(StringComparer.Ordinal) { root };
            Queue<string> open = new([root]);
            while (open.TryDequeue(out var id))
            {
                foreach (var other in next[id].Where(seen.Add))
                {
                    open.Enqueue(other);
                }
            }
            all.UnionWith(seen);
        }
        return all;
    }

    /// <summary>Leaves only what the selected resource is linked with: how a chart of hundreds is read.</summary>
    [RelayCommand]
    private void ShowLinked()
    {
        LinkedOf = Selected;
        Draw();
    }

    [RelayCommand]
    private void ShowWhole()
    {
        LinkedOf = null;
        Draw();
        if (Selected is { } selected)
        {
            Reveal?.Invoke(selected);
        }
    }

    private static GraphNode NodeOf(Node node, string? role)
    {
        var one = node.Resource;
        var meta = one.Origin switch
        {
            "external" => one.Kind + ", from elsewhere",
            "made" => one.Kind + ", made in the cluster",
            _ => one.Kind,
        };
        var tip = one.Namespace is { Length: > 0 } space ? $"{one.Name}\n{meta} in {space}" : $"{one.Name}\n{meta}";
        return new(one.Id, one.Name, meta, node.Change?.State, tip, role, node.Change?.State);
    }

    partial void OnSelectedChanged(string? value)
    {
        Stop(ref _reading);
        if (value is not null && _byId.ContainsKey(value))
        {
            ShowPanel(fresh: true);
            _ = ReadAsync();
        }
    }

    [RelayCommand]
    private void Unselect() => Selected = null;

    /// <summary>Selects a linked resource; one the filter hides has its kind switched on.</summary>
    [RelayCommand]
    private void Pick(LinkedRow row)
    {
        if (!_byId.TryGetValue(row.Id, out var node))
        {
            return;
        }
        if (OnlyDifferences && node.Change is null)
        {
            OnlyDifferences = false;
        }
        if (LinkedOf is { } root && !LinkedWith(root).Contains(row.Id))
        {
            LinkedOf = null;
            Draw();
        }
        if (Chips.FirstOrDefault(chip => chip.Key == node.Resource.Kind) is { On: false } chip)
        {
            chip.On = true;
        }
        Selected = row.Id;
        Reveal?.Invoke(row.Id);
    }

    private void ShowPanel(bool fresh)
    {
        var node = _byId[Selected!];
        var links = _deployment?.Links ?? [];
        LinkedRow Row(string id, string how, bool optional)
        {
            var one = _byId[id].Resource;
            return new(id, optional ? how + ", if there" : how, one.Name, one.Kind);
        }
        Panel.Show(
            node.Resource,
            ChangeLine(node),
            [
                .. links
                    .Where(one => one.From == Selected && _byId.ContainsKey(one.To))
                    .Select(one => Row(one.To, Out(one.Kind), one.Optional)),
            ],
            [
                .. links
                    .Where(one => one.To == Selected && _byId.ContainsKey(one.From))
                    .Select(one => Row(one.From, In(one.Kind), one.Optional)),
            ],
            [
                .. (node.Change?.Fields ?? []).Select(one => new FieldRow(
                    one.Path,
                    one.From ?? "not set",
                    one.To ?? "not set"
                )),
            ],
            fresh
        );
    }

    private string? ChangeLine(Node node)
    {
        if (_comparison is null)
        {
            return null;
        }
        var other = Compare?.Name;
        var secret = node.Resource.Kind is "Secret" ? " A Secret's values are not compared." : "";
        return node.Change switch
        {
            { State: "added" } => $"Added: {other} does not have it.",
            { State: "removed" } => $"Removed: only {other} has it. This is how it is there.",
            { Cut: true, Fields.Count: 0 } => $"Changed against {other}, in more than harness lists; compare the YAML.",
            { Cut: true } => $"Changed against {other}; these are the first differences.{secret}",
            { } => $"Changed against {other}.{secret}",
            null when node.Resource.Origin is "declared" => $"The same in {other}.{secret}",
            null => null,
        };
    }

    private static string Out(string kind) =>
        kind switch
        {
            "routes" => "routes to",
            _ => kind,
        };

    private static string In(string kind) =>
        kind switch
        {
            "routes" => "gets traffic from",
            "selects" => "selected by",
            "uses" => "used by",
            "scales" => "scaled by",
            "protects" => "protected by",
            "restricts" => "restricted by",
            "binds" => "bound by",
            "makes" => "made by",
            _ => kind,
        };

    /// <summary>The selected resource's YAML; one that is only in the other environment is read from there.</summary>
    private async Task ReadAsync()
    {
        Stop(ref _reading);
        if (Held || Selected is not { } id || _drawn is not { Chart: { } chart, Environment: { } environment } drawn)
        {
            return;
        }
        var node = _byId[id];
        if (node.Resource.Origin is not "declared")
        {
            Panel.Write(null);
            return;
        }
        var removed = node.Change is { State: "removed" };
        var stop = _reading = new();
        var token = stop.Token;
        if (Panel.YamlText is null)
        {
            Panel.YamlNote = "Reading…";
        }
        try
        {
            var text = await _services.Api.DeployedResourceAsync(
                ProjectId!,
                chart,
                removed ? drawn.Compare! : environment,
                removed ? node.Change!.FromId! : id,
                token
            );
            if (_reading == stop)
            {
                Panel.Write(text);
                if (removed)
                {
                    Panel.Describe(text.Resource);
                }
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (_reading == stop)
            {
                Panel.Write(null);
                Panel.YamlNote = "Could not read it: " + exception.Message;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { /* Another one was selected, or the page was left. */
        }
        finally
        {
            if (_reading == stop)
            {
                Stop(ref _reading);
            }
        }
    }

    [RelayCommand]
    private Task DrawAgainAsync() => DrawAsync();

    /// <summary>
    /// Downloads the missing charts once the user agreed to the hosts. When a chart turns out to come from another one,
    /// the server refuses (409) and the question is asked again with what it names now.
    /// </summary>
    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (!CanDownload || _deployment is not { } deployment)
        {
            return;
        }
        (DownloadNote, DownloadError) = (null, null);
        var stop = _download = new();
        var token = stop.Token;
        try
        {
            if (!await DownloadAsync(deployment.Chart, deployment.Environment.ValueFiles, deployment.Downloads, token))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            DownloadError = "Could not download: " + exception.Message;
            return;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DownloadNote = "The download was cancelled.";
        }
        finally
        {
            Downloading = false;
            if (_download == stop)
            {
                Stop(ref _download);
            }
        }
        // also after a cancel: what was complete by then is there
        await DrawAsync();
    }

    /// <summary>Asks and downloads; false when the user said no.</summary>
    private async Task<bool> DownloadAsync(
        string chart,
        IReadOnlyList<string> values,
        IReadOnlyList<HelmDownloadHost> hosts,
        CancellationToken token
    )
    {
        HashSet<string>? agreed = null;
        while (hosts.Count > 0)
        {
            if (!await _services.Dialogs.ConfirmAsync(Question(hosts, agreed)))
            {
                return false;
            }
            token.ThrowIfCancellationRequested();
            agreed = [.. hosts.Select(one => one.Host)];
            DownloadLine =
                $"Downloading {Shell.Plural(hosts.Sum(one => one.Charts.Count), "chart")} from {string.Join(", ", agreed)}…";
            Downloading = true;
            try
            {
                Report(
                    await _services.Api.DownloadChartsAsync(
                        ProjectId!,
                        new()
                        {
                            Chart = chart,
                            Values = values,
                            Hosts = [.. agreed],
                        },
                        token
                    ),
                    agreed
                );
                return true;
            }
            catch (HarnessApiException exception) when (exception.Status is 409)
            {
                Downloading = false;
                hosts = (await _services.Api.HelmDependenciesAsync(ProjectId!, chart, values, token)).Downloads;
                if (hosts.Count > 0 && hosts.All(one => agreed.Contains(one.Host)))
                {
                    throw; // nothing new to agree to: asking again would go round in circles
                }
            }
        }
        DownloadNote = "Nothing is left to download.";
        return true;
    }

    private static ConfirmDialog Question(IReadOnlyList<HelmDownloadHost> hosts, HashSet<string>? agreed)
    {
        var lines = hosts.Select(one =>
            $"• {one.Host}{(agreed is not null && !agreed.Contains(one.Host) ? " (new)" : "")}: {string.Join(", ", one.Charts)}"
        );
        var intro = agreed is null
            ? "Harness asks these hosts for the charts this one needs:"
            : "The charts come from other hosts than the ones you agreed to. Harness would now ask:";
        return new()
        {
            Title = agreed is null ? "Download the missing charts?" : "Ask other hosts too?",
            Message =
                $"{intro}\n\n{string.Join('\n', lines)}\n\nNo login is sent. The charts are kept in harness's own cache on this machine, for all your projects; the repository stays as it is.",
            AcceptLabel = "Download",
        };
    }

    private void Report(HelmDownloadAnswer answer, HashSet<string> agreed)
    {
        _refused.Clear();
        foreach (var one in answer.Report.Dependencies.Where(one => one.Problem is not null))
        {
            _refused[KeyOf(one)] = one.Problem!;
        }
        var further = answer.Contacted.Where(host => !agreed.Contains(host)).ToArray();
        string[] parts =
        [
            answer.Downloaded.Count > 0
                ? $"Downloaded {Shell.Plural(answer.Downloaded.Count, "chart")}."
                : "No chart was downloaded.",
            further.Length > 0 ? $"They led on to {string.Join(", ", further)}." : "",
            .. answer.Notes,
        ];
        DownloadNote = string.Join(' ', parts.Where(part => part.Length > 0));
    }

    /// <summary>Ends the running download; charts that are complete stay in the cache.</summary>
    [RelayCommand]
    private void CancelDownload() => Stop(ref _download);

    /// <summary>A chart's folder, an environment's id and the one compared with; null for not chosen.</summary>
    private readonly record struct Choice(string? Chart, string? Environment, string? Compare);

    /// <summary>A resource and how it differs from the other environment, if they are compared.</summary>
    private sealed record Node(DeployedResource Resource, ResourceChange? Change);
}
