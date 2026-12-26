using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;

namespace Harness.Ui.ViewModels;

/// <summary>
/// The sidebar's own order (TASK-0262): workspaces, each workspace's members and the projects outside workspaces are
/// placed by dragging (Sidebar.axaml.cs) or with Alt+Up/Down, and a project dragged into, out of or between workspaces
/// joins and leaves them through the same API as the workspace's member edits. The order is kept on the machine
/// (ui.json, GET/POST /api/sidebar), so every browser and the desktop app show the same; Sort by name forgets it.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>The sidebar has an order of its own: Sort by name is offered.</summary>
    [ObservableProperty]
    public partial bool HasOrder { get; private set; }

    /// <summary>The stored order, or none when it cannot be read (the sidebar then shows the name order).</summary>
    private async Task<SidebarOrderAnswer> SidebarOrderOrNoneAsync(CancellationToken token)
    {
        try
        {
            return await Services.Api.SidebarOrderAsync(token);
        }
        catch (Exception exception)
            when (exception is HarnessApiException or HttpRequestException or System.Text.Json.JsonException)
        {
            return new();
        }
    }

    private WorkspaceInfo[] ArrangedWorkspaces() =>
        SidebarOrdering.Arrange(_workspaces, w => w.Id, w => w.DisplayName, _order.Workspaces);

    private ProjectInfo[] ArrangedOutside()
    {
        var inWorkspace = _workspaces
            .SelectMany(w => w.Members.Select(m => m.ProjectId))
            .ToHashSet(StringComparer.Ordinal);
        return SidebarOrdering.Arrange(
            _projects.Where(p => !inWorkspace.Contains(p.Id)),
            p => p.Id,
            p => p.DisplayName,
            _order.Projects
        );
    }

    private IReadOnlyList<string>? MemberOrder(string workspaceId) => _order.Members.GetValueOrDefault(workspaceId);

    /// <summary>A workspace's members in the sidebar's order, every one (the sidebar may show only the first).</summary>
    private string[] ArrangedMembers(WorkspaceInfo workspace) =>
        [
            .. SidebarOrdering
                .Arrange(
                    workspace
                        .Members.Select(m => _projects.FirstOrDefault(p => p.Id == m.ProjectId))
                        .OfType<ProjectInfo>(),
                    p => p.Id,
                    p => p.DisplayName,
                    MemberOrder(workspace.Id)
                )
                .Select(p => p.Id),
        ];

    private WorkspaceInfo? WorkspaceNamed(string? name) =>
        name is null ? null : _workspaces.FirstOrDefault(w => w.Name == name);

    /// <summary>Places the workspace <paramref name="name"/> before <paramref name="before"/> (last when null).</summary>
    public async Task MoveWorkspaceAsync(string name, string? before)
    {
        if (WorkspaceNamed(name) is not { } moved)
        {
            return;
        }
        var order = ArrangedWorkspaces().Select(w => w.Id).ToArray();
        var placed = SidebarOrdering.Place(order, moved.Id, WorkspaceNamed(before)?.Id);
        if (placed.SequenceEqual(order))
        {
            return;
        }
        await SaveAsync(new SidebarOrderChange { Workspaces = placed });
    }

    /// <summary>
    /// Places project <paramref name="id"/> before <paramref name="before"/> (last when null) in workspace
    /// <paramref name="to"/>, or among the projects outside workspaces when it is null. Coming from another workspace
    /// (<paramref name="from"/>) or from outside, it joins <paramref name="to"/>; going outside, it leaves
    /// <paramref name="from"/>, with a toast whose Undo puts it back.
    /// </summary>
    public async Task MoveProjectAsync(string id, string? from, string? to, string? before)
    {
        var source = WorkspaceNamed(from);
        var target = WorkspaceNamed(to);
        if ((from is not null && source is null) || (to is not null && target is null))
        {
            return;
        }
        var targetOrder = target is null ? ArrangedOutside().Select(p => p.Id).ToArray() : ArrangedMembers(target);
        var placed = SidebarOrdering.Place(targetOrder, id, before);
        if (from == to)
        {
            if (placed.SequenceEqual(targetOrder))
            {
                return;
            }
            await SaveAsync(Change(target, placed));
            return;
        }

        var sourceOrder = source is null ? null : ArrangedMembers(source);
        try
        {
            if (target is not null)
            {
                _ = await Services.Api.JoinAsync(target.Name, [id], CancellationToken.None);
            }
            if (source is not null)
            {
                await Services.Api.LeaveAsync(source.Name, id, CancellationToken.None);
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Services.Toasts.Fail("The project was not moved", exception.Message);
            await ReloadListsAsync();
            return;
        }

        await SaveAsync(Change(target, placed));
        if (source is not null && target is null)
        {
            var name = _projects.FirstOrDefault(p => p.Id == id)?.DisplayName ?? id;
            Services.Toasts.Show($"Removed {name} from {source.DisplayName}", "Undo", () =>
                UndoLeaveAsync(source.Name, source.Id, id, sourceOrder!)
            );
        }
    }

    /// <summary>Puts a project dragged out of a workspace back, where it was.</summary>
    private async Task UndoLeaveAsync(string workspace, string workspaceId, string id, string[] order)
    {
        try
        {
            _ = await Services.Api.JoinAsync(workspace, [id], CancellationToken.None);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Services.Toasts.Fail("The project was not put back", exception.Message);
            return;
        }
        await SaveAsync(
            new SidebarOrderChange
            {
                Members = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [workspaceId] = order,
                },
            }
        );
    }

    private static SidebarOrderChange Change(WorkspaceInfo? target, string[] placed) =>
        target is null
            ? new SidebarOrderChange { Projects = placed }
            : new SidebarOrderChange
            {
                Members = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
                {
                    [target.Id] = placed,
                },
            };

    /// <summary>
    /// Moves a row one place up (<paramref name="delta"/> −1) or down (+1) in its list: a workspace among the
    /// workspaces, a project among its workspace's members (<paramref name="workspace"/>) or the projects outside.
    /// </summary>
    public Task MoveByAsync(object row, string? workspace, int delta)
    {
        if (row is NavWorkspace moved)
        {
            var names = ArrangedWorkspaces().Select(w => w.Name).ToList();
            if (!Neighbour(names, moved.Name, delta, out var before))
            {
                return Task.CompletedTask;
            }
            return MoveWorkspaceAsync(moved.Name, before);
        }
        if (row is NavProject project)
        {
            var ids = WorkspaceNamed(workspace) is { } w
                ? ArrangedMembers(w).ToList()
                : ArrangedOutside().Select(p => p.Id).ToList();
            if (!Neighbour(ids, project.Id, delta, out var before))
            {
                return Task.CompletedTask;
            }
            return MoveProjectAsync(project.Id, workspace, workspace, before);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// What to place <paramref name="id"/> before (<paramref name="before"/>, null for the end) to move it by
    /// <paramref name="delta"/>; false when it cannot move that way.
    /// </summary>
    private static bool Neighbour(List<string> ids, string id, int delta, out string? before)
    {
        before = null;
        var at = ids.IndexOf(id);
        var to = at + delta;
        if (at < 0 || to < 0 || to >= ids.Count)
        {
            return false;
        }
        if (delta < 0)
        {
            // up: before the previous one
            before = ids[to];
        }
        else if (to + 1 < ids.Count)
        {
            // down: before the one after the next, or last
            before = ids[to + 1];
        }
        return true;
    }

    /// <summary>Forgets the sidebar's order: workspaces, members and projects by name again.</summary>
    [RelayCommand]
    private Task SortByNameAsync() => SaveAsync(new SidebarOrderChange { Clear = true });

    private async Task SaveAsync(SidebarOrderChange change)
    {
        try
        {
            _order = await Services.Api.SetSidebarOrderAsync(change, CancellationToken.None);
            _orderWrites++;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Services.Toasts.Fail("The sidebar's order was not saved", exception.Message);
        }
        await ReloadListsAsync();
    }
}
