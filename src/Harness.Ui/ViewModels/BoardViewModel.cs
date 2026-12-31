using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DynamicData;
using DynamicData.Binding;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>A choice in one of the Board's pickers: the value the server takes and what the user reads.</summary>
public sealed record Choice(string Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A Board picker's change: the one choice made; the others stay null.</summary>
public sealed record BoardPick
{
    public string? Sort { get; init; }
    public int? HideDoneDays { get; init; }
    public string? Blueprint { get; init; }
}

/// <summary>
/// A task as the Board places it: what its card shows and its place in its column (the server's order). A record,
/// so a reload's diff (SourceCache.EditDiff) sees which tasks really changed.
/// </summary>
public sealed record BoardItem(
    string Id,
    string Status,
    int Order,
    string Title,
    string Priority,
    string Type,
    string? BlueprintId,
    string? BlueprintText,
    string? BlueprintColor,
    string Project = "",
    string? ProjectName = null,
    string? ProjectColor = null
)
{
    /// <summary>
    /// The card's key: its id on a project's Board; on a workspace's, its project and id, since two members may use
    /// the same task id.
    /// </summary>
    public string Key => Project.Length is 0 ? Id : Project + "\u0001" + Id;
}

/// <summary>
/// A project's Board, or a workspace's: one column per status, sorted and filtered by the server (TaskBoard). The
/// tasks live in a SourceCache keyed by project and id: a reload applies only the differences, so unchanged cards keep
/// their controls, scroll position and text selection. Changing a picker saves this machine's choice for the project
/// (or workspace) and reloads. It is a section like any other (loading, its error with Retry, live updates of its
/// tasks); a card's id opens the task's dialog. A workspace's Board shows every member's tasks, each card naming its
/// project in the project's colour, and picks any set of members instead of a blueprint.
/// </summary>
public sealed partial class BoardViewModel : SectionViewModel, Controls.IHoverIntent
{
    private static readonly string[] ProjectKinds = ["tasks"];
    private static readonly string[] WorkspaceKinds = ["tasks", "workspaces", "registry"];

    private static readonly Dictionary<string, string> SortLabels = new(StringComparer.Ordinal)
    {
        ["priority"] = "Priority",
        ["id"] = "Id",
        ["name"] = "Name",
        ["created"] = "Created",
        ["changed"] = "Last changed",
    };

    private readonly UiServices _services;
    private readonly Func<string, string, string> _taskLink;
    private readonly SourceCache<BoardItem, string> _items = new(item => item.Key);
    private bool _applying;
    private IReadOnlyList<string>? _wantedProjects;
    private bool _savingProjects;
    private int _projectPicks;

    /// <summary>A project's Board; <paramref name="taskLink"/> gives a task's address by its id.</summary>
    public BoardViewModel(UiServices services, string projectId, Func<string, string> taskLink)
        : base("", projectId, ProjectKinds)
    {
        ArgumentNullException.ThrowIfNull(taskLink);
        _services = services;
        _taskLink = (_, id) => taskLink(id);
        ProjectFilter = new(PickProjects);
    }

    private BoardViewModel(UiServices services, string workspace, Func<string, string, string> taskLink)
        : base("", null, WorkspaceKinds)
    {
        _services = services;
        Workspace = workspace;
        _taskLink = taskLink;
        ProjectFilter = new(PickProjects);
    }

    /// <summary>
    /// A workspace's Board: every member's tasks; <paramref name="taskLink"/> gives a task's address by its project
    /// and id.
    /// </summary>
    public static BoardViewModel ForWorkspace(
        UiServices services,
        string workspace,
        Func<string, string, string> taskLink
    ) => new(services, workspace, taskLink);

    /// <summary>The workspace's short name on a workspace's Board; null on a project's.</summary>
    public string? Workspace { get; }

    public bool IsWorkspace => Workspace is not null;
    public bool IsProject => Workspace is null;

    /// <summary>A workspace's Board follows a change to any member's tasks.</summary>
    public override bool AnyProject => IsWorkspace;

    public ObservableCollection<BoardColumnViewModel> Columns { get; } = [];
    public ObservableCollection<Choice> Sorts { get; } = [];
    public ObservableCollection<Choice> HideDoneOptions { get; } = [];
    public ObservableCollection<Choice> Blueprints { get; } = [];

    /// <summary>A workspace Board's member picker.</summary>
    public ProjectFilterViewModel ProjectFilter { get; }

    /// <summary>The saving of the members picked, and the reload after it.</summary>
    public Task SavingProjects { get; private set; } = Task.CompletedTask;

    /// <summary>A workspace Board's members that could not be read, and why (empty when all could).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadable))]
    public partial string Unreadable { get; private set; } = "";

    public bool HasUnreadable => Unreadable.Length > 0;

    [ObservableProperty]
    public partial Choice? Sort { get; set; }

    [ObservableProperty]
    public partial Choice? HideDone { get; set; }

    [ObservableProperty]
    public partial Choice? Blueprint { get; set; }

    /// <summary>A card pointed at (TASK-0019): its project's tasks and its sessions are read ahead of a click.</summary>
    public IDisposable? Intend(object? parameter)
    {
        if (parameter is not string key)
        {
            return null;
        }
        var item = _items.Lookup(key);
        if (!item.HasValue)
        {
            return null;
        }
        var project = item.Value.Project.Length > 0 ? item.Value.Project : ProjectId;
        return project is null ? null : _services.TaskDetails.Prefetch(project, item.Value.Id);
    }

    /// <summary>A card's id (its key): the task's dialog, as Work › Tasks opens it, in the task's own project.</summary>
    [RelayCommand]
    private async Task OpenTaskAsync(string key)
    {
        var item = _items.Lookup(key);
        var project = item.HasValue && item.Value.Project.Length > 0 ? item.Value.Project : ProjectId!;
        var id = item.HasValue ? item.Value.Id : key;
        var where = item.HasValue && item.Value.ProjectName is { } name ? $"{name} · " : "";
        await _services.Dialogs.ShowAsync(
            new TaskDialog(_services, project, id)
            {
                Title = item.HasValue ? $"{id} · {item.Value.Title}" : id,
                Sub =
                    where
                    + (
                        item.HasValue && item.Value.BlueprintId is { } blueprint
                            ? $"In blueprint {blueprint}"
                            : "Without a blueprint"
                    ),
                Wide = true,
                HasCancel = false,
                AcceptLabel = "Close",
                Preview = item.HasValue
                    ? new TaskPreview(item.Value.Status, item.Value.Priority, item.Value.Type)
                    : null,
            }
        );
    }

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        if (Workspace is { } workspace)
        {
            var picks = _projectPicks;
            var board = await _services.Api.WorkspaceBoardAsync(workspace, token);
            // read before the latest pick was saved, it would undo the pick: the reload after the save shows it
            if (picks == _projectPicks && !_savingProjects)
            {
                Apply(board);
            }
        }
        else
        {
            Apply(await _services.Api.BoardAsync(ProjectId!, token));
        }
    }

    /// <summary>Shows <paramref name="board"/>: pickers set to its settings without saving them back.</summary>
    public void Apply(BoardResponse board)
    {
        _applying = true;
        try
        {
            Same(Sorts, board.Sorts.Select(s => new Choice(s, SortLabels.GetValueOrDefault(s, s))));
            Same(
                HideDoneOptions,
                board.HideDoneDaysOptions.Select(d => new Choice(Text(d), d is 1 ? "1 day" : Text(d) + " days"))
            );
            Same(
                Blueprints,
                [
                    new Choice("", "all blueprints"),
                    .. board.Blueprints.Select(b => new Choice(
                        b.Id,
                        b.Title is { Length: > 0 } t ? $"{b.Id} · {t}" : b.Id
                    )),
                    new Choice("—", "no blueprint"),
                ]
            );
            Sort = Sorts.FirstOrDefault(c => c.Value == board.Settings.Sort);
            HideDone = HideDoneOptions.FirstOrDefault(c => c.Value == Text(board.Settings.HideDoneDays));
            Blueprint = Blueprints.FirstOrDefault(c => c.Value == (board.Settings.Blueprint ?? ""));
            ShowColumns(board.Columns.Select(c => c.Status).ToArray());
            Count(board.Columns.Select(c => (c.Status, c.Tasks.Count)));
            var info = board.Blueprints.ToDictionary(b => b.Id, StringComparer.Ordinal);
            // a project's own Board names no project: its cards are keyed by their ids
            Show(
                board.Columns.SelectMany(column =>
                    column.Tasks.Select((task, order) => Item(task, order, info.GetValueOrDefault, "", null))
                )
            );
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>
    /// Shows a workspace's <paramref name="board"/>: pickers set to its settings without saving them back, each card
    /// naming its project in the project's colour (the members' order gives the colours, as on the Tasks list).
    /// </summary>
    public void Apply(WorkspaceBoardResponse board)
    {
        _applying = true;
        try
        {
            Same(Sorts, board.Sorts.Select(s => new Choice(s, SortLabels.GetValueOrDefault(s, s))));
            Same(
                HideDoneOptions,
                board.HideDoneDaysOptions.Select(d => new Choice(Text(d), d is 1 ? "1 day" : Text(d) + " days"))
            );
            Sort = Sorts.FirstOrDefault(c => c.Value == board.Settings.Sort);
            HideDone = HideDoneOptions.FirstOrDefault(c => c.Value == Text(board.Settings.HideDoneDays));
            ProjectFilter.Show(board.Projects, board.Settings.Projects);
            Unreadable = string.Join(
                "; ",
                board.Projects.Where(p => p.Note is { Length: > 0 }).Select(p => $"{p.DisplayName}: {p.Note}")
            );
            ShowColumns(board.Columns.Select(c => c.Status).ToArray());
            Count(board.Columns.Select(c => (c.Status, c.Tasks.Count)));
            var members = board.Projects.Select((p, i) => (p, i)).ToDictionary(x => x.p.Id, StringComparer.Ordinal);
            var info = board.Blueprints.ToDictionary(b => (b.Project ?? "", b.Id));
            Show(
                board.Columns.SelectMany(column =>
                    column.Tasks.Select(
                        (task, order) =>
                        {
                            var project = task.Project ?? "";
                            var member = members.TryGetValue(project, out var m) ? m : default;
                            return Item(
                                task,
                                order,
                                id => info.GetValueOrDefault((project, id)),
                                project,
                                member.p is null ? (project, null) : (member.p.DisplayName, ProjectColors.Of(member.i))
                            );
                        }
                    )
                )
            );
        }
        finally
        {
            _applying = false;
        }
    }

    /// <summary>How many cards of each column are built at once; the rest follow in batches (TASK-0020).</summary>
    public static int FirstCards { get; set; } = 6;

    /// <summary>How many cards a later batch builds.</summary>
    public static int BatchCards { get; set; } = 4;

    /// <summary>The pause between batches: a frame, so the browser paints and takes input between them.</summary>
    public static TimeSpan BatchGap { get; set; } = TimeSpan.FromMilliseconds(16);

    private List<BoardItem> _pending = [];
    private bool _batching;
    private bool _disposed;

    /// <summary>Cards still to be built (tests, timing).</summary>
    public int Pending => _pending.Count;

    /// <summary>
    /// Shows <paramref name="items"/>: the cards already built are updated in place, and of the others only each
    /// column's first <see cref="FirstCards"/> are built now, the rest in batches between frames. On the browser's
    /// interpreter a card costs about 20 ms, so a 92-card Board built at once froze the page for about 3 s
    /// (doc/architecture/ui-performance.md). A reload while batches are still coming plans the rest anew.
    /// </summary>
    private void Show(IEnumerable<BoardItem> items)
    {
        var all = items.ToList();
        var built = _items.Keys.ToHashSet(StringComparer.Ordinal);
        var now = all.Where(i => built.Contains(i.Key) || i.Order < FirstCards).ToList();
        _items.EditDiff(now, EqualityComparer<BoardItem>.Default);
        // row by row across the columns, so every column fills downwards at the same pace
        _pending = [.. all.Where(i => !built.Contains(i.Key) && i.Order >= FirstCards).OrderBy(i => i.Order)];
        OnPropertyChanged(nameof(Pending));
        if (_pending.Count > 0 && !_batching)
        {
            _ = BuildRestAsync();
        }
    }

    private async Task BuildRestAsync()
    {
        _batching = true;
        try
        {
            while (_pending.Count > 0)
            {
                await Task.Delay(BatchGap);
                if (_disposed)
                {
                    return;
                }
                var batch = _pending.Take(BatchCards).ToList();
                _pending.RemoveRange(0, batch.Count);
                _items.AddOrUpdate(batch);
                OnPropertyChanged(nameof(Pending));
            }
        }
        finally
        {
            _batching = false;
        }
    }

    /// <summary>Each column's count, from the whole answer: right while its cards are still being built.</summary>
    private void Count(IEnumerable<(string Status, int Count)> counts)
    {
        foreach (var (status, count) in counts)
        {
            Columns.FirstOrDefault(c => c.Status == status)?.Total = count;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            foreach (var column in Columns)
            {
                column.Dispose();
            }
            _items.Dispose();
        }
        base.Dispose(disposing);
    }

    partial void OnSortChanged(Choice? value) => Save(value, v => new BoardPick { Sort = v });

    partial void OnHideDoneChanged(Choice? value) =>
        Save(value, v => new BoardPick { HideDoneDays = int.Parse(v, CultureInfo.InvariantCulture) });

    partial void OnBlueprintChanged(Choice? value) => Save(value, v => new BoardPick { Blueprint = v });

    /// <summary>Saves a picker's choice for the project (or workspace) and reloads the Board with it.</summary>
    [RelayCommand]
    private async Task SaveAsync(BoardPick change)
    {
        try
        {
            if (Workspace is { } workspace)
            {
                await _services.Api.SetWorkspaceBoardAsync(
                    workspace,
                    new WorkspaceBoardChange { Sort = change.Sort, HideDoneDays = change.HideDoneDays },
                    CancellationToken.None
                );
            }
            else
            {
                await _services.Api.SetBoardAsync(
                    ProjectId!,
                    new BoardChange
                    {
                        Sort = change.Sort,
                        HideDoneDays = change.HideDoneDays,
                        Blueprint = change.Blueprint,
                    },
                    CancellationToken.None
                );
            }
            await RefreshAsync(force: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            _services.Toasts.Fail("The Board's choice was not saved", exception.Message);
        }
    }

    private void PickProjects(IReadOnlyList<string> projects)
    {
        _projectPicks++;
        _wantedProjects = projects;
        if (!_savingProjects)
        {
            SavingProjects = SaveProjectsAsync();
        }
    }

    /// <summary>
    /// Saves the members picked and reloads. Several picks in a row are saved one after the other, the latest last,
    /// so an earlier one never overtakes it.
    /// </summary>
    private async Task SaveProjectsAsync()
    {
        _savingProjects = true;
        try
        {
            while (_wantedProjects is { } projects)
            {
                _wantedProjects = null;
                await _services.Api.SetWorkspaceBoardAsync(
                    Workspace!,
                    new WorkspaceBoardChange { Projects = projects },
                    CancellationToken.None
                );
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            _wantedProjects = null;
            _services.Toasts.Fail("The Board's choice was not saved", exception.Message);
        }
        finally
        {
            _savingProjects = false;
        }
        // after a failure too: the picker goes back to what is shown
        await RefreshAsync(force: true);
    }

    private void Save(Choice? value, Func<string, BoardPick> change)
    {
        if (!_applying && value is not null)
        {
            _ = SaveCommand.ExecuteAsync(change(value.Value));
        }
    }

    /// <summary>
    /// One column per status, created once and kept by its status: later reloads only change the cards inside them,
    /// and a status that comes or goes adds or removes its own column without rebuilding the others.
    /// </summary>
    private void ShowColumns(string[] statuses)
    {
        foreach (var column in Columns.Where(c => !statuses.Contains(c.Status, StringComparer.Ordinal)).ToArray())
        {
            column.Dispose();
        }
        Lists.Sync(
            Columns,
            statuses,
            s => s,
            c => c.Status,
            s => new BoardColumnViewModel(s, _items.Connect(), _taskLink),
            static (_, _) => { }
        );
    }

    private static BoardItem Item(
        TaskSummary task,
        int order,
        Func<string, BlueprintInfo?> blueprints,
        string project,
        (string Name, string? Color)? member
    )
    {
        var blueprint = task.Blueprint is { } id ? blueprints(id) : null;
        string? text = null;
        if (task.Blueprint is not null)
        {
            text = blueprint?.Title is { Length: > 0 } title ? title : task.Blueprint;
        }
        return new BoardItem(
            task.Id,
            task.Status,
            order,
            task.Title,
            task.Priority,
            task.Type,
            task.Blueprint,
            text,
            blueprint?.Color,
            project,
            member?.Name,
            member?.Color
        );
    }

    /// <summary>Changes only the choices that differ, so a bound picker keeps its state.</summary>
    private static void Same(ObservableCollection<Choice> target, IEnumerable<Choice> items) =>
        Lists.Sync(target, items);

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A status's column: its heading, count and cards. The cards are the Board's SourceCache filtered by status,
/// updated in place and kept in the server's order.
/// </summary>
public sealed partial class BoardColumnViewModel : ObservableObject, IDisposable
{
    private readonly IDisposable _subscription;
    private readonly ReadOnlyObservableCollection<TaskCardViewModel> _cards;

    public BoardColumnViewModel(
        string status,
        IObservable<IChangeSet<BoardItem, string>> items,
        Func<string, string, string> taskLink
    )
    {
        Status = status;
        Label = status.Replace('_', ' ');
        _subscription = items
            .Filter(item => item.Status == status)
            .TransformWithInlineUpdate(
                item => new TaskCardViewModel(item, taskLink(item.Project, item.Id)),
                (card, item) => card.Update(item)
            )
            // never a reset, however many cards go or come at once (picking projects does that): a reset would build
            // every card's control anew and lose the column's scroll position
            .SortAndBind(
                out _cards,
                SortExpressionComparer<TaskCardViewModel>.Ascending(card => card.Order),
                DynamicDataOptions.SortAndBind with
                {
                    ResetThreshold = int.MaxValue,
                }
            )
            .Subscribe();
    }

    public string Status { get; }
    public string Label { get; }
    public string StatusClass => "st-" + Status;
    public string StatusIcon => TaskStates.Icon(Status);
    public ReadOnlyObservableCollection<TaskCardViewModel> Tasks => _cards;

    /// <summary>How many tasks the column has, built or still to come (the Board's answer says).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Count), nameof(IsEmpty), nameof(AccessibleName))]
    public partial int Total { get; set; }

    public int Count => Total;
    public bool IsEmpty => Total is 0;
    public string AccessibleName => $"{Label}: {Count}";

    public void Dispose() => _subscription.Dispose();
}

/// <summary>
/// A task's card: type and id, priority, title, its blueprint's frame and, on a workspace's Board, its project;
/// updated in place on reloads.
/// </summary>
public sealed partial class TaskCardViewModel : ObservableObject
{
    public TaskCardViewModel(BoardItem item, string link)
    {
        Id = item.Id;
        Key = item.Key;
        Link = new Uri(link, UriKind.RelativeOrAbsolute);
        Update(item);
    }

    public string Id { get; }

    /// <summary>The card's key (its project and id): what its id button hands the Board to open.</summary>
    public string Key { get; }

    /// <summary>The project's name on a workspace's Board; null on a project's own.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject), nameof(ProjectTip))]
    public partial string? ProjectName { get; private set; }

    /// <summary>The project's colour (one of the 16) on a workspace's Board.</summary>
    [ObservableProperty]
    public partial string? ProjectColor { get; private set; }

    public bool HasProject => ProjectName is not null;
    public string? ProjectTip => ProjectName is { } name ? "In project " + name : null;
    public Uri Link { get; }

    [ObservableProperty]
    public partial int Order { get; private set; }

    [ObservableProperty]
    public partial string Title { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PriorityTip), nameof(PriorityIcon))]
    public partial string Priority { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TypeIcon), nameof(TypeClass))]
    public partial string Type { get; private set; } = "";

    [ObservableProperty]
    public partial string? BlueprintId { get; private set; }

    /// <summary>The blueprint's title, else its id; null without a blueprint.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBlueprint))]
    public partial string? BlueprintText { get; private set; }

    /// <summary>The blueprint's colour name (one of the 16), or null for the neutral frame.</summary>
    [ObservableProperty]
    public partial string? BlueprintColor { get; private set; }

    public bool HasBlueprint => BlueprintText is not null;
    public string PriorityTip => Priority + " priority";

    /// <summary>The type's mark (app.js typeMark): its icon, in its own colour (ty-&lt;type&gt;).</summary>
    public string TypeIcon => TaskStates.TypeIcon(Type);

    public string TypeClass => "ty-" + TaskStates.TypeIcon(Type);
    public string PriorityIcon => "p-" + Priority;

    /// <summary>Takes a reload's values; only those that changed notify, so only they redraw.</summary>
    public void Update(BoardItem item)
    {
        Order = item.Order;
        Title = item.Title;
        Priority = item.Priority;
        Type = item.Type;
        BlueprintId = item.BlueprintId;
        BlueprintText = item.BlueprintText;
        BlueprintColor = item.BlueprintColor;
        ProjectName = item.ProjectName;
        ProjectColor = item.ProjectColor;
    }
}

/// <summary>
/// The colour a workspace gives each member on its Board and Tasks list: the blueprint colours in order, by the
/// member's place in the workspace, so a project keeps its colour while the members stay the same.
/// </summary>
public static class ProjectColors
{
    public static string Of(int index) =>
        TaskStates.Colors[((index % TaskStates.Colors.Count) + TaskStates.Colors.Count) % TaskStates.Colors.Count];
}
