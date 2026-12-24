namespace Harness.Core.Tasks;

public sealed record TaskReport(long Index, string Result, string Evidence = "");

public sealed record TaskUpdate(
    string? Status = null,
    string Note = "",
    string Reason = "",
    IReadOnlyList<TaskReport>? Acceptance = null,
    TimeSpan Lease = default
);

public sealed record TaskCompletion(
    string Summary,
    string Commit = "",
    IReadOnlyList<TaskReport>? Acceptance = null,
    IReadOnlyList<TaskCheck>? Checks = null
);

public sealed record TaskClaimResult(TaskRecord Task, string Token);

/// <summary>A completed task; <paramref name="ReviewSkipped"/> when it was completed without being in review.</summary>
public sealed record TaskCompletionResult(TaskRecord Task, IReadOnlyList<string> Unlocked, bool ReviewSkipped = false);

public sealed record TaskProposal(
    string Id,
    TaskDefinition Task,
    string Reason,
    string Status,
    string ProposedBy,
    string ProposedAt,
    string DecidedBy = "",
    string DecidedAt = "",
    string Note = "",
    string Result = ""
);

public sealed record TaskApproval(TaskProposal Proposal, TaskRecord Task);

/// <summary>A blueprint an agent proposed: a new one (Blueprint is empty) or a change to Blueprint.</summary>
public sealed record BlueprintProposal(
    string Id,
    string Blueprint,
    BlueprintDefinition Definition,
    string Reason,
    string Status,
    string ProposedBy,
    string ProposedAt,
    string DecidedBy = "",
    string DecidedAt = "",
    string Note = "",
    string Result = ""
)
{
    /// <summary>
    /// For a pending new blueprint: the blueprint that has its title already (a task approved first made it), which
    /// its approval merges into or leaves beside a new one, as the author says.
    /// </summary>
    public string SameTitle { get; init; } = "";
}

public sealed record BlueprintApproval(BlueprintProposal Proposal, BlueprintDefinition Blueprint);

public interface ITaskSession
{
    Task<TaskRecord> ReadTaskAsync(string id, CancellationToken cancellationToken);
    Task<IReadOnlyList<TaskEvent>> TaskEventsAsync(string id, CancellationToken cancellationToken);

    /// <summary>The agent sessions that worked on the task, the first started first.</summary>
    Task<IReadOnlyList<AgentSession>> TaskSessionsAsync(string id, CancellationToken cancellationToken);
    Task<TaskRecord?> NextTaskAsync(string blueprint, CancellationToken cancellationToken);
    Task<TaskClaimResult?> ClaimNextTaskAsync(
        string blueprint,
        TaskActor actor,
        TimeSpan lease,
        CancellationToken cancellationToken
    );
    Task<TaskClaimResult> ClaimTaskAsync(
        string id,
        TaskActor actor,
        TimeSpan lease,
        CancellationToken cancellationToken
    );
    Task<TaskRecord> UpdateTaskAsync(string id, TaskActor actor, TaskUpdate input, CancellationToken cancellationToken);
    Task<TaskCompletionResult> CompleteTaskAsync(
        string id,
        TaskActor actor,
        TaskCompletion input,
        CancellationToken cancellationToken
    );

    /// <summary>A proposal, approved at once when <paramref name="approvedBy"/> names an external approver.</summary>
    Task<TaskProposal> ProposeTaskAsync(
        TaskDefinition definition,
        string reason,
        string by,
        string approvedBy,
        CancellationToken cancellationToken
    );

    /// <summary>Restates a ready or backlog task's definition (its id, validation and notes stay); any other status is refused.</summary>
    Task<TaskRecord> EditTaskAsync(
        string id,
        TaskDefinition definition,
        string by,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes a task the user asked to delete; refused while it is claimed or other tasks depend on it.</summary>
    Task DeleteTaskAsync(string id, CancellationToken cancellationToken);

    Task<IReadOnlyList<BlueprintProgress>> BlueprintsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// A blueprint proposal, approved at once when <paramref name="approvedBy"/> names an external approver
    /// (<paramref name="sameName"/>: merge or new when a blueprint of its title exists).
    /// </summary>
    Task<BlueprintProposal> ProposeBlueprintAsync(
        string blueprint,
        BlueprintDefinition definition,
        string reason,
        string by,
        string approvedBy,
        string sameName,
        CancellationToken cancellationToken
    );
}

public sealed class InvalidTaskCompletionException : InvalidOperationException
{
    public InvalidTaskCompletionException() { }

    public InvalidTaskCompletionException(string message)
        : base(message) { }

    public InvalidTaskCompletionException(string message, Exception innerException)
        : base(message, innerException) { }
}
