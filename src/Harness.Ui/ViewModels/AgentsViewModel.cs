using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>Day charts (app.js dayChart): at most 60 bars, a bar per day or run of days, red where calls went wrong.</summary>
public static class DayCharts
{
    public static IReadOnlyList<DayBar> Bars(CallTrend? trend)
    {
        var all = trend?.Days ?? [];
        var per = Math.Max(1, (int)Math.Ceiling(all.Count / 60.0));
        var bars = new List<DayBar>();
        for (var i = 0; i < all.Count; i += per)
        {
            var run = all.Skip(i).Take(per).ToArray();
            var calls = run.Sum(d => d.Calls);
            var errors = run.Sum(d => d.Errors);
            var slow = run.Sum(d => d.Slow);
            // a bar is red as a whole where a call failed or was slow; hovering it says its day(s) and counts
            var day = per > 1 ? $"{run[0].Day} – {run[^1].Day}" : run[0].Day;
            var tip =
                $"{day}: {Shell.Plural(calls, "call")}"
                + (errors > 0 ? $", {errors} failed" : "")
                + (slow > 0 ? $", {slow} slow" : "");
            bars.Add(new DayBar(calls, errors + slow > 0 ? calls : 0, tip));
        }
        return bars;
    }

    public static string Name(CallTrend? trend) =>
        $"{(trend?.Days ?? []).Sum(d => d.Calls)} calls over {(trend?.Days ?? []).Count} days";
}

/// <summary>A finding (app.js findingCard): its level, area, message, its days or history, and what to do.</summary>
public sealed record FindingItem(ReportFinding Finding)
{
    public string Icon =>
        Finding.Level switch
        {
            "problem" => "st-fail",
            "warn" => "st-warn",
            _ => "level-info",
        };

    public bool IsProblem => Finding.Level is "problem";
    public bool IsWarn => Finding.Level is "warn";
    public IReadOnlyList<DayBar> Bars => DayCharts.Bars(Finding.Trend);
    public bool HasTrend => Finding.Trend is { Days.Count: > 0 };

    public string TrendNote =>
        HasTrend
            ? $"{Finding.Trend!.Days[0].Day[5..]} → {Finding.Trend.Days[^1].Day[5..]}, red: days with the problem"
            : "";

    public bool HasHistory => !HasTrend && Finding.History is { Length: > 0 };
    public bool HasAction => Finding.Action is { Length: > 0 };
    public string ActionLine => "→ " + Finding.Action;
}

/// <summary>
/// A project's Agents (app.js "agents"): How harness serves them, or Tools &amp; providers, by the address
/// (#/p/&lt;id&gt;/agents[/tools]).
/// </summary>
public sealed partial class AgentsViewModel : ObservableObject, IDisposable
{
    private readonly UiServices _services;
    private readonly string _id;

    public AgentsViewModel(UiServices services, string projectId, Route route)
    {
        _services = services;
        _id = projectId;
        Serving = new ServingSection(services, projectId);
        Tools = new ToolsSection(services, projectId);
        Scm = new ScmCardSection(services, projectId);
        Hooks = new HooksSection(services, projectId);
        Servers = new SharedServerSection(services, projectId);
        Window = new WindowPicker(services.Host, () =>
        {
            _ = Serving.LoadAsync();
            _ = Tools.LoadAsync();
            _ = Scm.LoadAsync();
        });
        Show(route);
    }

    /// <summary>The window the figures cover (agents' calls, context hits, providers' and scm_ calls).</summary>
    public WindowPicker Window { get; }

    public ServingSection Serving { get; }
    public ToolsSection Tools { get; }
    public ScmCardSection Scm { get; }
    public HooksSection Hooks { get; }
    public SharedServerSection Servers { get; }
    public ObservableCollection<TabItem> Sections { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsServing))]
    public partial bool ShowsTools { get; private set; }

    public bool ShowsServing => !ShowsTools;

    public void Start()
    {
        foreach (var section in new SectionViewModel[] { Serving, Tools, Scm, Hooks, Servers })
        {
            section.Follow(_services.Live);
            _ = section.LoadAsync();
        }
    }

    public void Show(Route route)
    {
        ShowsTools = route.Item is "tools";
        Lists.Sync(
            Sections,
            [
                new TabItem("serving", "How harness serves them", Route.ProjectHref(_id, "agents"), 0, !ShowsTools),
                new TabItem("tools", "Tools & providers", Route.ProjectHref(_id, "agents", "tools"), 0, ShowsTools),
            ]
        );
    }

    public void Dispose()
    {
        Window.Dispose();
        Serving.Dispose();
        Tools.Dispose();
        Scm.Dispose();
        Hooks.Dispose();
        Servers.Dispose();
    }
}

/// <summary>
/// How harness serves the project's agents (app.js viewServing): the verdict, the tiles (calls, context hits, read
/// next, knowledge, providers with problems), what to change most severe first, and the problems that stopped.
/// </summary>
public sealed partial class ServingSection(UiServices services, string projectId)
    : SectionViewModel("", projectId, ["activity", "sync", "knowledge"])
{
    private static readonly Dictionary<string, int> Rank = new(StringComparer.Ordinal)
    {
        ["problem"] = 0,
        ["warn"] = 1,
        ["info"] = 2,
    };

    public ObservableCollection<Tile> Tiles { get; } = [];
    public ObservableCollection<FindingItem> Findings { get; } = [];
    public ObservableCollection<FindingItem> Resolved { get; } = [];

    [ObservableProperty]
    public partial string Verdict { get; private set; } = "";

    [ObservableProperty]
    public partial bool VerdictOk { get; private set; }

    [ObservableProperty]
    public partial string FindingsHint { get; private set; } = "";

    public bool HasFindings => Findings.Count > 0;
    public bool HasResolved => Resolved.Count > 0;
    public string ResolvedHead => $"Resolved: {Shell.Plural(Resolved.Count, "problem")} that stopped";

    private static Tile Providers(IEnumerable<ReportFinding> current)
    {
        var names = current
            .Where(f => f.Level is not "info" && f.Provider is { Length: > 0 })
            .Select(f => f.Provider)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return names.Length is 0
            ? new Tile("Providers with problems", "✓ none", "no provider failed or was slow")
            : new Tile(
                "Providers with problems",
                names.Length.ToString(CultureInfo.InvariantCulture),
                $"failing or slow: {string.Join(", ", names)}; see below"
            );
    }

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var days = services.Host.Days;
        var r = await services.Api.ReportAsync(ProjectId!, days, token);
        var context = r.Context;
        var read = context.AfterRead;
        var all = (r.Findings ?? []).Where(f => f.Audience is not "developer").ToArray();
        var stopped = all.Where(f => f.Message.EndsWith(": resolved", StringComparison.Ordinal)).ToArray();
        var current = all.Except(stopped).OrderBy(f => Rank.GetValueOrDefault(f.Level, 2)).ToArray();
        var act = current.Count(f => f.Level is not "info");
        var tools = r.Metrics?.Tools ?? [];
        var calls = tools.Sum(t => t.Calls);
        var clients = tools
            .SelectMany(t => t.Clients ?? [])
            .Distinct(StringComparer.Ordinal)
            .Select(Agents.Client)
            .ToArray();
        var last = tools
            .Select(t => t.LastAt)
            .Where(l => l is { Length: > 0 })
            .Order(StringComparer.Ordinal)
            .LastOrDefault();
        var hooks = r.Metrics?.Hooks?.Events ?? 0;
        VerdictOk = act is 0 && calls > 0;
        Verdict = Judge(act, calls, days);
        Lists.Sync(
            Tiles,
            [
                new Tile(
                    "Agent calls",
                    calls > 0 ? calls.ToString(CultureInfo.InvariantCulture) : "none",
                    calls > 0
                        ? $"from {string.Join(", ", clients)}; the last {Shell.Ago(last)}"
                        : "connect an agent: harness install, then harness doctor"
                ),
                new Tile(
                    "Context hits",
                    context.Changed > 0 ? Overview.Pct(context.HitRate) : "—",
                    context.Changed > 0
                        ? $"per answer · {context.Hits} of {context.Changed} changed files over {context.Calls} answers"
                        : "scored once agents' changes are committed (harness sync)"
                ),
                new Tile(
                    "Read next",
                    read is { Touched: > 0 } ? Overview.Pct(read.HitRate) : "—",
                    ReadNote(read, hooks)
                ),
                new Tile(
                    "Knowledge",
                    $"{r.KnowledgeReads} read",
                    $"{r.KnowledgeWrites} written by agents; {r.Knowledge?.CurrentMemories ?? 0} current memories"
                ),
                // each provider once, however many of its capabilities fail or are slow (TASK-0246)
                Providers(current),
            ]
        );
        FindingsHint =
            $"What harness finds over the last {r.Days} days that you can act on, most severe first, each with what to do.";
        Lists.Sync(Findings, current.Select(f => new FindingItem(f)));
        Lists.Sync(Resolved, stopped.Select(f => new FindingItem(f)));
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(HasResolved));
        OnPropertyChanged(nameof(ResolvedHead));
    }

    private static string Judge(int act, int calls, int days)
    {
        if (act > 0)
        {
            return $"{Shell.Plural(act, "thing")} to change so harness serves your agents better: see below.";
        }
        return calls > 0
            ? "✓ Harness serves your agents; nothing to change."
            : $"No agent called harness in {days} days.";
    }

    private static string ReadNote(AfterRead? read, int hooks)
    {
        if (read is { Touched: > 0 })
        {
            return $"of {read.Touched} files agents read or edited after an answer, {read.Hits} were in it";
        }
        return hooks > 0
            ? "nothing read after an answer yet"
            : "measured with the client hooks (Tools & providers → Hooks)";
    }
}

/// <summary>A provider used here (app.js viewProviders card): kind, pack, command, its calls, what was not called.</summary>
public sealed partial class ProviderCard(ProviderInfo info, int days, UiServices services, string projectId)
    : ObservableObject
{
    private static readonly string[] Derived =
    [
        nameof(Info),
        nameof(Kind),
        nameof(HasCommand),
        nameof(EcosystemsLine),
        nameof(HasPack),
        nameof(PackTag),
        nameof(HasOnly),
        nameof(OnlyLine),
        nameof(IsShared),
        nameof(Summary),
        nameof(Quiet),
        nameof(HasQuiet),
        nameof(HasCheck),
        nameof(IsDegraded),
        nameof(DegradedText),
        nameof(CanIndex),
    ];

    public ProviderInfo Info { get; private set; } = info;

    /// <summary>The card's key across reloads: the provider and the report window its statistics are for.</summary>
    public string Key => KeyOf(Info, days);

    public static string KeyOf(ProviderInfo info, int days) =>
        $"{PackagesCard.Asked(info)}\u0001{days.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// A reload's copy of the provider: the card stays (its Statistics and index folds open or closed as they were)
    /// and shows what changed.
    /// </summary>
    public void Update(ProviderInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (Lists.Same(info, Info, UiJsonContext.Default.ProviderInfo))
        {
            return;
        }
        Info = info;
        foreach (var name in Derived)
        {
            OnPropertyChanged(name);
        }
    }

    public string Kind => KindOf(Info);

    /// <summary>What a provider is: part of harness, or a server of its own speaking either protocol.</summary>
    internal static string KindOf(ProviderInfo info) =>
        info.Type switch
        {
            "harness" => "provider protocol",
            "builtin" => "built-in",
            _ => "MCP",
        };

    /// <summary>The Packages card: the built-in package providers together (TASK-0321).</summary>
    public bool IsPackages => Info.Members.Count > 0;

    /// <summary>The ecosystems the Packages card covers.</summary>
    public string EcosystemsLine =>
        "Package information for agents (package_api) and for Architecture › Packages: "
        + string.Join(", ", Info.Members.Select(PackagesCard.EcosystemOf));

    public bool HasCommand => Info.Command is { Length: > 0 };
    public bool HasPack => Info.Pack is { Length: > 0 };
    public string PackTag => "pack " + Info.Pack;
    public bool HasOnly => OnlyLine.Length > 0;

    public string OnlyLine
    {
        get
        {
            if (IsPackages)
            {
                return string.Join(
                    "; ",
                    Info.Members.Where(m => m.Only.Count > 0)
                        .Select(m => $"{PackagesCard.EcosystemOf(m)} limited to {Limits(m)}")
                );
            }

            return Info.Only.Count > 0 ? "Limited to " + Limits(Info) : "";
        }
    }

    private static string Limits(ProviderInfo info) => string.Join(", ", info.Only.Select(Short));

    public bool IsShared => Info.Shared;

    private IEnumerable<ProviderCapability> Called => (Info.Capabilities ?? []).Where(c => c.Metrics is not null);

    public string Summary
    {
        get
        {
            var calls = Called.Sum(c => c.Metrics!.Calls);
            if (calls is 0)
            {
                return $"not called in {days} days";
            }
            var errors = Called.Sum(c => c.Metrics!.Calls * c.Metrics.ErrorRate);
            return $"{Shell.Plural(calls, "call")} · {Overview.Pct(errors / calls)} failed";
        }
    }

    public string? Quiet
    {
        get
        {
            var caps = Info.Capabilities ?? [];
            if (caps.Count is 0)
            {
                return Info.Type is "harness"
                    ? "Declares its capabilities when started; none called yet."
                    : "No capabilities.";
            }
            var quiet = caps.Where(c => c.Metrics is null).ToArray();
            return quiet.Length > 0
                ? $"Not called in {days} days: "
                    + string.Join(
                        ", ",
                        quiet.Select(c => Short(c.Capability) + (c.Tool is { Length: > 0 } t ? $" ({t})" : ""))
                    )
                : null;
        }
    }

    public bool HasQuiet => Quiet is not null;

    /// <summary>Its calls by query type and result over the window (TASK-0265), asked when Statistics opens.</summary>
    public ProviderStatsViewModel Stats { get; } =
        new(services, projectId, PackagesCard.Asked(info), days, PackagesCard.Ecosystems(info));

    [ObservableProperty]
    public partial bool StatsOpen { get; set; }

    partial void OnStatsOpenChanged(bool value)
    {
        if (value)
        {
            _ = Stats.LoadAsync();
        }
    }

    public bool HasCheck => Info.Check is { Level: not "ok" };

    /// <summary>Most of its calls in the last 24 h failed (TASK-0267): the state, then the dominant error.</summary>
    public bool IsDegraded => DegradedText.Length > 0;

    /// <summary>Its server is older than its newest release (codebase-memory-mcp, TASK-0279): the version and where to get it.</summary>
    public bool HasUpdate => Info.Update is not null;

    public string UpdateText => Info.Update is { } u ? $"{u.Installed} runs here; {u.Latest} is out." : "";

    public string UpdateFix => Info.Update?.Fix ?? "";

    public string DegradedText =>
        IsPackages
            ? string.Join(
                "\n",
                Info.Members.Where(m => m.Degraded is not null)
                    .Select(m => $"{PackagesCard.EcosystemOf(m)}: {Failing(m.Degraded)}")
            )
            : Failing(Info.Degraded);

    private static string Failing(ProviderDegraded? degraded) =>
        degraded is { } d
            ? $"{d.Failures} of {d.Calls} calls in the last 24 h failed. Most often: {d.Error} ({d.ErrorCount}x, last {d.LastAt})"
            : "";

    public bool CanIndex => (Info.Capabilities ?? []).Any(c => c.Capability is "project.overview");

    /// <summary>While loading, or what instead of an overview ("It returned no overview.", the error).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIndexNote))]
    public partial string? IndexNote { get; private set; }

    public bool HasIndexNote => IndexNote is not null;

    /// <summary>Whether <see cref="IndexNote"/> is an error (else a muted note).</summary>
    [ObservableProperty]
    public partial bool IndexFailed { get; private set; }

    /// <summary>The architecture view's notes about it: stale, withheld until the next sync, the provider's errors.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> IndexNotes { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<string> IndexErrors { get; private set; } = [];

    /// <summary>Its lists of counts by kind as bars (app.js overviewBars).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<OverviewBars> IndexBars { get; private set; } = [];

    /// <summary>The whole summary as keys and values (app.js tree()), under Raw.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIndexTree))]
    public partial TreeValue? IndexTree { get; private set; }

    public bool HasIndexTree => IndexTree is not null;

    /// <summary>What the provider has indexed (app.js indexedSection): its project overview, asked on request.</summary>
    [RelayCommand]
    private async Task LoadIndexAsync()
    {
        IndexFailed = false;
        IndexNote = "Asking the provider (starts it; can take a while)…";
        IndexNotes = [];
        IndexErrors = [];
        IndexBars = [];
        IndexTree = null;
        try
        {
            var a = await services.Api.ArchitectureRawAsync(projectId, CancellationToken.None);
            var notes = new List<string>();
            if (
                a.TryGetProperty("stale", out var stale)
                && stale.ValueKind is JsonValueKind.String
                && stale.GetString() is { Length: > 0 } staleNote
            )
            {
                notes.Add(staleNote);
            }
            if (Strings(a, "withheld").Contains(Info.Name))
            {
                notes.Add("Withheld until the next sync (index from another branch).");
            }
            IndexNotes = notes;
            IndexErrors = [.. Strings(a, "errors").Where(e => e.Contains(Info.Name, StringComparison.Ordinal))];
            if (
                a.TryGetProperty("structure", out var structure)
                && structure.ValueKind is JsonValueKind.Object
                && structure.TryGetProperty(Info.Name, out var mine)
                && mine.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            )
            {
                IndexBars = ProviderOverview.Bars(mine);
                IndexTree = ProviderOverview.Tree(mine);
                IndexNote = null;
            }
            else
            {
                IndexNote = "It returned no overview.";
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            IndexFailed = true;
            IndexNote = exception.Message;
        }
    }

    private static IEnumerable<string> Strings(JsonElement answer, string name) =>
        answer.TryGetProperty(name, out var list) && list.ValueKind is JsonValueKind.Array
            ? list.EnumerateArray().Where(e => e.ValueKind is JsonValueKind.String).Select(e => e.GetString()!)
            : [];

    /// <summary>The fix for its check, shown first like Health's (it writes the project's configuration).</summary>
    [RelayCommand]
    private async Task FixAsync()
    {
        using var health = new HealthViewModel(services, projectId);
        await health.FixCommand.ExecuteAsync(
            new CheckItem(Info.Check!.Name, Info.Check.Level, "", [], Info.Check.Fix, true, true, null)
        );
    }

    private static string Short(string capability) =>
        capability.StartsWith("code.", StringComparison.Ordinal) ? capability[5..] : capability;
}

/// <summary>
/// The one card of the built-in package providers serving the project (TASK-0321): they are parts of harness that
/// differ only in the ecosystem they read, and are recorded and configured apart.
/// </summary>
internal static class PackagesCard
{
    /// <summary>The providers with a card, the built-in package providers merged into one in the first one's place.</summary>
    public static IEnumerable<ProviderInfo> Merge(IEnumerable<ProviderInfo> providers)
    {
        var all = providers.ToArray();
        var members = all.Where(IsPackages).ToArray();
        return all.Where(p => !IsPackages(p) || ReferenceEquals(p, members[0]))
            .Select(p => IsPackages(p) ? Card(members) : p);
    }

    /// <summary>The name its statistics are asked by: every package provider's for the Packages card.</summary>
    public static string Asked(ProviderInfo info) =>
        info.Members.Count > 0 ? string.Join(",", info.Members.Select(m => m.Name)) : info.Name;

    public static string EcosystemOf(ProviderInfo info) => info.Ecosystem ?? info.Name;

    /// <summary>The ecosystems by provider name; null for any other card.</summary>
    public static IReadOnlyDictionary<string, string>? Ecosystems(ProviderInfo info) =>
        info.Members.Count > 0 ? info.Members.ToDictionary(m => m.Name, EcosystemOf, StringComparer.Ordinal) : null;

    private static bool IsPackages(ProviderInfo info) => info is { Type: "builtin", Ecosystem.Length: > 0 };

    private static ProviderInfo Card(IReadOnlyList<ProviderInfo> members) =>
        new()
        {
            Name = "Packages",
            Type = "builtin",
            Enabled = true,
            Members = members,
            Capabilities =
            [
                .. members
                    .SelectMany(m => m.Capabilities ?? [])
                    .GroupBy(c => c.Capability, StringComparer.Ordinal)
                    .Select(Capability),
            ],
        };

    /// <summary>A capability with its calls in every ecosystem; it has metrics once one of them was called.</summary>
    private static ProviderCapability Capability(IGrouping<string, ProviderCapability> same)
    {
        var called = same.Select(c => c.Metrics).OfType<CapabilityMetrics>().ToArray();
        var calls = called.Sum(m => m.Calls);
        return new()
        {
            Capability = same.Key,
            Declared = same.Any(c => c.Declared),
            Metrics = calls is 0
                ? null
                : new()
                {
                    Calls = calls,
                    Errors = called.Sum(m => m.Errors),
                    ErrorRate = called.Sum(m => m.Calls * m.ErrorRate) / calls,
                },
        };
    }
}

/// <summary>A provider not used here: why (disabled, or serving other languages).</summary>
public sealed record IdleProvider(ProviderInfo Info)
{
    /// <summary>Equal when the provider reads the same, so a reload keeps the row.</summary>
    public bool Equals(IdleProvider? other) =>
        other is not null && Lists.Same(Info, other.Info, UiJsonContext.Default.ProviderInfo);

    public override int GetHashCode() => Info.Name.GetHashCode(StringComparison.Ordinal);

    public string Kind => ProviderCard.KindOf(Info);
    public string Reason =>
        !Info.Enabled ? "disabled" : (Info.Inactive ?? "").Replace("not used here: ", "", StringComparison.Ordinal);
    public string Languages => string.Join(", ", Info.Languages);
}

/// <summary>An architecture capability no provider adds yet, and what is missing without one.</summary>
public sealed record CoverageRow(string Capability, string Without);

/// <summary>Tools &amp; providers (app.js viewProviders): the providers used here and not, and the architecture evidence.</summary>
public sealed partial class ToolsSection(UiServices services, string projectId)
    : SectionViewModel("", projectId, ["sync"])
{
    public ObservableCollection<ProviderCard> Used { get; } = [];
    public ObservableCollection<IdleProvider> Idle { get; } = [];
    public ObservableCollection<CoverageRow> Missing { get; } = [];

    [ObservableProperty]
    public partial string Hint2 { get; private set; } = "";

    [ObservableProperty]
    public partial string? Complete { get; private set; }

    public bool HasUsed => Used.Count > 0;
    public bool HasIdle => Idle.Count > 0;
    public bool HasMissing => Missing.Count > 0;
    public bool HasArchitecture => HasMissing || Complete is not null;
    public string HealthHref => Route.ProjectHref(ProjectId!, "health");

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var days = services.Host.Days;
        var v = await services.Api.ProvidersAsync(ProjectId!, days, token);
        var providers = v.Providers ?? [];
        Hint2 =
            $"Code providers harness routes agents' questions to, and how they answered over {days} days (project languages: "
            + (v.Languages.Count > 0 ? string.Join(", ", v.Languages) : "none recognized")
            + ").";
        // a provider's card stays across reloads, its folds (Statistics, what it has indexed) as they were
        Lists.Sync(
            Used,
            PackagesCard.Merge(providers.Where(p => p.Enabled && p.Inactive is null)),
            p => ProviderCard.KeyOf(p, days),
            c => c.Key,
            p => new ProviderCard(p, days, services, ProjectId!),
            (c, p) => c.Update(p)
        );
        Lists.Sync(Idle, providers.Where(p => !p.Enabled || p.Inactive is not null).Select(p => new IdleProvider(p)));
        static bool Done(ArchitectureCoverage c) =>
            c.Providers.Count > 0 || (c.Without ?? "").Contains("nothing is missing", StringComparison.Ordinal);
        static string Name(string capability) =>
            capability.Replace("arch.", "", StringComparison.Ordinal).Replace('_', ' ');
        Lists.Sync(
            Missing,
            v.Architecture.Where(c => !Done(c)).Select(c => new CoverageRow(Name(c.Capability), c.Without ?? "—"))
        );
        var served = v.Architecture.Where(Done).ToArray();
        Complete =
            served.Length > 0
                ? "✓ Complete: "
                    + string.Join(
                        ", ",
                        served.Select(c =>
                            Name(c.Capability) + (c.Providers.Count > 0 ? $" ({string.Join(", ", c.Providers)})" : "")
                        )
                    )
                : null;
        foreach (var name in new[] { nameof(HasUsed), nameof(HasIdle), nameof(HasMissing), nameof(HasArchitecture) })
        {
            OnPropertyChanged(name);
        }
    }
}

/// <summary>A candidate connection in the SCM card's picker; "" is automatic.</summary>
public sealed record ScmPick(string Name, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// The project's SCM (app.js scmCard): the connection it uses and how it was chosen, a choice among the connections
/// serving its remote (kept on this machine), a test, and how agents called the scm_ tools. Tokens never reach it.
/// </summary>
public sealed partial class ScmCardSection(UiServices services, string projectId)
    : SectionViewModel("", projectId, ["activity"])
{
    private ScmStats? _stats;
    private ScmExpiry? _expiry;
    private bool _drawing;

    public ObservableCollection<ScmPick> Picks { get; } = [];
    public ObservableCollection<ToolUse> Tools { get; } = [];

    [ObservableProperty]
    public partial ProjectScm? Card { get; private set; }

    [ObservableProperty]
    public partial ScmPick? Pick { get; set; }

    [ObservableProperty]
    public partial ProjectScmTest? Test { get; private set; }

    [ObservableProperty]
    public partial bool Testing { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<DayBar> Bars { get; private set; } = [];

    public bool Configured => Card?.Configured is true;
    public bool NotConfigured => Card is { Configured: false };
    public bool Matched => Card?.Scm?.Status is "matched";
    public bool HasPicker =>
        Card is { } c && (c.Candidates.Count > 1 || c.Choice is not null || c.ConfigName is not null);
    public bool PickerLocked => Card?.ConfigName is not null;
    public bool CanPick => HasPicker && !PickerLocked;

    public string PickNote =>
        Card?.ConfigName is { } name
            ? $"Set by [scm] name = \"{name}\" in this project's .harness/config.toml, which is shared with the team: change it there."
            : "Several connections serve this server; the choice is kept on this machine only.";

    public string TypeTag => Card?.Scm?.Type is { } t ? ScmTypes.Label(t) : "";
    public bool HasType => Card?.Scm?.Type is not null;
    public string Connection => Matched ? $"{Card!.Scm!.Name} · {Card.Scm.Address}" : "";
    public string ProjectLine
    {
        get
        {
            if (!Matched)
            {
                return "";
            }
            var remote = Card!.Scm!.Remote is { } r ? $" from remote {r}" : "";
            return $"Project {Card.Scm.Project}{remote} · {Card.Chosen}";
        }
    }
    public string Reason => Card?.Scm?.Reason ?? "No SCM serves this project.";

    public string Use
    {
        get
        {
            if (_stats is null)
            {
                return "";
            }
            var calls = _stats.Tools.Sum(t => t.Calls);
            return calls > 0
                ? $"{Shell.Plural(calls, "scm_ call")} · {Overview.Pct(_stats.Tools.Sum(t => t.Errors) / (double)calls)} failed"
                : $"not called in {_stats.Days} days";
        }
    }

    public bool HasTools => Tools.Count > 0;
    public string NoTools => _stats is null ? "" : $"Agents have not called the scm_ tools in {_stats.Days} days.";
    public string TestLine
    {
        get
        {
            if (Testing)
            {
                return "Testing…";
            }
            return Test is null
                ? "Not tested yet."
                : new ScmRow(
                    new ScmEntry
                    {
                        Name = "",
                        Type = "",
                        Address = "",
                        LastTest = Test.Test,
                    }
                ).TestLine;
        }
    }
    public bool TestOk => Test?.Test.Ok is true;
    public string? ExpiryLine => ScmRow.Line(_expiry);
    public bool ExpiryWarns => _expiry?.Warn is true;
    public string? ProjectCheck => Test?.Project.Detail;
    public bool ProjectOk => Test?.Project.Level is "ok";
    public string? ProjectFix => Test?.Project.Fix;
    public bool HasProjectCheck => Test is not null;
    public bool HasProjectFix => ProjectFix is { Length: > 0 };

    protected override async Task LoadCoreAsync(CancellationToken token) =>
        Draw(await services.Api.ProjectScmAsync(ProjectId!, services.Host.Days, token));

    partial void OnPickChanged(ScmPick? value)
    {
        if (!_drawing && value is not null)
        {
            _ = ChooseAsync(value.Name);
        }
    }

    partial void OnTestingChanged(bool value) => OnPropertyChanged(nameof(TestLine));

    [RelayCommand]
    private async Task TestAsync()
    {
        Testing = true;
        try
        {
            Test = await services.Api.TestProjectScmAsync(ProjectId!, CancellationToken.None);
            _expiry = Test.Test.Expiry is { Known: true } found ? found : _expiry;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
        finally
        {
            Testing = false;
        }
        Notify();
    }

    private async Task ChooseAsync(string name)
    {
        try
        {
            Draw(await services.Api.ChooseScmAsync(ProjectId!, name, CancellationToken.None));
            services.Toasts.Show(
                name.Length > 0
                    ? $"This project uses SCM {name} on this machine"
                    : "SCM detected from the remotes again"
            );
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }

    private void Draw(ProjectScm card)
    {
        _stats = card.Stats ?? _stats;
        Card = card;
        Test = card.LastTest;
        _expiry = card.Expiry;
        _drawing = true;
        Lists.Sync(
            Picks,
            new[] { new ScmPick("", "Automatic: detect it from the remotes") }.Concat(
                card.Candidates.Select(c => new ScmPick(
                    c.Name,
                    c.Missing
                        ? $"{c.Name} (no longer configured)"
                        : $"{c.Name} · {ScmTypes.Label(c.Type ?? "")} {c.Address} · {c.Token}"
                ))
            )
        );
        Pick = Picks.FirstOrDefault(p => p.Name == (card.Choice ?? ""));
        _drawing = false;
        Lists.Sync(Tools, _stats?.Tools ?? []);
        Bars = DayCharts.Bars(_stats?.Trend);
        Notify();
    }

    private void Notify()
    {
        foreach (
            var name in new[]
            {
                nameof(Configured),
                nameof(NotConfigured),
                nameof(Matched),
                nameof(HasPicker),
                nameof(PickerLocked),
                nameof(CanPick),
                nameof(PickNote),
                nameof(TypeTag),
                nameof(HasType),
                nameof(Connection),
                nameof(ProjectLine),
                nameof(Reason),
                nameof(Use),
                nameof(HasTools),
                nameof(NoTools),
                nameof(TestLine),
                nameof(TestOk),
                nameof(ExpiryLine),
                nameof(ExpiryWarns),
                nameof(ProjectCheck),
                nameof(ProjectOk),
                nameof(ProjectFix),
                nameof(HasProjectCheck),
                nameof(HasProjectFix),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }
}

/// <summary>A client's hook file: which hooks it has, and what is wrong.</summary>
public sealed record HookRow(ClientHook Hook, string Problem)
{
    public string Client => $"{Agents.Client(Hook.Client)} · {Hook.Scope}";
    public string Tool => Hook.Command is { Length: > 0 } ? "✓ tool events" : "○ tool events";
    public bool ToolOn => Hook.Command is { Length: > 0 };
    public bool ShowsSession => Hook.Client is "claude-code";
    public string Session => Hook.Session is { Length: > 0 } ? "✓ session start" : "○ session start";
    public bool SessionOn => Hook.Session is { Length: > 0 };
    public bool HasProblem => Problem.Length > 0;
}

/// <summary>The hooks (app.js hooksSection): the Git sync hooks and the client hooks as their files say, and a week's events.</summary>
public sealed partial class HooksSection(UiServices services, string projectId)
    : SectionViewModel("Hooks", projectId, ["activity"])
{
    public ObservableCollection<HookRow> Clients { get; } = [];
    public ObservableCollection<string> Files { get; } = [];

    [ObservableProperty]
    public partial string GitLine { get; private set; } = "";

    [ObservableProperty]
    public partial bool GitOk { get; private set; }

    [ObservableProperty]
    public partial string EventsLine { get; private set; } = "";

    [ObservableProperty]
    public partial string? Note { get; private set; }

    private string GitWords(HooksAnswer d, int on)
    {
        if (d.GitError is { Length: > 0 } error)
        {
            return error;
        }
        if (GitOk)
        {
            return $"✓ installed ({string.Join(", ", d.Git.Select(g => g.Name))})";
        }
        return on > 0
            ? $"✓ {on} of {d.Git.Count} installed: {string.Join(", ", d.Git.Where(g => !g.Installed).Select(g => g.Name))} missing"
            : "○ not installed: harness hooks install";
    }

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var d = await services.Api.HooksAsync(ProjectId!, token);
        var on = d.Git.Count(g => g.Installed);
        GitOk = on == d.Git.Count && d.Git.Count > 0;
        GitLine = GitWords(d, on);
        Lists.Sync(
            Clients,
            d.Clients.Select(c => new HookRow(
                c,
                c.Error
                    ?? c.Problem
                    ?? (
                        c.Command is not { Length: > 0 }
                        && !d.Clients.Any(o => o.Client == c.Client && o.Command is { Length: > 0 })
                            ? "harness hooks install"
                            : ""
                    )
            ))
        );
        var events = d.Events;
        EventsLine = events is { Events: > 0 }
            ? $"Last event {Shell.Ago(events.LastAt)}: the hooks run."
            : "No events recorded in 7 days: if they are installed, they may not run.";
        Lists.Sync(Files, d.Clients.Select(c => c.Path).Concat(d.GitDir is { } dir ? [dir] : []));
        Note = d.Note;
    }
}
