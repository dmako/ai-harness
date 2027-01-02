using System.Text.Json.Nodes;
using Harness.Core.Serialization;
using Harness.Core.Tasks;
using Harness.Core.Web;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;

namespace Harness.Cli.Ui;

/// <summary>
/// A workspace's Board and Tasks: every member's tasks side by side, each naming the project it belongs to. A member
/// whose database cannot be read is listed with a note and contributes no tasks; the others are still shown.
/// </summary>
internal sealed partial class UiReadService
{
    /// <summary>A member's task: the project it belongs to and the task.</summary>
    private sealed record MemberTask(string Project, TaskRecord Task);

    /// <summary>What was read of each member: its tasks and blueprints, or why it could not be read.</summary>
    private sealed record MemberTasks(
        string Id,
        string Name,
        string Title,
        IReadOnlyList<TaskRecord> Records,
        IReadOnlyList<BlueprintProgress> Progress,
        string? Note
    );

    /// <summary>The workspace's Board: one column per status with every member's cards, each naming its project.</summary>
    private JsonNode? WorkspaceBoard(
        Workspace workspace,
        IReadOnlyList<WorkspaceMember> members,
        CancellationToken token
    )
    {
        var (settings, chosen) = Settings.WorkspaceBoard(workspace.Id);
        var read = ReadMemberTasks(workspace, members, token);
        var shown = StillMembers(chosen, workspace);
        var tasks = read.Where(m => shown.Length is 0 || shown.Contains(m.Id, StringComparer.Ordinal))
            .SelectMany(m => m.Records.Select(t => new MemberTask(m.Id, t)))
            .ToArray();
        var columns = TaskBoard.Columns(tasks, t => t.Task, settings, DateTimeOffset.UtcNow);
        var view = BoardView(settings, blueprint: false);
        view["projects"] = shown;
        return UiJson.Node(
            new JsonObjectMap
            {
                ["settings"] = view,
                ["defaults"] = BoardView(Settings.BoardDefaults(), blueprint: false),
                ["sorts"] = TaskBoard.Sorts.ToArray(),
                ["hide_done_days_options"] = TaskBoard.HideDoneDays.ToArray(),
                ["projects"] = read.Select(MemberView).ToArray(),
                ["columns"] = columns
                    .Select(column => new JsonObjectMap
                    {
                        ["status"] = column.Status,
                        ["tasks"] = column.Items.Select(t => WithProject(TaskViews.Task(t.Task), t.Project)).ToArray(),
                    })
                    .ToArray(),
                ["blueprints"] = read.SelectMany(m => m.Progress.Select(b => WithProject(TaskViews.Blueprint(b), m.Id)))
                    .ToArray(),
            }
        );
    }

    /// <summary>
    /// Every member's tasks in one list, member by member in the workspace's order; <c>status</c> (comma-separated)
    /// and <c>project</c> narrow it.
    /// </summary>
    private static JsonNode? WorkspaceTasks(
        Workspace workspace,
        IReadOnlyList<WorkspaceMember> members,
        UiReadRequest request,
        CancellationToken token
    )
    {
        var statuses = Split(request.Parameter("status"));
        if (
            statuses.FirstOrDefault(status => !TaskWorkflow.Statuses.Contains(status, StringComparer.Ordinal)) is
            { } status
        )
        {
            throw new UiRequestException(400, "invalid status " + status);
        }
        var project = request.Parameter("project");
        var read = ReadMemberTasks(workspace, members, token);
        return UiJson.Node(
            new JsonObjectMap
            {
                ["projects"] = read.Select(MemberView).ToArray(),
                ["tasks"] = read.Where(m => project.Length is 0 || m.Id == project)
                    .SelectMany(m =>
                        m.Records.Where(t =>
                                statuses.Length is 0 || statuses.Contains(t.Status, StringComparer.Ordinal)
                            )
                            .Select(t => WithProject(TaskViews.Task(t), m.Id))
                    )
                    .ToArray(),
            }
        );
    }

    /// <summary>
    /// The chosen members that are still in the workspace, in its order; none left (or none chosen) means all.
    /// </summary>
    private static string[] StillMembers(IReadOnlyList<string> chosen, Workspace workspace) =>
        [.. workspace.Members.Where(id => chosen.Contains(id, StringComparer.Ordinal))];

    /// <summary>
    /// Sets a workspace's own Board choices (sort, hide_done_days, projects: an empty list is all of them); what is
    /// not given stays.
    /// </summary>
    private async Task<JsonNode?> SetWorkspaceBoardAsync(string name, JsonObject body, CancellationToken token)
    {
        Workspace workspace;
        try
        {
            workspace = Workspaces.Find(name);
        }
        catch (InvalidOperationException exception)
        {
            throw new UiRequestException(400, exception.Message);
        }
        var fields = new UiWriteBody(body, "sort", "hide_done_days", "projects");
        var projects = fields.OptionalList("projects");
        if (projects?.FirstOrDefault(id => !workspace.Members.Contains(id, StringComparer.Ordinal)) is { } stranger)
        {
            throw new UiRequestException(400, "project " + stranger + " is not a member of this workspace");
        }
        await Settings.SetWorkspaceBoardAsync(
            workspace.Id,
            fields.Optional("sort"),
            fields.Number("hide_done_days"),
            projects,
            token
        );
        var (settings, chosen) = Settings.WorkspaceBoard(workspace.Id);
        var view = BoardView(settings, blueprint: false);
        view["projects"] = StillMembers(chosen, workspace);
        return UiJson.Node(new JsonObjectMap { ["settings"] = view });
    }

    /// <summary>
    /// Each member in the workspace's order with its tasks and blueprints; one the registry no longer knows, or whose
    /// database cannot be opened, with a note instead.
    /// </summary>
    private static List<MemberTasks> ReadMemberTasks(
        Workspace workspace,
        IReadOnlyList<WorkspaceMember> members,
        CancellationToken token
    )
    {
        var known = members.ToDictionary(m => m.Id, StringComparer.Ordinal);
        List<MemberTasks> read = [];
        foreach (var id in workspace.Members)
        {
            if (!known.TryGetValue(id, out var member))
            {
                read.Add(new(id, id, "", [], [], "not registered on this machine"));
                continue;
            }
            if (member.DatabasePath.Length is 0 || !File.Exists(member.DatabasePath))
            {
                read.Add(new(id, member.Name, member.Title, [], [], "not initialized (harness init)"));
                continue;
            }
            try
            {
                using var database = HarnessDatabase.OpenReadOnly(member.DatabasePath);
                var store = new TaskStore(database);
                read.Add(
                    new(
                        id,
                        member.Name,
                        member.Title,
                        store.List(cancellationToken: token),
                        store.Blueprints(token),
                        null
                    )
                );
            }
            catch (Exception exception) when (ReadError(exception))
            {
                // the reason, so a member left out says what to fix instead of only that it was left out
                read.Add(new(id, member.Name, member.Title, [], [], "not readable: " + FirstLine(exception.Message)));
            }
        }
        return read;
    }

    private static string FirstLine(string message) => message.Split('\n')[0].TrimEnd('\r');

    private static JsonObjectMap MemberView(MemberTasks member)
    {
        JsonObjectMap view = new() { ["id"] = member.Id, ["name"] = member.Name };
        if (member.Title.Length > 0)
        {
            view["title"] = member.Title;
        }
        view["tasks"] = member.Records.Count;
        if (member.Note is not null)
        {
            view["note"] = member.Note;
        }
        return view;
    }

    private static Dictionary<string, object?> WithProject(Dictionary<string, object?> view, string project)
    {
        view["project"] = project;
        return view;
    }
}
