using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// The page frame (app.js renderProjects/renderMain): the sidebar of workspaces and projects with what waits in each,
/// and the page the address names (Home, a project, a workspace, the machine-wide pages). Navigation goes through the
/// host's history (<see cref="UiHostContext.Navigation"/>); live changes reload the lists (and so the badges and the
/// headers) and the sections that show what changed.
/// </summary>
public sealed record Breadcrumb(string Label, string Href)
{
    public bool IsHome => Href is "#/";
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private IReadOnlyList<ProjectInfo> _projects = [];
    private IReadOnlyList<WorkspaceInfo> _workspaces = [];
    private SidebarOrderAnswer _order = new();
    private bool _loaded;

    /// <summary>The first lists that waited for the projects' states were answered (or failed): the start is over.</summary>
    private bool _started;
    private bool _disposed;

    /// <summary>The list reload running, if any, and whether something changed since it asked for the lists.</summary>
    private Task _reload = Task.CompletedTask;
    private bool _reloadAgain;

    /// <summary>How many times the page's own writes changed <see cref="_order"/>.</summary>
    private int _orderWrites;

    public MainViewModel(UiServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        Services = services;
        Navigation = services.Host.Navigation;
        Services.Live.Applied += Applied;
        Navigation.Changed += Navigated;
        // this page's settings: the theme, and the view a project opens on
        PageSettings.ApplyTheme(services.Host.Preferences);
        Route.DefaultProjectView = PageSettings.ProjectView(services.Host.Preferences);
    }

    public UiServices Services { get; }
    public INavigation Navigation { get; }

    /// <summary>The sidebar's workspaces, each with its first projects.</summary>
    public ObservableCollection<NavWorkspace> Workspaces { get; } = [];

    /// <summary>The sidebar's projects outside any workspace.</summary>
    public ObservableCollection<NavProject> Outside { get; } = [];

    public ObservableCollection<Breadcrumb> Breadcrumbs { get; } = [];

    [ObservableProperty]
    public partial PageViewModel? Page { get; private set; }

    [ObservableProperty]
    public partial Route Route { get; private set; } = Route.Home;

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial bool HasOutside { get; private set; }

    [ObservableProperty]
    public partial string? SidebarEmpty { get; private set; }

    /// <summary>The lists have not been read yet: the sidebar shows the shape of the rows to come.</summary>
    [ObservableProperty]
    public partial bool SidebarLoading { get; private set; } = true;

    /// <summary>The lists were read and there is no workspace.</summary>
    [ObservableProperty]
    public partial bool NoWorkspaces { get; private set; }

    /// <summary>
    /// The project's or workspace's Board, when the page shows it (the page is pinned to the window for it; tests and
    /// the browser's timing look at it).
    /// </summary>
    public BoardViewModel? Board =>
        (Page as ProjectPage)?.Body as BoardViewModel ?? (Page as WorkspacePage)?.Body as BoardViewModel;

    /// <summary>How many times live changes were applied (tests and the spike's measurements count them).</summary>
    public int LiveReloads => Services.Live.Applies;

    /// <summary>
    /// Shows the shell and what the address names, as far as that needs no list; then the sidebar and the page with
    /// every project's name and the states known; then the states, once the server has read them. Live updates follow.
    /// </summary>
    public async Task StartAsync(CancellationToken token)
    {
        Show(Navigation.Current);
        await ShowKnownAsync(token);
        await ReloadListsAsync().WaitAsync(token);
        Services.Live.PropertyChanged += Connected;
        _ = Services.Live.FollowAsync(Services.Api, token);
        _ = WatchUpdatesAsync(token);
    }

    /// <summary>The names at once; if that fails, the lists that follow say why.</summary>
    private async Task ShowKnownAsync(CancellationToken token)
    {
        try
        {
            var projects = Services.Api.KnownProjectsAsync(token);
            var workspaces = Services.Api.KnownWorkspacesAsync(token);
            var order = SidebarOrderOrNoneAsync(token);
            await Task.WhenAll(projects, workspaces, order);
            // the shell is drawn first: laying out the rows and the page takes several times longer than this answer
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
                () => { },
                Avalonia.Threading.DispatcherPriority.Background,
                token
            );
            Take(await projects, await workspaces);
            _order = await order;
            Show(Navigation.Current);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            // asked for again right away, as after every change
        }
    }

    /// <summary>
    /// The change stream opened. A project the lists said is still being read may have been read before that, and no
    /// change tells it: the lists are asked for again.
    /// </summary>
    private async void Connected(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName == nameof(LiveUpdates.State)
            && Services.Live.IsConnected
            && (!_loaded || _projects.Any(p => p.Live.Checking))
        )
        {
            await ReloadListsAsync();
        }
    }

    /// <summary>Asks for the lists again after they failed.</summary>
    [RelayCommand]
    private Task RetryListsAsync() => ReloadListsAsync();

    /// <summary>A newer harness release is out: the sidebar marks Machine, where Update is.</summary>
    [ObservableProperty]
    public partial bool UpdateAvailable { get; private set; }

    [ObservableProperty]
    public partial string? UpdateTip { get; private set; }

    /// <summary>
    /// Asks harness ui whether a newer release exists now and every hour after (it asks GitHub at most once a day);
    /// a failure leaves the mark as it was.
    /// </summary>
    private async Task WatchUpdatesAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var info = await Services.Api.UpdateAsync(token);
                UpdateAvailable = info.Newer is true;
                UpdateTip = UpdateAvailable ? $"harness {info.Latest} is available (you have {info.Current})" : null;
            }
            catch (Exception exception)
                when (exception is HarnessApiException or HttpRequestException or System.Text.Json.JsonException)
            {
                // no answer: the mark stays as it was until the next try
            }
            try
            {
                await Task.Delay(TimeSpan.FromHours(1), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Waits, after <see cref="StartAsync"/>, until the first view has loaded: the sections the shown page registered
    /// have their content (or their error), at most <paramref name="cap"/>, after which a slow section shows its own
    /// loading line. The page's sections start loading as its views are built, so the dispatcher runs first.
    /// </summary>
    public async Task SettleAsync(TimeSpan cap, CancellationToken token)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => { },
            Avalonia.Threading.DispatcherPriority.Background,
            token
        );
        while (Services.Live.Loading && waited.Elapsed < cap)
        {
            await Task.Delay(50, token);
        }
    }

    /// <summary>A new workspace (app.js workspaceWizard): its names and projects, reviewed before it is created.</summary>
    [RelayCommand]
    private Task<string?> NewWorkspaceAsync() =>
        Services.Dialogs.ShowAsync(
            new WorkspaceFormDialog(Services, _projects, _workspaces)
            {
                Title = "New workspace",
                Sub = "Repositories searched and reasoned about together.",
                Wide = true,
                AcceptLabel = "Create workspace",
            }
        );

    /// <summary>
    /// Syncs project <paramref name="id"/> (a sidebar row's Sync), whatever page is shown; while its sync runs, asking
    /// again joins it.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SyncProjectAsync(string id) => Services.Syncs.SyncAsync(id);

    /// <summary>Goes to <paramref name="href"/> (a sidebar row, a tab, a link inside a page).</summary>
    [RelayCommand]
    public void Navigate(string href) => Navigation.Go(href);

    [RelayCommand]
    private Task ShowEvidenceAsync(string location) => OpenEvidenceAsync([location], 0);

    [RelayCommand]
    private Task CompareEvidenceAsync(FindingRow row) => OpenComparisonAsync(row, 2);

    [RelayCommand]
    private Task CompareThreeEvidenceAsync(FindingRow row) => OpenComparisonAsync(row, 3);

    private Task OpenComparisonAsync(FindingRow row, int count)
    {
        var span = row.Finding.Kind is "repeated-sequence"
            ? (row.Finding.Why ?? "")
                .Split('\n')
                .Skip(1)
                .Count(line => line.Length > 0 && !line.StartsWith("They differ", StringComparison.Ordinal))
            : 0;
        return OpenEvidenceAsync(row.Finding.Evidence.Take(count).ToArray(), span);
    }

    private async Task OpenEvidenceAsync(string[] locations, int span)
    {
        var endpoint = Route.Page is "workspace"
            ? $"/api/workspaces/{Uri.EscapeDataString(Route.Workspace ?? "")}/snippet"
            : $"/api/projects/{Uri.EscapeDataString(Route.Id ?? "")}/snippet";
        var dialog = new EvidenceDialog
        {
            Title = locations.Length > 1 ? "Compare source" : "Source evidence",
            Full = true,
            HasCancel = false,
            AcceptLabel = "Close",
        };
        var shown = Services.Dialogs.ShowAsync(dialog);
        await dialog.LoadAsync(Services, endpoint, locations, span);
        await shown;
    }

    /// <summary>Changes this browser's theme, keeping Machine's picker in sync when it is open.</summary>
    [RelayCommand]
    private void SelectTheme(string theme)
    {
        var selected = PageSettings.Themes.FirstOrDefault(choice => choice.Value == theme);
        if (selected is null)
        {
            return;
        }
        if (Page is MachinePage machine)
        {
            machine.Theme = selected;
        }
        else
        {
            Services.Host.Preferences.Set("theme", selected.Value);
            PageSettings.ApplyTheme(Services.Host.Preferences);
        }
    }

    /// <summary>Takes a live change directly (a host or test), as if it came from the stream.</summary>
    public void Changed(LiveChange change) => Services.Live.Changed(change);

    public void Dispose()
    {
        _disposed = true;
        Services.Live.Applied -= Applied;
        Services.Live.PropertyChanged -= Connected;
        Navigation.Changed -= Navigated;
        _pages.Dispose();
    }

    private void Navigated(object? sender, EventArgs e) => Show(Navigation.Current);

    private async void Applied(object? sender, LiveAppliedEventArgs e)
    {
        var change = e.Change;
        // a project's summary changes with everything but its agents' activity
        if (
            change.All
            || change.Registry
            || change.Workspaces
            || change.Kinds.Values.Any(kinds => kinds.Any(k => k is not "activity"))
        )
        {
            await ReloadListsAsync();
        }
        Services.Host.LiveReloaded?.Invoke();
    }

    /// <summary>
    /// Loads the lists and shows the page with them, one reload at a time (the server may need long for each): asked
    /// while one runs, it is joined, and one more follows it for everything that changed meanwhile. So an older answer
    /// never comes after a newer one. Completes when the lists are current, or their failure is shown.
    /// </summary>
    private Task ReloadListsAsync()
    {
        if (!_reload.IsCompleted)
        {
            _reloadAgain = true;
            return _reload;
        }
        return _reload = RunAsync();

        async Task RunAsync()
        {
            do
            {
                _reloadAgain = false;
                await LoadListsAsync(CancellationToken.None);
                if (_disposed)
                {
                    return;
                }
                Show(Navigation.Current);
            } while (_reloadAgain);
        }
    }

    private async Task LoadListsAsync(CancellationToken token)
    {
        var orderWrites = _orderWrites;
        try
        {
            var projects = Services.Api.ProjectsAsync(token);
            var workspaces = Services.Api.WorkspacesAsync(token);
            var order = SidebarOrderOrNoneAsync(token);
            // all three answered, or failed, before anything is taken: the next reload never overlaps this one
            await Task.WhenAll(projects, workspaces, order);
            Take(await projects, await workspaces);
            // an order saved since this was asked for is newer than the answer
            if (orderWrites == _orderWrites)
            {
                _order = await order;
            }
            Error = null;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Error = exception.Message;
        }
        SidebarLoading = !_loaded && Error is null;
        _started = true;
    }

    private void Take(IReadOnlyList<ProjectInfo> projects, IReadOnlyList<WorkspaceInfo> workspaces)
    {
        _projects = [.. projects.OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)];
        _workspaces = [.. workspaces.OrderBy(w => w.DisplayName, StringComparer.OrdinalIgnoreCase)];
        _loaded = true;
        SidebarLoading = false;
    }

    private void UpdateBreadcrumbs(Route route)
    {
        var crumbs = new List<Breadcrumb> { new("Home", "#/") };
        if (route.Page is "project")
        {
            var project = _projects.FirstOrDefault(p => p.Id == route.Id);
            crumbs.Add(new Breadcrumb(project?.DisplayName ?? route.Id, Route.ProjectHref(route.Id)));
            var label = Route.ProjectViews.FirstOrDefault(view => view.View == route.View).Label ?? route.View;
            crumbs.Add(new Breadcrumb(label, Route.ProjectHref(route.Id, route.View)));
        }
        else if (route.Page is "workspace")
        {
            var workspace = _workspaces.FirstOrDefault(w => w.Name == route.Workspace);
            crumbs.Add(new Breadcrumb(workspace?.DisplayName ?? route.Workspace, Route.WorkspaceHref(route.Workspace)));
            var label = Route.WorkspaceViews.FirstOrDefault(view => view.View == route.View).Label ?? route.View;
            crumbs.Add(new Breadcrumb(label, Route.WorkspaceHref(route.Workspace, route.View)));
        }
        else if (route.Page is not "home")
        {
            var label = route.Page switch
            {
                "knowledge" => "Your knowledge",
                "machine" => "Machine",
                "search" => "Search",
                "docs" => "Docs",
                _ => route.Page,
            };
            crumbs.Add(new Breadcrumb(label, route.Href));
        }
        Lists.Sync(Breadcrumbs, crumbs);
    }

    /// <summary>Shows <paramref name="route"/>: the same page is kept and told the new view, so its header stays.</summary>
    private void Show(Route route)
    {
        if (route.Moved)
        {
            Navigation.Replace(route.Href);
            return;
        }
        Route = route;
        UpdateBreadcrumbs(route);
        Sidebar(route);
        if (!_loaded && route.Page is "project" or "workspace" or "home")
        {
            Page = Error is null ? new LoadingPage() : null;
            return;
        }
        ShowPage(route);
        OnPropertyChanged(nameof(Board));
        if (_started && Services.Host.PageSettled is { } settled)
        {
            _ = ReportSettledAsync(route.Href, settled);
        }
    }

    private void ShowPage(Route route)
    {
        switch (route.Page)
        {
            case "project":
                ShowProject(route);
                break;
            case "workspace":
                ShowWorkspace(route);
                break;
            case "knowledge":
                Page = _pages.Find("knowledge") ?? Keep("knowledge", new UserKnowledgePage(Services));
                break;
            case "machine":
                Page = _pages.Find("machine") ?? Keep("machine", new MachinePage(Services));
                break;
            case "search":
                ShowSearch(route);
                break;
            case "docs":
                ShowDocs(route);
                break;
            default:
                ShowHome(route);
                break;
        }
    }

    private void ShowProject(Route route)
    {
        if (_projects.FirstOrDefault(p => p.Id == route.Id) is not { } project)
        {
            Page = new MessagePage($"Project {route.Id} is not registered on this machine.");
            return;
        }
        if (_pages.Find("project:" + project.Id) is ProjectPage kept)
        {
            kept.Update(project, route);
            kept.Show(route);
            Page = kept;
            return;
        }
        Keep("project:" + project.Id, new ProjectPage(Services, project, route));
    }

    private void ShowWorkspace(Route route)
    {
        if (_workspaces.FirstOrDefault(w => w.Name == route.Workspace) is not { } workspace)
        {
            Page = new MessagePage($"There is no workspace {route.Workspace} on this machine.");
            return;
        }
        if (_pages.Find("workspace:" + workspace.Name) is WorkspacePage open)
        {
            open.Update(workspace, _projects, route);
            Page = open;
            return;
        }
        Keep("workspace:" + workspace.Name, new WorkspacePage(Services, workspace, _projects, route));
    }

    private void ShowSearch(Route route)
    {
        if (_pages.Find("search") is SearchPage search)
        {
            search.Show(route);
            Page = search;
            return;
        }
        Keep("search", new SearchPage(Services, route));
    }

    private void ShowDocs(Route route)
    {
        if (_pages.Find("docs") is DocsPage docs)
        {
            _ = docs.ShowAsync(route);
            Page = docs;
            return;
        }
        Keep("docs", new DocsPage(Services, route));
    }

    private void ShowHome(Route route)
    {
        if (_pages.Find("home") is not HomePage home)
        {
            home = new HomePage(Services) { NewWorkspaceCommand = NewWorkspaceCommand };
            Keep("home", home);
        }
        home.Update(_projects, _workspaces, route);
        Page = home;
    }

    /// <summary>How long a page's sections are given to load before it is reported settled anyway (measurements).</summary>
    public static readonly TimeSpan SettleCap = TimeSpan.FromSeconds(15);

    /// <summary>Tells the host once the page shown for <paramref name="href"/> has loaded, if it is still shown.</summary>
    private async Task ReportSettledAsync(string href, Action<string> settled)
    {
        await SettleAsync(SettleCap, CancellationToken.None);
        if (Route.Href == href)
        {
            settled(href);
        }
    }

    /// <summary>How many pages are kept built for a quick return (TASK-0018).</summary>
    public const int KeptPageCount = 4;

    private readonly Recent<PageViewModel> _pages = new(KeptPageCount);

    /// <summary>The pages kept built, the shown one among them, for the page frame to keep their controls.</summary>
    public System.Collections.ObjectModel.ObservableCollection<object> KeptPages => _pages.Kept;

    /// <summary>Shows a new page and keeps it for a quick return; the oldest kept page beyond the few is disposed.</summary>
    private PageViewModel Keep(string key, PageViewModel page)
    {
        _pages.Add(key, page);
        Page = page;
        return page;
    }

    /// <summary>The sidebar's first projects of a workspace (app.js NAV_CAP).</summary>
    public const int NavCap = 8;

    /// <summary>The preference keeping whether a workspace's projects show (app.js store "ws-open." + name: "1" or "0").</summary>
    public static string FoldKey(string workspace) => "ws-open." + workspace;

    /// <summary>
    /// A workspace's card with its fold: open as last chosen, else (app.js) open when it is small or the page is in it.
    /// </summary>
    private void ShowCard(NavWorkspace card, WorkspaceInfo w, Route route)
    {
        card.Show(w, _projects, route, NavCap, MemberOrder(w.Id));
        var stored = Services.Host.Preferences.Get(FoldKey(w.Name));
        card.Fold.IsOpen = stored is "1" or "0"
            ? stored is "1"
            : card.Count <= NavCap
                || (route.Page is "workspace" && route.Workspace == w.Name)
                || (route.Page is "project" && w.Members.Any(m => m.ProjectId == route.Id));
    }

    private NavProject Row(string id) => new(id, Services.Syncs.For(id));

    /// <summary>Shows or hides a workspace's projects in the sidebar and remembers it.</summary>
    [RelayCommand]
    private void ToggleWorkspace(NavWorkspace workspace)
    {
        var open = !workspace.Fold.IsOpen;
        Services.Host.Preferences.Set(FoldKey(workspace.Name), open ? "1" : "0");
        workspace.Fold.IsOpen = open;
    }

    private void Sidebar(Route route)
    {
        var view = route.Page is "project" ? route.View : "";
        Services.Syncs.Show(_projects);
        NavWorkspace.Follow(Workspaces, ArrangedWorkspaces(), Row, (card, w) => ShowCard(card, w, route));
        NavProject.Follow(Outside, ArrangedOutside(), route, view, Row);
        HasOutside = Outside.Count > 0;
        HasOrder =
            _order.Workspaces.Count > 0 || _order.Projects.Count > 0 || _order.Members.Values.Any(ids => ids.Count > 0);
        NoWorkspaces = _loaded && _workspaces.Count is 0;
        SidebarEmpty =
            _loaded && _projects.Count is 0
                ? "No projects registered yet. 'harness init' in a repository registers it."
                : null;
    }
}

/// <summary>What the host (browser page, desktop window, test) tells the shared UI about where it runs.</summary>
public sealed class UiHostContext
{
    /// <summary>The harness ui address, ending with '/'.</summary>
    public required Uri Server { get; init; }

    /// <summary>The page's history: the address bar in the browser, in memory on the desktop and in tests.</summary>
    public INavigation Navigation { get; init; } = new InMemoryNavigation();

    /// <summary>What this page keeps for its user (the report window, the last visits).</summary>
    public Services.IPreferences Preferences { get; init; } = new Services.InMemoryPreferences();

    /// <summary>
    /// The last visit each page started from in this page's life (app.js visitFrom): a live redraw or a return keeps
    /// the time the visit began from, while the stored one moves on to now.
    /// </summary>
    public Dictionary<string, string> Visits { get; } = new(StringComparer.Ordinal);

    /// <summary>How long a shared server is given to change state after Restart or Stop (1.5 s).</summary>
    public TimeSpan SessionSettle { get; init; } = TimeSpan.FromMilliseconds(1500);

    /// <summary>What the page remembers for its life (app.js state): the Work section last shown.</summary>
    public Dictionary<string, string> Remembered { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the user asked for reduced motion (the browser's prefers-reduced-motion); null: not known.</summary>
    public Func<bool>? ReducedMotion { get; init; }

    private readonly TaskCompletionSource _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The host covers the UI with its own startup screen until <see cref="Uncover"/> (the browser's splash), so
    /// motion meant to be seen (the rings' fill) waits for <see cref="Shown"/>. Other hosts show the UI at once.
    /// </summary>
    public bool Covered { get; init; }

    /// <summary>Completes once the UI can be seen: at once, or when a covering host takes its screen away.</summary>
    public Task Shown => Covered ? _shown.Task : Task.CompletedTask;

    /// <summary>The covering startup screen is going away: what waited to be seen may start.</summary>
    public void Uncover() => _shown.TrySetResult();

    /// <summary>
    /// The window, in days, of the reports and trends: the "days" preference the window picker sets
    /// (<see cref="ReportWindow"/>); a missing value, or one the picker does not offer, is 30.
    /// </summary>
    public int Days => ReportWindow.Days(Preferences.Get("days"));

    /// <summary>Raised when <see cref="SetDays"/> changes the window: what shows the report reloads.</summary>
    public event EventHandler? DaysChanged;

    /// <summary>Keeps <paramref name="days"/> as the window and tells the pages that show it; the same window does nothing.</summary>
    public void SetDays(int days)
    {
        if (days == Days || !ReportWindow.Offered(days))
        {
            return;
        }
        Preferences.Set("days", days.ToString(System.Globalization.CultureInfo.InvariantCulture));
        DaysChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The UI's own page (its links open there in a new tab).</summary>
    public Uri? Page { get; init; }

    /// <summary>The address of <paramref name="href"/> (a hash) on the new UI's page.</summary>
    public Uri PageLink(string href) => new(Page ?? new Uri(Server, "next/"), href);

    /// <summary>Called after each reload a live change caused.</summary>
    public Action? LiveReloaded { get; init; }

    /// <summary>
    /// Called with a page's address once it is shown and its sections have finished their first load (the browser's
    /// per-page timing, TASK-0226); null: nobody measures.
    /// </summary>
    public Action<string>? PageSettled { get; init; }

    /// <summary>Called once a project's Board has been loaded and drawn (first-load timing).</summary>
    public Action? BoardShown { get; init; }

    /// <summary>A task's page in the current JavaScript UI (opened from a card's id).</summary>
    public string TaskLink(string projectId, string taskId) =>
        new Uri(Server, $"#/p/{Uri.EscapeDataString(projectId)}/work/tasks/{Uri.EscapeDataString(taskId)}").ToString();

    /// <summary>Where the current (JavaScript) harness ui shows <paramref name="route"/>, for views not ported yet.</summary>
    public Uri Current(Route route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return new Uri(Server, route.Href);
    }
}
