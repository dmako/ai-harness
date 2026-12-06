using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// A task on a workspace's Tasks list: the row Work › Tasks shows, and the project it belongs to with the project's
/// colour (the same as on the workspace's Board).
/// </summary>
public sealed record WorkspaceTaskRow(TaskRow Task, string Project, string ProjectName, string ProjectColor)
{
    /// <summary>The row's key: its project and id, since two members may use the same task id.</summary>
    public string Key => Project + "\u0001" + Task.Id;

    public string ProjectClass => "bp-" + ProjectColor;
    public string ProjectTip => "In project " + ProjectName;
    public string AccessibleName => $"{ProjectName}: {Task.AccessibleName}";
}

/// <summary>
/// A workspace's Tasks: every member's tasks in one list, each row naming its project. Status chips (the open ones at
/// first) and a project picker narrow it; a row opens the task's dialog in its own project, and the project's tag
/// leads to that project's Work › Tasks. Rows are ordered by status (as Work › Tasks orders its chips), then priority
/// (highest first), then the members' order and the id. Follows live updates of any member's tasks and of the
/// workspace's membership.
/// </summary>
public sealed partial class WorkspaceTasksViewModel : SectionViewModel
{
    private static readonly string[] LiveKinds = ["tasks", "workspaces", "registry"];
    private static readonly string[] PriorityOrder = ["critical", "high", "medium", "low"];

    private readonly UiServices _services;
    private readonly HashSet<string> _statuses = new(TaskStates.Open, StringComparer.Ordinal);
    private WorkspaceTaskList? _list;
    private bool _applying;

    public WorkspaceTasksViewModel(UiServices services, string workspace)
        : base("", null, LiveKinds)
    {
        _services = services;
        Workspace = workspace;
        StatusChips =
        [
            .. TaskStates.All.Select(s => new FilterChip(s, TaskStates.Words(s), 0, StatusToggled)
            {
                On = _statuses.Contains(s),
            }),
        ];
    }

    public string Workspace { get; }

    public override bool AnyProject => true;

    public IReadOnlyList<FilterChip> StatusChips { get; }
    public ObservableCollection<Choice> Projects { get; } = [];
    public ObservableCollection<WorkspaceTaskRow> Rows { get; } = [];

    [ObservableProperty]
    public partial Choice? Project { get; set; }

    /// <summary>Why the list is empty, else null.</summary>
    [ObservableProperty]
    public partial string? Empty { get; private set; }

    /// <summary>The members whose tasks could not be read, and why (empty when all could).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnreadable))]
    public partial string Unreadable { get; private set; } = "";

    public bool HasUnreadable => Unreadable.Length > 0;

    /// <summary>How many tasks are shown, of how many in the workspace.</summary>
    [ObservableProperty]
    public partial string CountText { get; private set; } = "";

    protected override async Task LoadCoreAsync(CancellationToken token) =>
        Apply(await _services.Api.WorkspaceTasksAsync(Workspace, token));

    /// <summary>Shows <paramref name="list"/> through the current filters.</summary>
    public void Apply(WorkspaceTaskList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        _list = list;
        Draw();
    }

    /// <summary>A row pointed at (TASK-0019): its project's tasks and its sessions are read ahead of a click.</summary>
    public IDisposable? Intend(object? parameter) =>
        parameter is WorkspaceTaskRow row ? _services.TaskDetails.Prefetch(row.Project, row.Task.Id) : null;

    /// <summary>A row: the task's dialog, in the task's own project.</summary>
    [RelayCommand]
    private async Task OpenTaskAsync(WorkspaceTaskRow row)
    {
        var task = _list?.Tasks.FirstOrDefault(t => t.Project == row.Project && t.Id == row.Task.Id);
        await _services.Dialogs.ShowAsync(
            new TaskDialog(_services, row.Project, row.Task.Id)
            {
                Title = $"{row.Task.Id} · {row.Task.Title}",
                Sub =
                    $"{row.ProjectName} · "
                    + (task?.Blueprint is { } blueprint ? $"In blueprint {blueprint}" : "Without a blueprint"),
                Wide = true,
                HasCancel = false,
                AcceptLabel = "Close",
                Preview = new TaskPreview(row.Task.Status, row.Task.Priority, row.Task.Type),
            }
        );
    }

    /// <summary>A row's project tag: that project's Work › Tasks.</summary>
    [RelayCommand]
    private void OpenProject(WorkspaceTaskRow row) =>
        _services.Host.Navigation.Go(Route.ProjectHref(row.Project, "work", "tasks"));

    partial void OnProjectChanged(Choice? value)
    {
        if (!_applying)
        {
            Draw();
        }
    }

    private void StatusToggled(FilterChip chip)
    {
        if (chip.On)
        {
            _statuses.Add(chip.Key);
        }
        else
        {
            _statuses.Remove(chip.Key);
        }
        if (!_applying)
        {
            Draw();
        }
    }

    private void Draw()
    {
        if (_list is not { } list)
        {
            return;
        }
        _applying = true;
        try
        {
            var chosen = Project?.Value ?? "";
            Same(
                Projects,
                [new Choice("", "all projects"), .. list.Projects.Select(p => new Choice(p.Id, p.DisplayName))]
            );
            Project = Projects.FirstOrDefault(c => c.Value == chosen) ?? Projects[0];
        }
        finally
        {
            _applying = false;
        }
        var project = Project?.Value ?? "";
        var members = list.Projects.Select((p, i) => (p, i)).ToDictionary(x => x.p.Id, StringComparer.Ordinal);
        var inProject = list.Tasks.Where(t => project.Length is 0 || t.Project == project).ToArray();
        foreach (var chip in StatusChips)
        {
            chip.Count = inProject.Count(t => t.Status == chip.Key);
        }
        var shown = inProject
            .Where(t => _statuses.Contains(t.Status))
            .OrderBy(t => Rank(TaskStates.All, t.Status))
            .ThenBy(t => Rank(PriorityOrder, t.Priority))
            .ThenBy(t => members.TryGetValue(t.Project ?? "", out var m) ? m.i : int.MaxValue)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .Select(t =>
            {
                var member = members.TryGetValue(t.Project ?? "", out var m) ? m : default;
                return new WorkspaceTaskRow(
                    Row(t),
                    t.Project ?? "",
                    member.p?.DisplayName ?? t.Project ?? "",
                    ProjectColors.Of(member.p is null ? 0 : member.i)
                );
            })
            .ToArray();
        Lists.Sync(Rows, shown);
        CountText =
            $"{Shell.Plural(shown.Length, "task")} shown of {list.Tasks.Count} in {Shell.Plural(list.Projects.Count, "project")}";
        Unreadable = string.Join(
            "; ",
            list.Projects.Where(p => p.Note is { Length: > 0 }).Select(p => $"{p.DisplayName}: {p.Note}")
        );
        if (shown.Length > 0)
        {
            Empty = null;
        }
        else
        {
            Empty = list.Tasks.Count is 0
                ? "No member of this workspace has tasks yet."
                : "No task matches these filters.";
        }
    }

    private static int Rank(IReadOnlyList<string> order, string value)
    {
        for (var at = 0; at < order.Count; at++)
        {
            if (order[at] == value)
            {
                return at;
            }
        }
        return order.Count;
    }

    private static TaskRow Row(TaskSummary t)
    {
        var passed = t.Acceptance.Count(c => c.Result is "pass" or "n/a");
        var (left, level) = TaskStates.Lease(t.Claim);
        var lease = left.Length > 0 ? " · " + left : "";
        return new TaskRow(
            t.Id,
            t.Title,
            t.Type,
            t.Priority,
            t.Status,
            t.Claim is { } c ? c.Claimant + lease : null,
            level,
            t.Acceptance.Count > 0 ? $"{passed}/{t.Acceptance.Count}" : "",
            TaskStates.Editable(t),
            Route.ProjectHref(t.Project ?? "", "work", t.Id)
        );
    }

    /// <summary>Replaces <paramref name="target"/>'s items only when they differ, so a bound picker keeps its state.</summary>
    private static void Same(ObservableCollection<Choice> target, IReadOnlyList<Choice> wanted)
    {
        if (target.SequenceEqual(wanted))
        {
            return;
        }
        target.Clear();
        foreach (var item in wanted)
        {
            target.Add(item);
        }
    }
}
