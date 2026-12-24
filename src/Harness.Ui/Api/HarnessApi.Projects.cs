namespace Harness.Ui.Api;

/// <summary>The projects and workspaces areas: the lists the shell and Home draw from.</summary>
public sealed partial class HarnessApi
{
    public async Task<IReadOnlyList<ProjectInfo>> ProjectsAsync(CancellationToken token) =>
        (await GetAsync("api/projects", UiJsonContext.Default.ProjectList, token)).Projects;

    public async Task<IReadOnlyList<WorkspaceInfo>> WorkspacesAsync(CancellationToken token) =>
        (await GetAsync("api/workspaces", UiJsonContext.Default.WorkspaceList, token)).Workspaces;

    /// <summary>
    /// The projects at once, each with its state as last read, or "checking": the start shows their names with it.
    /// </summary>
    public async Task<IReadOnlyList<ProjectInfo>> KnownProjectsAsync(CancellationToken token) =>
        (await GetAsync("api/projects?wait=0", UiJsonContext.Default.ProjectList, token)).Projects;

    /// <summary>The workspaces at once, waiting for no project's state.</summary>
    public async Task<IReadOnlyList<WorkspaceInfo>> KnownWorkspacesAsync(CancellationToken token) =>
        (await GetAsync("api/workspaces?wait=0", UiJsonContext.Default.WorkspaceList, token)).Workspaces;

}
