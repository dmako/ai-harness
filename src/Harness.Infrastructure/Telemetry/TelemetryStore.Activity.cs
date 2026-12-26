using System.Globalization;
using System.Text.Json;
using Harness.Core.Memory;
using Harness.Core.Reports;

namespace Harness.Infrastructure.Telemetry;

public sealed partial class TelemetryStore
{
    /// <summary>A burst: at least this many changes of one kind by one actor, each within a minute of the last.</summary>
    private const int BurstSize = 3;

    private static readonly TimeSpan BurstGap = TimeSpan.FromMinutes(1);

    /// <summary>
    /// What happened since <paramref name="since"/>, newest first: agents' sessions, task and knowledge changes (a
    /// burst of one kind by one actor as one line, its <see cref="ActivityItem.Count"/> the changes) and syncs; the
    /// newest <paramref name="limit"/> when above 0.
    /// </summary>
    public IReadOnlyList<ActivityItem>? Activity(DateTimeOffset since, int limit = 0)
    {
        var from = Stamp(since);
        var result = Sessions(from);
        result.AddRange(
            Collapse(
                Query(
                        """
                        SELECT e.at,e.task_id,e.event,COALESCE(e.to_status,''),e.actor,COALESCE(e.detail,''),t.title FROM task_events e JOIN tasks t ON t.id=e.task_id
                        WHERE e.at >= $from AND e.event IN ('claimed','completed','status','lease_expired')
                        """,
                        ("$from", from)
                    )
                    .Select(r =>
                    {
                        var id = Text(r[1]);
                        var title = Text(r[6]);
                        var kind = Text(r[2]);
                        var status = Text(r[3]);
                        var message = kind switch
                        {
                            "completed" => id + " done: " + title,
                            "claimed" => id + " claimed: " + title,
                            "lease_expired" => id + ": the claim expired (" + title + ")",
                            _ => id + " is " + status.Replace('_', ' ') + ": " + title,
                        };
                        var level = kind is "lease_expired" || kind is "status" && status is "blocked" ? "warn" : null;
                        var item = new ActivityItem(
                            At(Text(r[0])),
                            "task",
                            message,
                            kind is "status" ? Optional(Clip(Text(r[5]).Trim(), 160)) : null,
                            id,
                            Optional(Text(r[4])),
                            level
                        );
                        return new Change(item, kind + "\n" + status + "\n" + Text(r[4]), kind, status);
                    }),
                TaskBurst
            )
        );
        result.AddRange(
            Collapse(
                Query(
                        "SELECT e.at,e.memory_id,e.event,e.actor,m.type,m.content FROM memory_events e JOIN memories m ON m.id=e.memory_id WHERE e.at >= $from AND e.event IN ('created','superseded','retired')",
                        ("$from", from)
                    )
                    .Select(r => new Change(
                        new ActivityItem(
                            At(Text(r[0])),
                            "memory",
                            Text(r[4]).Replace('_', ' ') + " " + Verb(Text(r[2])),
                            Optional(Clip(Text(r[5]).Trim(), 160)),
                            Text(r[1]),
                            Optional(Text(r[3]))
                        ),
                        Text(r[2]) + "\n" + Text(r[3]),
                        Text(r[2]),
                        Text(r[4])
                    )),
                MemoryBurst
            )
        );
        result.AddRange(SyncActivity(from));
        var ordered = result.OrderByDescending(r => MemoryTimestamp.Parse(r.At)).ToArray();
        if (ordered.Length is 0)
        {
            return null;
        }

        return limit > 0 ? ordered.Take(limit).ToArray() : ordered;
    }

    /// <summary>A task or knowledge change: its line, what makes changes one burst, its event and its status or type.</summary>
    private sealed record Change(ActivityItem Item, string Key, string Event, string What);

    private static string Verb(string memoryEvent) => memoryEvent is "created" ? "recorded" : memoryEvent;

    /// <summary>Changes of one key each within <see cref="BurstGap"/> of the last, <see cref="BurstSize"/> or more, as one line.</summary>
    private static List<ActivityItem> Collapse(
        IEnumerable<Change> changes,
        Func<IReadOnlyList<Change>, ActivityItem> burst
    )
    {
        List<ActivityItem> result = [];
        foreach (var key in changes.GroupBy(c => c.Key, StringComparer.Ordinal))
        {
            List<Change> run = [];
            void Flush()
            {
                if (run.Count >= BurstSize)
                {
                    result.Add(burst(run));
                }
                else
                {
                    result.AddRange(run.Select(c => c.Item));
                }
                run = [];
            }
            foreach (var change in key.OrderBy(c => Time(c.Item.At)))
            {
                if (run.Count > 0 && Time(change.Item.At) - Time(run[^1].Item.At) > BurstGap)
                {
                    Flush();
                }
                run.Add(change);
            }
            Flush();
        }
        return result;
    }

    /// <summary>"5 tasks done: TASK-0001, TASK-0002, …", at the last change.</summary>
    private static ActivityItem TaskBurst(IReadOnlyList<Change> run)
    {
        var first = run[0];
        var n = run.Count.ToString(CultureInfo.InvariantCulture);
        var what = first.Event switch
        {
            "completed" => n + " tasks done",
            "claimed" => n + " tasks claimed",
            "lease_expired" => n + " claims expired",
            _ => n + " tasks are " + first.What.Replace('_', ' '),
        };
        var ids = run.Select(c => c.Item.Ref).Distinct(StringComparer.Ordinal).ToArray();
        var named = string.Join(", ", ids.Take(5)) + (ids.Length > 5 ? ", …" : "");
        return run[^1].Item with { Title = what + ": " + named, Detail = null, Ref = null, Count = run.Count };
    }

    /// <summary>"145 decisions superseded", or "145 memories superseded" with the types as the detail.</summary>
    private static ActivityItem MemoryBurst(IReadOnlyList<Change> run)
    {
        var types = run.GroupBy(c => c.What, StringComparer.Ordinal)
            .Select(g => (Type: g.Key.Replace('_', ' '), Count: g.Count()))
            .OrderByDescending(t => t.Count)
            .ThenBy(t => t.Type, StringComparer.Ordinal)
            .ToArray();
        var n = run.Count.ToString(CultureInfo.InvariantCulture);
        var verb = Verb(run[0].Event);
        return run[^1].Item with
        {
            Title = types.Length is 1 ? $"{n} {types[0].Type}s {verb}" : $"{n} memories {verb}",
            Detail = types.Length is 1
                ? null
                : string.Join(
                    ", ",
                    types.Select(t =>
                        t.Count.ToString(CultureInfo.InvariantCulture) + " " + t.Type + (t.Count is 1 ? "" : "s")
                    )
                ),
            Ref = null,
            Count = run.Count,
        };
    }

    private static string At(string text)
    {
        try
        {
            return MemoryTimestamp.Parse(text).ToRfc3339Nano();
        }
        catch (FormatException)
        {
            return DateTimeOffset.TryParseExact(
                text,
                "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var at
            )
                ? new MemoryTimestamp(at).ToRfc3339Nano()
                : "0001-01-01T00:00:00Z";
        }
    }

    private static string? Optional(string text) => text.Length is 0 ? null : text;

    private static DateTimeOffset Time(string text) => DateTimeOffset.Parse(At(text), CultureInfo.InvariantCulture);

    private List<ActivityItem> Sessions(string from)
    {
        List<ActivityItem> result = [];
        foreach (
            var client in Query(
                    "SELECT at,tool,client,error IS NOT NULL FROM tool_calls WHERE at >= $from ORDER BY at",
                    ("$from", from)
                )
                .GroupBy(r => Text(r[2]), StringComparer.Ordinal)
        )
        {
            List<object?[]> current = [];
            void Flush()
            {
                if (current.Count is 0)
                {
                    return;
                }

                var start = Time(Text(current[0][0]));
                var end = Time(Text(current[^1][0]));
                var span = end - start;
                var duration = span switch
                {
                    _ when span.TotalMinutes < 1 => "under a minute",
                    _ when span.TotalHours < 1 => ((int)span.TotalMinutes).ToString(CultureInfo.InvariantCulture)
                        + " min",
                    _ => span.TotalHours.ToString("F1", CultureInfo.InvariantCulture) + " h",
                };
                var tools = current
                    .GroupBy(r => Text(r[1]))
                    .Select(g => (Tool: g.Key, Count: g.Count()))
                    .OrderByDescending(g => g.Count)
                    .ThenBy(g => g.Tool, StringComparer.Ordinal)
                    .ToArray();
                var parts = tools
                    .Take(4)
                    .Select(g => g.Tool + " ×" + g.Count.ToString(CultureInfo.InvariantCulture))
                    .ToList();
                if (tools.Length > 4)
                {
                    parts.Add((tools.Length - 4).ToString(CultureInfo.InvariantCulture) + " more");
                }

                var errors = current.Count(r => Int(r[3]) is not 0);
                var title =
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"{(client.Key.Length is 0 ? "an agent" : client.Key)} used harness: {current.Count} call(s) over {duration}"
                    ) + (errors > 0 ? string.Create(CultureInfo.InvariantCulture, $", {errors} failed") : "");
                result.Add(
                    new(
                        At(Text(current[^1][0])),
                        "session",
                        title,
                        string.Join(", ", parts),
                        Actor: Optional(client.Key),
                        Level: errors > 0 ? "warn" : null,
                        Count: current.Count,
                        Failed: errors
                    )
                );
                current.Clear();
            }
            foreach (var call in client)
            {
                if (current.Count > 0 && Time(Text(call[0])) - Time(Text(current[^1][0])) > TimeSpan.FromMinutes(30))
                {
                    Flush();
                }

                current.Add(call);
            }
            Flush();
        }
        return result;
    }

    private List<ActivityItem> SyncActivity(string from)
    {
        List<ActivityItem> result = [];
        var runs = 0;
        foreach (
            var r in Query(
                "SELECT started_at,status,mode,COALESCE(head_commit,''),added,changed,removed,providers,COALESCE(error,'') FROM sync_runs WHERE started_at >= $from AND status != 'running' ORDER BY started_at",
                ("$from", from)
            )
        )
        {
            var status = Text(r[1]);
            var head = Text(r[3]);
            var detail = string.Create(
                CultureInfo.InvariantCulture,
                $"{Text(r[2])} at {head[..Math.Min(7, head.Length)]}: +{Int(r[4])} ~{Int(r[5])} −{Int(r[6])} files"
            );
            try
            {
                using var providers = JsonDocument.Parse(Text(r[7]));
                if (providers.RootElement.ValueKind is JsonValueKind.Array)
                {
                    var failed = providers
                        .RootElement.EnumerateArray()
                        .Where(p => p.TryGetProperty("status", out var s) && s.GetString() is "failed")
                        .Select(p => p.GetProperty("name").GetString())
                        .ToArray();
                    if (failed.Length > 0)
                    {
                        detail += "; failed: " + string.Join(", ", failed);
                    }
                }
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            { /* Source ignores malformed optional provider observations. */
            }
            var level = status switch
            {
                "failed" => "problem",
                "partial" => "warn",
                _ => null,
            };
            if (status is "failed")
            {
                detail = Clip(Text(r[8]).Trim(), 160);
            }

            var item = new ActivityItem(At(Text(r[0])), "sync", "sync " + status, Optional(detail), Level: level);
            if (
                result.Count > 0
                && status is "ok"
                && result[^1].Level is null
                && Time(item.At) - Time(result[^1].At) < TimeSpan.FromHours(2)
            )
            {
                result[^1] = item with { Title = (++runs).ToString(CultureInfo.InvariantCulture) + " syncs ok" };
            }
            else
            {
                runs = 1;
                result.Add(item);
            }
        }
        return result;
    }
}
