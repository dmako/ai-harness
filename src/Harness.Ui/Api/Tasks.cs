using System.Text.Json.Serialization;

namespace Harness.Ui.Api;

// The tasks and Board area: GET/POST /api/projects/{id}/board (UiReadService.Board, TaskViews.Task/Blueprint), and a
// workspace's Board and Tasks: GET/POST /api/workspaces/{name}/board, GET /api/workspaces/{name}/tasks.
// Required members are always in the server's answer.

/// <summary>GET /api/projects/{id}/board: one column per status, sorted and filtered by the server.</summary>
public sealed class BoardResponse
{
    public required BoardSettings Settings { get; init; }
    public required BoardSettings Defaults { get; init; }
    public required IReadOnlyList<string> Sorts { get; init; }
    public required IReadOnlyList<int> HideDoneDaysOptions { get; init; }
    public required IReadOnlyList<BoardColumn> Columns { get; init; }
    public required IReadOnlyList<BlueprintInfo> Blueprints { get; init; }
}

/// <summary>A Board's choices: sort, done-age and blueprint filter ("" all, "—" none; defaults have none).</summary>
public sealed class BoardSettings
{
    public required string Sort { get; init; }
    public required int HideDoneDays { get; init; }
    public string? Blueprint { get; init; }
}

/// <summary>POST /api/projects/{id}/board: what changes; null fields stay.</summary>
public sealed class BoardChange
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sort { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HideDoneDays { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Blueprint { get; init; }
}

public sealed class BoardColumn
{
    public required string Status { get; init; }
    public required IReadOnlyList<TaskSummary> Tasks { get; init; }
}

/// <summary>A task as the Board and lists show it (TaskViews.Task): its definition, state, claim and completion.</summary>
public sealed class TaskSummary
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public string Priority { get; init; } = "medium";
    public string Type { get; init; } = "feature";
    public string? Blueprint { get; init; }
    public string? Goal { get; init; }
    public string? BlockedReason { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<string> Scope { get; init; } = [];
    public IReadOnlyList<string> Validation { get; init; } = [];
    public IReadOnlyList<AcceptanceCriterion> Acceptance { get; init; } = [];
    public IReadOnlyList<Dependency> DependsOn { get; init; } = [];
    public TaskClaim? Claim { get; init; }
    public TaskCompletion? Completion { get; init; }

    /// <summary>The project the task belongs to: only a workspace's Board and Tasks name it.</summary>
    public string? Project { get; init; }
}

/// <summary>An acceptance criterion and how it went: pass, fail, n/a or pending, with its evidence.</summary>
public sealed class AcceptanceCriterion
{
    public required int Index { get; init; }
    public required string Criterion { get; init; }
    public required string Result { get; init; }
    public string? Evidence { get; init; }
}

/// <summary>A task this one waits for, and its state ("project:TASK-1" for another project's).</summary>
public sealed class Dependency
{
    public required string Id { get; init; }
    public string? Status { get; init; }
}

/// <summary>Who holds a task and until when.</summary>
public sealed class TaskClaim
{
    public required string Claimant { get; init; }
    public string? ClaimedAt { get; init; }
    public string? LeaseUntil { get; init; }
}

/// <summary>How a done task was completed: the summary, who, when, the commit and the validation run.</summary>
public sealed class TaskCompletion
{
    public string? Summary { get; init; }
    public string? CompletedBy { get; init; }
    public string? CompletedAt { get; init; }
    public string? Commit { get; init; }
    public IReadOnlyList<CompletionCheck> Checks { get; init; } = [];
}

/// <summary>A validation command a completion reported, and how it went.</summary>
public sealed class CompletionCheck
{
    public required string Command { get; init; }
    public required string Result { get; init; }
    public string? Output { get; init; }
}

/// <summary>
/// A blueprint (TaskViews.Blueprint): its description when the backlog defines it, its colour, and its tasks counted
/// by status.
/// </summary>
public sealed class BlueprintInfo
{
    public required string Id { get; init; }
    public string? Title { get; init; }
    public string? Color { get; init; }
    public bool Defined { get; init; }
    public string? Goal { get; init; }
    public IReadOnlyList<string> Exit { get; init; } = [];
    public string? Notes { get; init; }
    public IReadOnlyDictionary<string, int> Tasks { get; init; } = new Dictionary<string, int>();
    public int Total { get; init; }

    /// <summary>The project the blueprint belongs to: only a workspace's Board names it.</summary>
    public string? Project { get; init; }
}

/// <summary>
/// GET /api/workspaces/{name}/board: every member's tasks in one column per status, each naming its project, sorted
/// and filtered by the server as a project's Board is.
/// </summary>
public sealed class WorkspaceBoardResponse
{
    public required WorkspaceBoardSettings Settings { get; init; }
    public required BoardSettings Defaults { get; init; }
    public required IReadOnlyList<string> Sorts { get; init; }
    public required IReadOnlyList<int> HideDoneDaysOptions { get; init; }
    public required IReadOnlyList<TaskProject> Projects { get; init; }
    public required IReadOnlyList<BoardColumn> Columns { get; init; }
    public required IReadOnlyList<BlueprintInfo> Blueprints { get; init; }
}

/// <summary>A workspace Board's choices: sort, done-age and the members shown (none: every member).</summary>
public sealed class WorkspaceBoardSettings
{
    public required string Sort { get; init; }
    public required int HideDoneDays { get; init; }
    public required IReadOnlyList<string> Projects { get; init; }
}

/// <summary>POST /api/workspaces/{name}/board: what changes; null fields stay.</summary>
public sealed class WorkspaceBoardChange
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sort { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HideDoneDays { get; init; }

    /// <summary>The members to show; an empty list is all of them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Projects { get; init; }
}

/// <summary>GET /api/workspaces/{name}/tasks: every member's tasks, member by member, each naming its project.</summary>
public sealed class WorkspaceTaskList
{
    public required IReadOnlyList<TaskProject> Projects { get; init; }
    public required IReadOnlyList<TaskSummary> Tasks { get; init; }
}

/// <summary>A member as a workspace's Board and Tasks list it: its tasks counted, or why they could not be read.</summary>
public sealed class TaskProject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Title { get; init; }
    public int Tasks { get; init; }
    public string? Note { get; init; }

    [JsonIgnore]
    public string DisplayName => Title is { Length: > 0 } title ? title : Name;
}
