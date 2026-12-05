namespace Harness.Ui.Api;

/// <summary>The tasks and Board area: a project's or workspace's Board and this machine's choices for it.</summary>
public sealed partial class HarnessApi
{
    public Task<BoardResponse> BoardAsync(string projectId, CancellationToken token) =>
        GetAsync($"api/projects/{Uri.EscapeDataString(projectId)}/board", UiJsonContext.Default.BoardResponse, token);

    /// <summary>Saves this machine's Board choices for the project (kept in ui.json, shared by every browser).</summary>
    public Task SetBoardAsync(string projectId, BoardChange change, CancellationToken token) =>
        PostAsync(
            $"api/projects/{Uri.EscapeDataString(projectId)}/board",
            change,
            UiJsonContext.Default.BoardChange,
            token
        );

    /// <summary>A workspace's Board: every member's tasks, each naming its project.</summary>
    public Task<WorkspaceBoardResponse> WorkspaceBoardAsync(string workspace, CancellationToken token) =>
        GetAsync(
            $"api/workspaces/{Uri.EscapeDataString(workspace)}/board",
            UiJsonContext.Default.WorkspaceBoardResponse,
            token
        );

    /// <summary>Saves this machine's Board choices for the workspace (kept in ui.json).</summary>
    public Task SetWorkspaceBoardAsync(string workspace, WorkspaceBoardChange change, CancellationToken token) =>
        PostAsync(
            $"api/workspaces/{Uri.EscapeDataString(workspace)}/board",
            change,
            UiJsonContext.Default.WorkspaceBoardChange,
            token
        );

    /// <summary>Every member's tasks, member by member, each naming its project.</summary>
    public Task<WorkspaceTaskList> WorkspaceTasksAsync(string workspace, CancellationToken token) =>
        GetAsync(
            $"api/workspaces/{Uri.EscapeDataString(workspace)}/tasks",
            UiJsonContext.Default.WorkspaceTaskList,
            token
        );
}
