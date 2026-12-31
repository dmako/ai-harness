using Harness.Core.Serialization;

namespace Harness.Core.Tasks;

public static class TaskViews
{
    public static Dictionary<string, object?> Definition(TaskDefinition d)
    {
        Dictionary<string, object?> view = new() { ["id"] = d.Id, ["title"] = d.Title };
        Add(view, "blueprint", d.Blueprint);
        Add(view, "type", d.Type);
        Add(view, "priority", d.Priority);
        Add(view, "goal", d.Goal);
        Add(view, "scope", d.Scope);
        Add(view, "depends_on", d.DependsOn);
        Add(view, "acceptance", d.Acceptance);
        Add(view, "validation", d.Validation);
        Add(view, "notes", d.Notes);
        Add(view, "status", d.Status);
        return view;
    }

    public static Dictionary<string, object?> Proposal(TaskProposal p)
    {
        Dictionary<string, object?> view = new()
        {
            ["id"] = p.Id,
            ["task"] = Definition(p.Task),
            ["status"] = p.Status,
            ["proposed_by"] = p.ProposedBy,
            ["proposed_at"] = p.ProposedAt,
        };
        Add(view, "reason", p.Reason);
        Add(view, "decided_by", p.DecidedBy);
        Add(view, "decided_at", p.DecidedAt);
        Add(view, "note", p.Note);
        Add(view, "result", p.Result);
        return view;
    }

    public static Dictionary<string, object?> Task(TaskRecord t)
    {
        var d = t.Definition;
        Dictionary<string, object?> view = new()
        {
            ["id"] = t.Id,
            ["title"] = d.Title,
            ["status"] = t.Status,
            ["priority"] = d.Priority,
            ["type"] = d.Type,
        };
        Add(view, "blueprint", d.Blueprint);
        Add(view, "goal", d.Goal);
        Add(view, "scope", d.Scope);
        Add(view, "validation", d.Validation);
        Add(view, "notes", d.Notes);
        Add(view, "blocked_reason", t.BlockedReason);
        if (t.Dependencies.Count is not 0)
        {
            view["depends_on"] = t
                .Dependencies.Select(x => new JsonObjectMap { ["id"] = x.Id, ["status"] = x.Status })
                .ToArray();
        }

        if (t.Criteria.Count is not 0)
        {
            view["acceptance"] = t
                .Criteria.Select(x =>
                {
                    Dictionary<string, object?> criterion = new()
                    {
                        ["index"] = x.Index,
                        ["criterion"] = x.Criterion,
                        ["result"] = x.Result,
                    };
                    Add(criterion, "evidence", x.Evidence);
                    return criterion;
                })
                .ToArray();
        }

        if (t.Claimant.Length is not 0)
        {
            Dictionary<string, object?> claim = new() { ["claimant"] = t.Claimant };
            Add(claim, "claimed_at", t.ClaimedAt?.ToRfc3339() ?? "");
            Add(claim, "lease_until", t.LeaseUntil?.ToRfc3339() ?? "");
            view["claim"] = claim;
        }
        if (t.CompletedAt is { } at)
        {
            Dictionary<string, object?> completion = new()
            {
                ["summary"] = t.CompletionSummary,
                ["completed_by"] = t.CompletedBy,
                ["completed_at"] = at.ToRfc3339(),
            };
            Add(completion, "commit", t.CompletionCommit);
            if (t.CompletionChecks.Count is not 0)
            {
                completion["checks"] = t
                    .CompletionChecks.Select(x =>
                    {
                        Dictionary<string, object?> check = new() { ["command"] = x.Command, ["result"] = x.Result };
                        Add(check, "output", x.Output);
                        return check;
                    })
                    .ToArray();
            }

            view["completion"] = completion;
        }
        return view;
    }

    public static Dictionary<string, object?> Event(TaskEvent e)
    {
        Dictionary<string, object?> view = new()
        {
            ["event"] = e.Event,
            ["actor"] = e.Actor,
            ["at"] = e.At.ToRfc3339(),
        };
        Add(view, "from", e.From);
        Add(view, "to", e.To);
        Add(view, "detail", e.Detail);
        return view;
    }

    /// <summary>A blueprint's description as proposed; the id only when it has one.</summary>
    public static Dictionary<string, object?> BlueprintDefinition(BlueprintDefinition d)
    {
        Dictionary<string, object?> view = new() { ["title"] = d.Title };
        Add(view, "id", d.Id);
        Add(view, "goal", d.Goal);
        Add(view, "exit", d.Exit ?? []);
        Add(view, "notes", d.Notes);
        return view;
    }

    public static Dictionary<string, object?> BlueprintProposal(BlueprintProposal p)
    {
        Dictionary<string, object?> view = new()
        {
            ["id"] = p.Id,
            ["blueprint"] = BlueprintDefinition(p.Definition),
            ["status"] = p.Status,
            ["proposed_by"] = p.ProposedBy,
            ["proposed_at"] = p.ProposedAt,
        };
        Add(view, "changes", p.Blueprint);
        Add(view, "same_title", p.SameTitle);
        Add(view, "reason", p.Reason);
        Add(view, "decided_by", p.DecidedBy);
        Add(view, "decided_at", p.DecidedAt);
        Add(view, "note", p.Note);
        Add(view, "result", p.Result);
        return view;
    }

    public static Dictionary<string, object?> Blueprint(BlueprintProgress m)
    {
        Dictionary<string, object?> view = new()
        {
            ["id"] = m.Definition.Id,
            ["title"] = m.Definition.Title,
            ["defined"] = m.Defined,
            ["tasks"] = m.Tasks,
            ["total"] = m.Total,
        };
        Add(view, "goal", m.Definition.Goal);
        Add(view, "exit", m.Definition.Exit ?? []);
        Add(view, "notes", m.Definition.Notes);
        Add(view, "color", m.Definition.Color);
        if (m.Order is { } order)
        {
            view["order"] = order;
        }

        return view;
    }

    public static Dictionary<string, object?> Session(AgentSession s)
    {
        Dictionary<string, object?> view = new()
        {
            ["client"] = s.Client,
            ["session_id"] = s.SessionId,
            ["origin"] = s.Origin,
            ["status"] = s.Status,
            ["started_at"] = s.StartedAt.ToRfc3339(),
            ["ended_at"] = s.EndedAt.ToRfc3339(),
        };
        Add(view, "model", s.Model);
        Add(view, "transcript_path", s.TranscriptPath);
        if (s.InputTokens + s.OutputTokens + s.CacheReadTokens + s.CacheWriteTokens > 0)
        {
            view["input_tokens"] = s.InputTokens;
            view["output_tokens"] = s.OutputTokens;
            view["cache_read_tokens"] = s.CacheReadTokens;
            view["cache_write_tokens"] = s.CacheWriteTokens;
            view["cache_write_1h_tokens"] = s.CacheWriteHourTokens;
            view["reasoning_tokens"] = s.ReasoningTokens;
        }
        if (s.ActiveMs > 0)
        {
            view["active_ms"] = s.ActiveMs;
        }
        Add(view, "first_activity", s.FirstActivity);
        Add(view, "last_activity", s.LastActivity);
        if (s.CostUsd is { } cost)
        {
            view["cost_usd"] = cost;
            AddEstimates(view, s.CostEstimates);
        }
        return view;
    }

    /// <summary>Marks a view's cost_usd as an estimate, naming each model and the entry whose price it took.</summary>
    public static void AddEstimates(Dictionary<string, object?> view, IReadOnlyList<PriceEstimate> estimates)
    {
        if (estimates.Count > 0)
        {
            view["cost_estimates"] = estimates
                .Select(e => new Dictionary<string, object?> { ["model"] = e.Model, ["priced_as"] = e.PricedAs })
                .ToArray();
        }
    }

    private static void Add(Dictionary<string, object?> view, string key, string value)
    {
        if (value.Length is not 0)
        {
            view[key] = value;
        }
    }

    private static void Add(Dictionary<string, object?> view, string key, IReadOnlyList<string> value)
    {
        if (value.Count is not 0)
        {
            view[key] = value;
        }
    }
}
