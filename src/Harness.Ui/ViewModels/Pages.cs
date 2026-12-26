using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// A project's row in the sidebar or a workspace card (app.js navProject): its name, state shape and badge. One row
/// stays for the project and is told what changed, so it keeps its controls and its place while states arrive.
/// </summary>
public sealed partial class NavProject(string id, ProjectSync? sync = null, ProjectLanguage? language = null)
    : ObservableObject
{
    public string Id { get; } = id;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Mark))]
    public partial string Name { get; private set; } = "";

    [ObservableProperty]
    public partial string Href { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateIcon), nameof(NothingWaiting))]
    public partial string StateKind { get; private set; } = "checking";

    /// <summary>Its state in words, with why it cannot be read.</summary>
    [ObservableProperty]
    public partial string StateWords { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWaiting), nameof(NothingWaiting), nameof(WaitingTip))]
    public partial int Waiting { get; private set; }

    [ObservableProperty]
    public partial bool Current { get; private set; }

    [ObservableProperty]
    public partial string ContextLine { get; private set; } = "";

    [ObservableProperty]
    public partial string AgentLine { get; private set; } = "";

    /// <summary>The project's language badge on Home; the same object for the project's whole life on the page.</summary>
    public ProjectLanguage Lang { get; } = language ?? ProjectLanguage.None;

    /// <summary>Its sync (why it is not synced, a sync running); the same object for the project's whole life on the page.</summary>
    public ProjectSync Sync { get; } = sync ?? ProjectSync.None;

    public string Language => Lang.Text;
    public bool HasLanguage => Lang.HasText;
    public string Mark => ProjectInfo.MarkFor(Name);
    public string MarkColor => ProjectInfo.MarkColorFor(Id);
    public bool HasWaiting => Waiting > 0;

    /// <summary>Known to have nothing waiting (not while it is still being read).</summary>
    public bool NothingWaiting => Waiting is 0 && StateKind is not "checking";

    public string WaitingTip => $"{Waiting} waiting for you: proposals, failing checks or unreadable state";
    public string StateIcon => Shell.StateIcon(StateKind);

    /// <summary>Takes the project's newer list entry, and whether <paramref name="route"/> is on it.</summary>
    public void Show(ProjectInfo p, Route route, string view)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(route);
        Name = p.DisplayName;
        Href = Route.ProjectHref(p.Id, view);
        StateKind = p.Live.Kind;
        StateWords = p.Live.Tip;
        Waiting = p.Waiting;
        Current = route.Page is "project" && route.Id == p.Id;
        ContextLine =
            p.Live.ContextAnswers30d > 0
                ? $"{Overview.Pct(p.Live.ContextHitRate30d)} context hits"
                : "Context hits: N/A";
        AgentLine = p.LastMcp is { Length: > 0 } at ? "Agents " + Shell.Ago(at) : "Agents: N/A";
    }

    /// <summary>Makes <paramref name="rows"/> show <paramref name="projects"/>: a project's row stays its row.</summary>
    public static void Follow(
        ObservableCollection<NavProject> rows,
        IEnumerable<ProjectInfo> projects,
        Route route,
        string view,
        Func<string, NavProject> create
    ) =>
        Lists.Sync(
            rows,
            projects,
            p => p.Id,
            row => row.Id,
            p =>
            {
                var row = create(p.Id);
                row.Show(p, route, view);
                return row;
            },
            (row, p) => row.Show(p, route, view)
        );
}

/// <summary>
/// A project's language badge on Home (its stack's badge or language), filled in when the stack answers. One per
/// project, shared by the project's cards: the answer reaches only the badge's binding (a new language once replaced
/// whole workspace cards, TASK-0225).
/// </summary>
public sealed partial class ProjectLanguage : ObservableObject
{
    /// <summary>No language known (the sidebar and other places that never show one).</summary>
    public static ProjectLanguage None { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasText))]
    public partial string Text { get; set; } = "";

    public bool HasText => Text.Length > 0;
}

/// <summary>Whether a workspace's projects show in the sidebar (app.js ws-open.&lt;name&gt;).</summary>
public sealed partial class WorkspaceFold : ObservableObject
{
    [ObservableProperty]
    public partial bool IsOpen { get; set; } = true;
}

/// <summary>How many of a collapsed workspace's projects are in a state (app.js nsum): the state's glyph and the count.</summary>
public sealed record ProjectStateCount(string Kind, int Count)
{
    public string Icon => Shell.StateIcon(Kind);
    public string Words => $"{Count} {Shell.StateWord(Kind)}";
}

/// <summary>
/// A workspace in the sidebar or on Home: its name and badge, and its first projects (at most 8, app.js NAV_CAP). One
/// card stays for the workspace, and its members' rows in it, while their states arrive and change.
/// </summary>
public sealed partial class NavWorkspace(string name, Func<string, NavProject> row) : ObservableObject
{
    private static readonly string[] Kinds = ["bad", "warn", "stale", "ok"];

    public string Name { get; } = name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleName))]
    public partial string Title { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWaiting))]
    public partial int Waiting { get; private set; }

    [ObservableProperty]
    public partial bool Current { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMore), nameof(MoreText))]
    public partial int MoreCount { get; private set; }

    /// <summary>All its projects, shown or not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountTip), nameof(MoreText))]
    public partial int Count { get; private set; }

    public ObservableCollection<NavProject> Members { get; } = [];

    /// <summary>Whether its projects show (the sidebar's toggle); Home's cards leave it open.</summary>
    public WorkspaceFold Fold { get; } = new();

    /// <summary>Its projects by state, the worst first, for the collapsed row; one still being read is not counted.</summary>
    public ObservableCollection<ProjectStateCount> States { get; } = [];

    public string Href => Route.WorkspaceHref(Name);
    public string ToggleName => $"Show or hide the projects of {Title}";
    public string CountTip => Shell.Plural(Count, "project");
    public bool HasWaiting => Waiting > 0;
    public bool HasMore => MoreCount > 0;
    public string MoreText => $"All {Count} projects →";
    public string MoreHref => Route.WorkspaceHref(Name, "members");

    /// <summary>
    /// Takes the workspace's newer entry: its first <paramref name="cap"/> projects by name, or in the sidebar's
    /// <paramref name="order"/> (past the cap, those waiting and the current one are kept), and how many more there are.
    /// </summary>
    public void Show(
        WorkspaceInfo w,
        IReadOnlyList<ProjectInfo> projects,
        Route route,
        int cap,
        IReadOnlyList<string>? order = null
    )
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(route);
        var members = w
            .Members.Select(m => projects.FirstOrDefault(p => p.Id == m.ProjectId))
            .OfType<ProjectInfo>()
            .ToArray();
        var byName = SidebarOrdering.Arrange(members, p => p.Id, p => p.DisplayName, order);
        var keep = members
            .OrderByDescending(p => p.Waiting)
            .ThenByDescending(p => p.Id == route.Id)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(cap)
            .Select(p => p.Id)
            .ToHashSet(StringComparer.Ordinal);
        var shown = members.Length <= cap ? [.. byName] : byName.Where(p => keep.Contains(p.Id)).ToArray();
        Title = w.DisplayName;
        Waiting = members.Sum(p => p.Waiting);
        Current = route.Page is "workspace" && route.Workspace == w.Name;
        Count = members.Length;
        MoreCount = members.Length - shown.Length;
        NavProject.Follow(Members, shown, route, route.Page is "project" ? route.View : "", row);
        Lists.Sync(
            States,
            Kinds
                .Select(kind => new ProjectStateCount(kind, members.Count(p => p.Live.Kind == kind)))
                .Where(c => c.Count > 0)
        );
    }

    /// <summary>Makes <paramref name="cards"/> show <paramref name="workspaces"/>: a workspace's card stays its card.</summary>
    public static void Follow(
        ObservableCollection<NavWorkspace> cards,
        IEnumerable<WorkspaceInfo> workspaces,
        Func<string, NavProject> row,
        Action<NavWorkspace, WorkspaceInfo> show
    )
    {
        ArgumentNullException.ThrowIfNull(show);
        Lists.Sync(
            cards,
            workspaces,
            w => w.Name,
            card => card.Name,
            w =>
            {
                var card = new NavWorkspace(w.Name, row);
                show(card, w);
                return card;
            },
            show
        );
    }
}

/// <summary>A tab of a page's views (app.js projectHead/workspaceHead): its badge, red for Health's failing checks.</summary>
public sealed record TabItem(string View, string Label, string Href, int Badge, bool Selected, bool Bad = false)
{
    public bool HasBadge => Badge > 0;
}

/// <summary>A number on Home (app.js tile()).</summary>
public sealed record Tile(string Label, string Value, string Note);

/// <summary>What the shell shows: one of these, by the DataTemplate of its type.</summary>
public abstract class PageViewModel : ObservableObject, IDisposable
{
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing) { }
}

/// <summary>The page's place while the project or workspace it shows is not known yet: the lists are being read.</summary>
public sealed class LoadingPage : PageViewModel;

/// <summary>A message instead of a page: an unknown project or workspace (app.js's texts), with a link Home.</summary>
public sealed class MessagePage(string message) : PageViewModel
{
    public string Message { get; } = message;
}

/// <summary>A page or view that is not in the new UI yet, with a link to it in the current one.</summary>
public sealed class PlaceholderPage(string title, string task, Uri current) : PageViewModel
{
    public string Title { get; } = title;
    public string Note { get; } = $"Not in the new UI yet ({task}).";
    public Uri Current { get; } = current;
}

/// <summary>Home (app.js renderHome): the tiles, the workspaces' cards and the projects outside workspaces.</summary>
public sealed partial class HomePage : PageViewModel
{
    private readonly UiServices? _services;
    private readonly Dictionary<string, ProjectLanguage> _languages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _asked = new(StringComparer.Ordinal);

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2213:Disposable fields should be disposed",
        Justification = "Outstanding stack reads release this gate after the page closes."
    )]
    private readonly SemaphoreSlim _stackGate = new(4);
    private bool _disposed;

    public HomePage(UiServices? services = null)
    {
        _services = services;
        if (services is not null)
        {
            Activity = new ActivityViewModel(services, null);
            Activity.Follow(services.Live);
            _ = Activity.LoadAsync();
        }
    }

    public ActivityViewModel? Activity { get; }

    /// <summary>Opens the new workspace wizard.</summary>
    public System.Windows.Input.ICommand? NewWorkspaceCommand { get; init; }

    public ObservableCollection<Tile> Tiles { get; } = [];
    public ObservableCollection<NavWorkspace> WorkspaceCards { get; } = [];
    public ObservableCollection<NavProject> Outside { get; } = [];

    [ObservableProperty]
    public partial bool HasWorkspaces { get; private set; }

    [ObservableProperty]
    public partial string OutsideTitle { get; private set; } = "Projects";

    [ObservableProperty]
    public partial string? OutsideEmpty { get; private set; }

    public void Update(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<WorkspaceInfo> workspaces, Route route)
    {
        var inWorkspace = workspaces
            .SelectMany(w => w.Members.Select(m => m.ProjectId))
            .ToHashSet(StringComparer.Ordinal);
        var knowledge = projects.Sum(p => p.Live.KnowledgeWaiting);
        var work = projects.Sum(p => p.Live.WorkProposals);
        var failing = projects.Count(p => p.Live.ChecksFailed > 0 || p.Live.Unreadable);
        var checking = projects.Count(p => p.Live.Checking);
        var waiting = projects.Where(p => p.Waiting > 0).ToArray();
        var states = new[] { ("bad", "unreadable"), ("warn", "needs a fix"), ("stale", "stale index") }
            .Select(k => (Count: projects.Count(p => p.Live.Kind == k.Item1), Word: k.Item2))
            .Where(k => k.Count > 0)
            .Select(k => $"{k.Count} {k.Word}")
            .Concat(checking > 0 ? [$"{checking} still being read"] : [])
            .ToArray();
        // nothing is known to wait, or to fail, only once every project has been read
        string Nothing(string words) => checking > 0 ? Shell.BeingRead(checking) : words;
        Lists.Sync(
            Tiles,
            [
                new("Projects", Text(projects.Count), states.Length > 0 ? string.Join(" · ", states) : "all healthy"),
                new(
                    "Waiting for you",
                    Text(waiting.Sum(p => p.Waiting)),
                    waiting.Length > 0
                        ? $"in {Shell.Plural(waiting.Length, "project")}: the badges in the sidebar"
                        : Nothing("nothing waiting")
                ),
                new(
                    "Proposals to review",
                    Text(knowledge + work),
                    knowledge + work > 0 ? $"{knowledge} knowledge · {work} tasks" : Nothing("nothing waiting")
                ),
                new(
                    "Failing checks",
                    Text(failing),
                    failing > 0
                        ? $"{Shell.Plural(failing, "project")} with a failing check or unreadable state"
                        : Nothing("every project passes 'harness doctor'")
                ),
            ]
        );
        NavWorkspace.Follow(WorkspaceCards, workspaces, Row, (card, w) => card.Show(w, projects, route, 6));
        HasWorkspaces = workspaces.Count > 0;
        var outside = projects.Where(p => !inWorkspace.Contains(p.Id)).ToArray();
        NavProject.Follow(Outside, outside, route, "", Row);
        if (_services is not null)
        {
            // each project's stack once: Add is false for a project already asked
            foreach (var id in projects.Where(p => p.Live.State == "ok" && _asked.Add(p.Id)).Select(p => p.Id))
            {
                _ = LoadLanguageAsync(id, LanguageOf(id));
            }
        }
        OutsideTitle = HasWorkspaces ? "Projects outside workspaces" : "Projects";
        OutsideEmpty = null;
        if (outside.Length is 0)
        {
            OutsideEmpty =
                projects.Count > 0
                    ? "Every project is in a workspace."
                    : "No projects registered yet. 'harness init' in a repository registers it.";
        }
    }

    private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);

    private NavProject Row(string id) => new(id, language: LanguageOf(id));

    /// <summary>The project's badge, the same object for each of its cards.</summary>
    private ProjectLanguage LanguageOf(string id)
    {
        if (!_languages.TryGetValue(id, out var language))
        {
            language = new ProjectLanguage();
            _languages[id] = language;
        }
        return language;
    }

    /// <summary>Reads the project's stack (a few at a time) and fills its badge alone: no card is rebuilt.</summary>
    private async Task LoadLanguageAsync(string id, ProjectLanguage language)
    {
        await _stackGate.WaitAsync();
        try
        {
            if (_disposed)
            {
                return;
            }
            var stack = (await _services!.Api.StackAsync(id, CancellationToken.None)).Stack;
            language.Text = stack?.Badge ?? stack?.Language ?? "";
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            // A missing stack leaves the card's language unavailable without holding up Home.
        }
        finally
        {
            _stackGate.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            Activity?.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// A project's page (app.js projectHead/projectBody): its header (name, rename, short name to copy, where it lives,
/// what it belongs to, its code's state) and tabs, then the chosen view, or why the view cannot be shown.
/// </summary>
public sealed partial class ProjectPage : PageViewModel
{
    private readonly UiServices _services;

    public ProjectPage(UiServices services, ProjectInfo project, Route route)
    {
        _services = services;
        Id = project.Id;
        Project = project;
        Sync = services.Syncs.For(project.Id);
        Sync.Show(project);
        Show(route);
        _ = LoadStackAsync();
    }

    public string Id { get; }

    public string HealthHref => Route.ProjectHref(Id, "health");

    /// <summary>Its sync: the notice while it is not synced, a sync running or one that failed.</summary>
    public ProjectSync Sync { get; }

    /// <summary>Syncs the project (joins its sync already running, from the sidebar or Health).</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SyncNowAsync() => _services.Syncs.SyncAsync(Id);

    [ObservableProperty]
    public partial ProjectStack? Stack { get; private set; }

    private async Task LoadStackAsync()
    {
        try
        {
            Stack = (await _services.Api.StackAsync(Id, CancellationToken.None)).Stack;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Stack = null;
        }
    }

    public ObservableCollection<TabItem> Tabs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(Copy),
        nameof(ShortNote),
        nameof(Facts),
        nameof(HasFacts),
        nameof(Detail),
        nameof(CanRetry)
    )]
    public partial ProjectInfo Project { get; private set; }

    [ObservableProperty]
    public partial string View { get; private set; } = "overview";

    [ObservableProperty]
    public partial object? Body { get; private set; }

    /// <summary>The name agents and commands use for it: its short name, else its folder's name.</summary>
    public string Copy => Project.Name is { Length: > 0 } name ? name : Project.Folder;

    /// <summary>The short name, when it is not the folder's.</summary>
    public string? ShortNote =>
        Project.Name is { Length: > 0 } name && name != Project.Folder ? $"short name {name}" : null;

    /// <summary>One line of what changes: branch and commit, last sync, agents' last call.</summary>
    public string Facts
    {
        get
        {
            var facts = new List<string>();
            if (Project.Live.Branch is { } branch)
            {
                var commit = Project.Live.Commit is { Length: >= 7 } c ? $" {c[..7]}" : "";
                facts.Add($"⎇ {branch}{commit}");
            }
            if (Project.Live.SyncedAt is { } synced)
            {
                facts.Add($"↻ synced {Shell.Ago(synced)}");
            }
            if (Project.LastMcp is { } mcp)
            {
                var clients = Project.Clients.Count > 0 ? $" · {string.Join(", ", Project.Clients)}" : "";
                facts.Add($"agents {Shell.Ago(mcp)}{clients}");
            }
            return string.Join("  ·  ", facts);
        }
    }

    public bool HasFacts => Facts.Length > 0;

    /// <summary>Why its state is not known: still being read, or what failed.</summary>
    public string? Detail => Project.Live.Detail;

    /// <summary>Its state cannot be read: the reason is shown with Retry.</summary>
    public bool CanRetry => Project.Live.Unreadable;

    /// <summary>Has the server read the project again: its entry in the lists follows, here and in the sidebar.</summary>
    [RelayCommand]
    private void RetryState() => _services.Live.Refresh(Id, LiveKinds.All);

    /// <summary>The project's newer list entry (a rename, a live change) without leaving the view.</summary>
    public void Update(ProjectInfo project, Route route)
    {
        var before = Project.Live;
        Project = project;
        Sync.Show(project);
        if (before.Checking && project.Live.Unreadable)
        {
            // its views were opened before anything was known of it, and could load nothing
            Body = null;
            _bodies.Dispose();
        }
        if (Stack is null && !before.State.Equals("ok", StringComparison.Ordinal) && project.Live.State is "ok")
        {
            _ = LoadStackAsync();
        }
        (Body as OverviewViewModel)?.Update(project);
        (Body as WorkViewModel)?.Update(project, route);
        (Body as KnowledgeViewModel)?.Update(project, route);
        Lists.Sync(Tabs, TabsOf(project, route.View));
    }

    /// <summary>Shows <paramref name="route"/>'s view: the same view keeps its body (its scroll, its loaded data).</summary>
    public void Show(Route route)
    {
        Lists.Sync(Tabs, TabsOf(Project, route.View));
        if (View == route.View && Body is not null && (Body is not UnreadableBody || !Readable(route)))
        {
            (Body as WorkViewModel)?.Show(route);
            (Body as KnowledgeViewModel)?.Show(route);
            (Body as AgentsViewModel)?.Show(route);
            (Body as ArchitectureViewModel)?.Show(route);
            return;
        }
        View = route.View;
        if (!Readable(route))
        {
            Body = new UnreadableBody(Route.ProjectHref(Id, "health"));
            return;
        }
        if (_bodies.Find(route.View) is { } kept)
        {
            // a view shown a moment ago: its controls are kept too (KeptContent); it follows the address and the project
            (kept as OverviewViewModel)?.Update(Project);
            (kept as WorkViewModel)?.Update(Project, route);
            (kept as KnowledgeViewModel)?.Update(Project, route);
            (kept as WorkViewModel)?.Show(route);
            (kept as KnowledgeViewModel)?.Show(route);
            (kept as AgentsViewModel)?.Show(route);
            (kept as ArchitectureViewModel)?.Show(route);
            Body = kept;
            return;
        }
        var body = BodyOf(route);
        _bodies.Add(route.View, body);
        Body = body;
    }

    /// <summary>How many of a page's views are kept built for a quick return (TASK-0018).</summary>
    public const int KeptViewCount = 3;

    private readonly Recent<object> _bodies = new(KeptViewCount);

    /// <summary>The views kept built, the shown one among them, for the page to keep their controls.</summary>
    public ObservableCollection<object> KeptBodies => _bodies.Kept;

    /// <summary>
    /// Whether the view can be shown. While the project is still being read its sections load: the server answers them
    /// once it has read it. Health and Architecture read no project state (Architecture reads the repository's files).
    /// </summary>
    private bool Readable(Route route) =>
        !Project.Live.Unreadable
        || route.View is "health"
        || (route.View is "architecture" && Project.Live.State is not "missing");

    [RelayCommand]
    private async Task RenameAsync()
    {
        var dialog = new RenameDialog(
            _services,
            "project",
            $"api/projects/{Uri.EscapeDataString(Id)}/rename",
            Project.Title ?? "",
            Project.Name ?? "",
            Project.Folder
        )
        {
            Title = "Rename this project",
            Sub = "Only the machine's project registry changes; the repository and its .harness state are untouched.",
            AcceptLabel = "Save",
        };
        await _services.Dialogs.ShowAsync(dialog);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bodies.Dispose();
        }
        base.Dispose(disposing);
    }

    private object BodyOf(Route route)
    {
        if (route.View is "board")
        {
            var board = new BoardViewModel(_services, Id, task => _services.Host.TaskLink(Id, task));
            board.Follow(_services.Live);
            _ = ShowBoardAsync(board);
            return board;
        }
        if (route.View is "health")
        {
            var health = new HealthViewModel(_services, Id);
            health.Follow(_services.Live);
            _ = health.LoadAsync();
            return health;
        }
        if (route.View is "overview")
        {
            var overview = new OverviewViewModel(_services, Project);
            overview.Start();
            return overview;
        }
        if (route.View is "agents")
        {
            var agents = new AgentsViewModel(_services, Id, route);
            agents.Start();
            return agents;
        }
        if (route.View is "knowledge")
        {
            var knowledge = new KnowledgeViewModel(_services, Project, route);
            knowledge.Start();
            return knowledge;
        }
        if (route.View is "work")
        {
            var work = new WorkViewModel(_services, Project, route);
            work.Start();
            return work;
        }
        var architecture = new ArchitectureViewModel(_services, Id, route);
        architecture.Start();
        return architecture;
    }

    private async Task ShowBoardAsync(BoardViewModel board)
    {
        await board.LoadAsync();
        if (_services.Host.BoardShown is { } shown)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(shown, Avalonia.Threading.DispatcherPriority.Background);
        }
    }

    private static IEnumerable<TabItem> TabsOf(ProjectInfo p, string view) =>
        Route.ProjectViews.Select(v => new TabItem(
            v.View,
            v.Label,
            Route.ProjectHref(p.Id, v.View),
            v.View switch
            {
                "knowledge" => p.Live.KnowledgeWaiting,
                "work" => p.Live.WorkProposals,
                "health" => p.Live.ChecksFailed,
                _ => 0,
            },
            v.View == view,
            v.View is "health"
        ));
}

/// <summary>Why a project view is not shown (app.js projectBody): the state cannot be read; Health says why.</summary>
public sealed class UnreadableBody(string healthHref)
{
    public static string Message => "This project's state cannot be read until the problem above is fixed.";
    public string HealthHref { get; } = healthHref;
}

/// <summary>A workspace's page (app.js workspaceHead): its name, rename, workspace:&lt;name&gt; to copy, and tabs.</summary>
public sealed partial class WorkspacePage : PageViewModel
{
    private readonly UiServices _services;
    private WorkspaceContext? _context;

    public WorkspacePage(UiServices services, WorkspaceInfo workspace, IReadOnlyList<ProjectInfo> projects, Route route)
    {
        _services = services;
        Name = workspace.Name;
        Workspace = workspace;
        Update(workspace, projects, route);
    }

    public string Name { get; }
    public ObservableCollection<TabItem> Tabs { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Copy))]
    public partial WorkspaceInfo Workspace { get; private set; }

    [ObservableProperty]
    public partial string Path { get; private set; } = "";

    [ObservableProperty]
    public partial string HealthWords { get; private set; } = "healthy";

    [ObservableProperty]
    public partial string HealthKind { get; private set; } = "ok";

    [ObservableProperty]
    public partial object? Body { get; private set; }

    public string Copy => "workspace:" + Workspace.Name;

    public void Update(WorkspaceInfo workspace, IReadOnlyList<ProjectInfo> projects, Route route)
    {
        Workspace = workspace;
        var members = workspace
            .Members.Select(m => projects.FirstOrDefault(p => p.Id == m.ProjectId))
            .OfType<ProjectInfo>()
            .ToArray();
        var waiting = members.Sum(p => p.Waiting);
        var unavailable =
            workspace.Members.Count
            - members.Length
            + members.Count(p => p.Live.HealthKind == "bad" && p.Live.State != "ok");
        var failures = members.Where(p => p.Live.State == "ok").Sum(p => p.Live.ChecksFailed);
        var unknown = members.Count(p => p.Live.Unreadable && p.Live.HealthKind != "bad");
        var checking = members.Count(p => p.Live.Checking);
        var stale = members.Count(p => p.Live.State == "ok" && p.Live.Stale is { Length: > 0 });
        var warnings = members.Where(p => p.Live.State == "ok").Sum(p => p.Live.ChecksWarned);
        (HealthWords, HealthKind) = (unavailable, failures, unknown, stale, warnings) switch
        {
            (> 0, _, _, _, _) => ($"{Shell.Plural(unavailable, "project")} unavailable", "bad"),
            (_, > 0, _, _, _) => ($"{Shell.Plural(failures, "check")} failing", "bad"),
            (_, _, > 0, _, _) => ($"{Shell.Plural(unknown, "project")} needs attention", "warn"),
            (_, _, _, > 0, _) => ($"{Shell.Plural(stale, "index")} stale", "warn"),
            (_, _, _, _, > 0) => (Shell.Plural(warnings, "warning"), "warn"),
            _ when checking > 0 => (Shell.BeingRead(checking), "checking"),
            _ => ("healthy", "ok"),
        };
        Path =
            $"{Shell.Plural(workspace.Members.Count, "project")}, created {Shell.Ago(workspace.Created)}"
            + (waiting > 0 ? $" · {waiting} waiting for you" : "");
        Lists.Sync(
            Tabs,
            Route.WorkspaceViews.Select(v => new TabItem(
                v.View,
                v.Label,
                Route.WorkspaceHref(workspace.Name, v.View),
                0,
                v.View == route.View
            ))
        );
        _context ??= new WorkspaceContext(_services, workspace, projects);
        _context.Update(workspace, projects);
        Show(route);
    }

    /// <summary>The view the address names: the same view keeps its body and follows the address and the members.</summary>
    private void Show(Route route)
    {
        var context = _context!;
        // the view shown, or one shown a moment ago whose controls are kept too (KeptContent, TASK-0018)
        var existing = ViewOf(Body) == route.View ? Body : _bodies.Find(route.View);
        switch (route.View, existing)
        {
            case ("knowledge", LevelKnowledgeViewModel):
                break;
            case ("overview", WorkspaceOverviewViewModel overview):
                overview.Update();
                break;
            case ("members", WorkspaceMembersViewModel members):
                members.Update();
                break;
            case ("architecture", WorkspaceArchitectureViewModel architecture):
                architecture.Show(route);
                break;
            case ("issues", WorkspaceIssuesViewModel issues):
                issues.Show(route);
                break;
            case ("board", BoardViewModel):
            case ("tasks", WorkspaceTasksViewModel):
                break;
            default:
                existing = Create(route, context);
                _bodies.Add(ViewOf(existing)!, existing);
                break;
        }
        Body = existing;
    }

    /// <summary>How many of a workspace's views are kept built for a quick return (TASK-0018).</summary>
    public const int KeptViewCount = 3;

    private readonly Recent<object> _bodies = new(KeptViewCount);

    /// <summary>The views kept built, the shown one among them, for the page to keep their controls.</summary>
    public ObservableCollection<object> KeptBodies => _bodies.Kept;

    private static string? ViewOf(object? body) =>
        body switch
        {
            LevelKnowledgeViewModel => "knowledge",
            WorkspaceMembersViewModel => "members",
            WorkspaceArchitectureViewModel => "architecture",
            WorkspaceIssuesViewModel => "issues",
            BoardViewModel => "board",
            WorkspaceTasksViewModel => "tasks",
            WorkspaceOverviewViewModel => "overview",
            _ => null,
        };

    private object Create(Route route, WorkspaceContext context)
    {
        switch (route.View)
        {
            case "knowledge":
                var knowledge = new LevelKnowledgeViewModel(
                    _services,
                    "workspace:" + context.Name,
                    "Knowledge for every project of this workspace: it applies to each of them unless a project states otherwise (then the project's own takes precedence)."
                );
                knowledge.Follow(_services.Live);
                _ = knowledge.LoadAsync();
                return knowledge;
            case "members":
                var members = new WorkspaceMembersViewModel(context);
                _ = members.StartAsync();
                return members;
            case "architecture":
                return new WorkspaceArchitectureViewModel(context, route);
            case "issues":
                return new WorkspaceIssuesViewModel(context, route);
            case "board":
                var board = BoardViewModel.ForWorkspace(_services, context.Name, (project, task) =>
                    _services.Host.TaskLink(project, task)
                );
                board.Follow(_services.Live);
                _ = board.LoadAsync();
                return board;
            case "tasks":
                var tasks = new WorkspaceTasksViewModel(_services, context.Name);
                tasks.Follow(_services.Live);
                _ = tasks.LoadAsync();
                return tasks;
            default:
                var overview = new WorkspaceOverviewViewModel(context);
                overview.Start();
                return overview;
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        var dialog = new RenameDialog(
            _services,
            "workspace",
            $"api/workspaces/{Uri.EscapeDataString(Name)}/rename",
            Workspace.Title ?? "",
            Workspace.Name,
            null
        )
        {
            Title = "Rename this workspace",
            Sub = "Only the machine's workspace list changes.",
            AcceptLabel = "Save",
        };
        if (await _services.Dialogs.ShowAsync(dialog) is { Name: { Length: > 0 } renamed } && renamed != Name)
        {
            _services.Host.Navigation.Replace(Route.WorkspaceHref(renamed));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _bodies.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Renaming a project or workspace (app.js renameDialog): its display name and short name, checked as the server
/// checks them, with the changes reviewed before they are saved.
/// </summary>
public sealed partial class RenameDialog : FormDialog<RenameChange>
{
    private readonly UiServices _services;
    private readonly string _path;
    private readonly string _display;
    private readonly string _short;
    private readonly string? _folder;

    public RenameDialog(UiServices services, string what, string path, string display, string shortName, string? folder)
    {
        _services = services;
        _path = path;
        _display = display;
        _short = shortName;
        _folder = folder;
        What = what;
        Display = display;
        Short = shortName;
    }

    public string What { get; }

    [ObservableProperty]
    public partial string Display { get; set; }

    [ObservableProperty]
    public partial string Short { get; set; }

    public string DisplayHint => What is "project" ? _folder ?? "" : _short;

    public string ShortHint => _folder ?? "";

    protected override string? Validate()
    {
        var change = Change();
        var name = Short.Trim();
        var valid = What is "workspace"
            ? System.Text.RegularExpressions.Regex.IsMatch(
                name,
                "^[a-z0-9][a-z0-9._-]{0,63}$",
                System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromSeconds(1)
            )
            : name.Length is 0
                || System.Text.RegularExpressions.Regex.IsMatch(
                    name,
                    "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$",
                    System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromSeconds(1)
                );
        if (!valid)
        {
            return What is "workspace"
                ? "Short name: lower-case letters, digits, '.', '_' or '-'."
                : "Short name: letters, digits, '.', '_' or '-' (empty: the folder's name).";
        }
        return change.Title is null && change.Name is null ? "Nothing changed yet." : null;
    }

    protected override string? Review()
    {
        var change = Change();
        var lines = new List<string>();
        if (change.Title is { } title)
        {
            var before = _display.Length > 0 ? _display : "(none)";
            lines.Add(title.Length > 0 ? $"Display name: {before} → {title}" : $"Display name: {_display} → removed");
        }
        if (change.Name is { } name)
        {
            var before = _short.Length > 0 ? _short : _folder;
            lines.Add($"Short name: {before} → {(name.Length > 0 ? name : _folder)}");
        }
        return string.Join("\n", lines);
    }

    protected override async Task<RenameChange> SendAsync(CancellationToken token)
    {
        var change = Change();
        await _services.Api.PostAsync(_path, change, UiJsonContext.Default.RenameChange, token);
        _services.Toasts.Show("Renamed");
        // names live in the registry (projects.json) or workspaces.json: the shell's lists and what shows them
        var names = What is "workspace" ? new LiveChange { Workspaces = true } : new LiveChange { Registry = true };
        _services.Live.Refresh(names);
        return change;
    }

    private RenameChange Change()
    {
        var title = System.Text.RegularExpressions.Regex.Replace(
            Display.Trim(),
            @"\s+",
            " ",
            System.Text.RegularExpressions.RegexOptions.None,
            TimeSpan.FromSeconds(1)
        );
        var name = Short.Trim();
        return new RenameChange { Title = title != _display ? title : null, Name = name != _short ? name : null };
    }
}
