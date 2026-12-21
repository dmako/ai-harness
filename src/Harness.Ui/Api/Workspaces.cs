using System.Text.Json.Serialization;

namespace Harness.Ui.Api;

// The workspaces area: GET /api/workspaces (WorkspaceStore). Required members are always in the server's answer.

/// <summary>GET /api/workspaces.</summary>
public sealed class WorkspaceList
{
    public required IReadOnlyList<WorkspaceInfo> Workspaces { get; init; }
}

/// <summary>A workspace: projects searched and reasoned about together.</summary>
public sealed class WorkspaceInfo
{
    public required string Id { get; init; }

    /// <summary>The short name (workspace:&lt;name&gt; for agents and commands).</summary>
    public required string Name { get; init; }

    public string? Title { get; init; }
    public string? Created { get; init; }
    public required IReadOnlyList<WorkspaceMember> Members { get; init; }

    [JsonIgnore]
    public string DisplayName => Title is { Length: > 0 } title ? title : Name;
}

public sealed class WorkspaceMember
{
    public required string ProjectId { get; init; }
    public string? Project { get; init; }
    public string? Root { get; init; }
    public string? Title { get; init; }
    public string? State { get; init; }
}

/// <summary>
/// GET and POST /api/sidebar: the sidebar's order, kept on the machine (ui.json): workspace ids, the ids of the
/// projects outside workspaces, and each workspace's member ids by workspace id. What is not listed follows by name.
/// </summary>
public sealed class SidebarOrderAnswer
{
    public IReadOnlyList<string> Workspaces { get; init; } = [];
    public IReadOnlyList<string> Projects { get; init; } = [];
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Members { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
}

/// <summary>POST /api/sidebar: the lists that change (an empty one goes), or Clear for the name order again.</summary>
public sealed class SidebarOrderChange
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Workspaces { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Projects { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Members { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Clear { get; init; }
}
