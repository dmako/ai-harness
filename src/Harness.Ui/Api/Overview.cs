namespace Harness.Ui.Api;

// The overview area: GET /api/projects/{id}/tasks (every task, without details), GET /api/projects/{id}/report?days=N
// (how harness serves the project's agents), GET /api/projects/{id}/trends?days=N (a row per day) and
// GET /api/activity?days=7&limit=N[&project=id][&utc_offset=minutes] (what happened, newest first, and each day's
// totals). Required members are always in the server's answer.

/// <summary>GET /api/projects/{id}/tasks.</summary>
public sealed class TaskList
{
    public required IReadOnlyList<TaskSummary> Tasks { get; init; }
}

/// <summary>GET /api/projects/{id}/report: the context answers' relevance and the findings the user can act on.</summary>
public sealed class ProjectReport
{
    public required int Days { get; init; }
    public required ContextStatistics Context { get; init; }

    /// <summary>Absent when there is nothing to act on.</summary>
    public IReadOnlyList<ReportFinding>? Findings { get; init; }

    /// <summary>What agents called (tools, hooks) over the window.</summary>
    public ReportMetrics? Metrics { get; init; }

    public KnowledgeUsage? Knowledge { get; init; }
    public int KnowledgeReads { get; init; }
    public int KnowledgeWrites { get; init; }
}

public sealed class ReportMetrics
{
    public IReadOnlyList<ToolUse> Tools { get; init; } = [];
    public HookSummary? Hooks { get; init; }
}

/// <summary>A harness tool's calls over the window, and which clients called it.</summary>
public sealed class ToolUse
{
    public required string Tool { get; init; }
    public int Calls { get; init; }
    public int Errors { get; init; }
    public double ErrorRate { get; init; }
    public IReadOnlyList<string>? Clients { get; init; }
    public string? LastAt { get; init; }
}

/// <summary>The client hooks' events: how many, in how many sessions, the last.</summary>
public sealed class HookSummary
{
    public int Events { get; init; }
    public int Sessions { get; init; }
    public string? LastAt { get; init; }
}

public sealed class KnowledgeUsage
{
    public int CurrentMemories { get; init; }
}

/// <summary>A day of calls: how many, failed and slow.</summary>
public sealed class DayCalls
{
    public required string Day { get; init; }
    public int Calls { get; init; }
    public int Errors { get; init; }
    public int Slow { get; init; }
}

/// <summary>A provider capability's or a tool family's days.</summary>
public sealed class CallTrend
{
    public IReadOnlyList<DayCalls> Days { get; init; } = [];
}

/// <summary>How well get_context's answers held the files agents then changed (hits per changed file).</summary>
public sealed class ContextStatistics
{
    public required int Calls { get; init; }
    public required int Changed { get; init; }
    public required int Hits { get; init; }
    public required double HitRate { get; init; }
    public AfterRead? AfterRead { get; init; }
}

/// <summary>Of the files agents read or edited after an answer (client hooks), how many were in it.</summary>
public sealed class AfterRead
{
    public required int Touched { get; init; }
    public required int Hits { get; init; }
    public required double HitRate { get; init; }
}

/// <summary>Something harness finds over the window: what it is, how severe, and what to do.</summary>
public sealed class ReportFinding
{
    /// <summary>problem, warn or info.</summary>
    public required string Level { get; init; }

    /// <summary>user (the report leaves the developer's out).</summary>
    public required string Audience { get; init; }

    public required string Area { get; init; }
    public required string Message { get; init; }
    public string? Action { get; init; }

    /// <summary>How the problem went over the days (a provider's), else its history as text.</summary>
    public CallTrend? Trend { get; init; }

    public string? History { get; init; }

    /// <summary>The provider a providers finding is about.</summary>
    public string? Provider { get; init; }
}

/// <summary>GET /api/projects/{id}/trends: the window's days, oldest first.</summary>
public sealed class ProjectTrends
{
    public required IReadOnlyList<TrendDay> Days { get; init; }
}

public sealed class TrendDay
{
    public required string Day { get; init; }

    /// <summary>The context answers scored that day (0: no rate).</summary>
    public required int Answers { get; init; }

    public required double HitRate { get; init; }

    /// <summary>Tasks completed that day.</summary>
    public required int Done { get; init; }
}

/// <summary>GET /api/activity: agents' sessions, task and knowledge changes and syncs, newest first.</summary>
public sealed class ActivityFeed
{
    public required int Days { get; init; }
    public required IReadOnlyList<ActivityItem> Items { get; init; }

    /// <summary>Whether there were more lines than the limit (absent from an older server).</summary>
    public bool? Truncated { get; init; }

    /// <summary>Every day of the window, oldest first, counted from all lines (absent from an older server).</summary>
    public IReadOnlyList<ActivityDayTotal>? Totals { get; init; }
}

/// <summary>A day (yyyy-MM-dd in the reader's time zone): agents' calls, the failed, sessions and task and knowledge changes.</summary>
public sealed class ActivityDayTotal
{
    public required string Day { get; init; }
    public int Calls { get; init; }
    public int Failed { get; init; }
    public int Sessions { get; init; }
    public int Changes { get; init; }
}

public sealed class ActivityItem
{
    public required string At { get; init; }

    /// <summary>session, task, memory or sync.</summary>
    public required string Kind { get; init; }

    public required string Title { get; init; }
    public string? Detail { get; init; }

    /// <summary>The task's id (task) or the memory's (memory).</summary>
    public string? Ref { get; init; }

    /// <summary>The client (session) or who made the change.</summary>
    public string? Actor { get; init; }

    /// <summary>warn or problem, when something went wrong.</summary>
    public string? Level { get; init; }

    /// <summary>A session's calls, or the changes a burst line stands for (absent: one).</summary>
    public int? Count { get; init; }

    /// <summary>A session's failed calls.</summary>
    public int? Failed { get; init; }

    /// <summary>The changes this line stands for: one, or a burst's.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int Changes => Count ?? 1;

    public required string ProjectId { get; init; }
    public required string Project { get; init; }
}
