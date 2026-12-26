using System.Diagnostics.CodeAnalysis;
using AwesomeAssertions;
using Harness.Core.Reports;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;
using Harness.Unit.Architecture;
using Xunit;

namespace Harness.Unit.Telemetry;

/// <summary>
/// The activity feed (TASK-0256): a burst of task or knowledge changes of one kind by one actor is one line naming how
/// many, a lone change keeps its own line, sessions carry their calls, and the days are counted from every line.
/// </summary>
public sealed class ActivityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void AMemoryBurstIsOneLineNamingHowManyAndALoneChangeKeepsItsContent()
    {
        using var tree = new ReaderTree([]);
        using var db = HarnessDatabase.Open(Path.Combine(tree.Root, "state.db"), cancellationToken: Token);
        // a bulk re-record: 5 decisions recorded and 4 memories of two types superseded within seconds
        for (var i = 0; i < 5; i++)
        {
            Memory(db, $"d{i}", "decision", $"Decision {i}");
            Event(db, $"d{i}", "created", "human:someone", Now.AddSeconds(-60 + i));
        }
        for (var i = 0; i < 4; i++)
        {
            Memory(db, $"s{i}", i < 2 ? "decision" : "convention", $"Old {i}");
            Event(db, $"s{i}", "superseded", "human:someone", Now.AddSeconds(-60 + i));
        }
        // a lone warning, and two decisions by an agent: too few for a burst
        Memory(db, "w", "warning", "Mind the gap");
        Event(db, "w", "created", "claude-code", Now.AddMinutes(-30));
        Memory(db, "a1", "decision", "First");
        Event(db, "a1", "created", "claude-code", Now.AddMinutes(-20));
        Memory(db, "a2", "decision", "Second");
        Event(db, "a2", "created", "claude-code", Now.AddMinutes(-19.5));
        // three by the agent, but each over a minute after the last: no burst
        for (var i = 0; i < 3; i++)
        {
            Memory(db, $"g{i}", "fact", $"Fact {i}");
            Event(db, $"g{i}", "created", "codex", Now.AddMinutes(-10 + 2 * i));
        }

        var items = new TelemetryStore(db).Activity(Now.AddDays(-1))!;

        var recorded = items.Should().ContainSingle(i => i.Title == "5 decisions recorded").Subject;
        (recorded.Count, recorded.Actor, recorded.Ref, recorded.Detail).Should().Be((5, "human:someone", null, null));
        recorded.At.Should().StartWith("2026-12-16T11:59:04", "a burst is shown at its last change");
        var superseded = items.Should().ContainSingle(i => i.Title == "4 memories superseded").Subject;
        (superseded.Count, superseded.Detail).Should().Be((4, "2 conventions, 2 decisions"));
        var warning = items.Should().ContainSingle(i => i.Title == "warning recorded").Subject;
        (warning.Detail, warning.Ref, warning.Count).Should().Be(("Mind the gap", "w", null));
        items.Count(i => i.Title == "decision recorded").Should().Be(2);
        items.Count(i => i.Title == "fact recorded").Should().Be(3);
        items.Where(i => i.Kind == "memory").Sum(i => i.Count ?? 1).Should().Be(5 + 4 + 1 + 2 + 3, "no change is lost");
    }

    [Fact]
    public void ATaskBurstIsOneLineAndSessionsCarryTheirCalls()
    {
        using var tree = new ReaderTree([]);
        using var db = HarnessDatabase.Open(Path.Combine(tree.Root, "state.db"), cancellationToken: Token);
        for (var i = 1; i <= 7; i++)
        {
            Sql(
                db,
                $"INSERT INTO tasks(id,title,status,created_at,updated_at) VALUES('T-{i}','Task {i}','ready','{Stamp(Now)}','{Stamp(Now)}')"
            );
            Sql(
                db,
                $"INSERT INTO task_events(task_id,event,to_status,actor,at) VALUES('T-{i}','completed','done','codex','{Stamp(Now.AddSeconds(-30 + i))}')"
            );
        }
        Sql(
            db,
            $"INSERT INTO task_events(task_id,event,to_status,actor,at) VALUES('T-1','claimed','claimed','codex','{Stamp(Now.AddHours(-1))}')"
        );
        Sql(
            db,
            "INSERT INTO tool_calls(at,tool,kind,client,duration_ms,response_bytes,empty,error) VALUES"
                + $"('{Stamp(Now.AddMinutes(-5))}','get_context','','codex',1,1,0,NULL),"
                + $"('{Stamp(Now.AddMinutes(-4))}','search_project','','codex',1,1,0,'boom'),"
                + $"('{Stamp(Now.AddMinutes(-3))}','get_context','','codex',1,1,0,NULL)"
        );

        var items = new TelemetryStore(db).Activity(Now.AddDays(-1))!;

        var done = items.Should().ContainSingle(i => i.Kind == "task" && i.Count == 7).Subject;
        done.Title.Should().Be("7 tasks done: T-1, T-2, T-3, T-4, T-5, …");
        done.Ref.Should().BeNull();
        items.Should().ContainSingle(i => i.Title == "T-1 claimed: Task 1" && i.Ref == "T-1" && i.Count == null);
        var session = items.Should().ContainSingle(i => i.Kind == "session").Subject;
        (session.Count, session.Failed).Should().Be((3, 1));
    }

    [Fact]
    public void DaysAreCountedFromEveryLineInTheReadersTimeZone()
    {
        static ActivityItem At(DateTimeOffset at, string kind, int? count = null, int? failed = null) =>
            new(at.UtcDateTime.ToString("O"), kind, "x", Count: count, Failed: failed);
        var plusTwo = TimeSpan.FromHours(2);
        ActivityItem[] items =
        [
            At(Now, "session", 12, 2),
            At(Now.AddHours(-1), "memory", 145),
            At(Now.AddHours(-1), "task"),
            At(Now.AddHours(-2), "sync", 3),
            // 22:30 UTC two days ago is the next day at UTC+2
            At(new DateTimeOffset(2026, 12, 13, 22, 30, 0, TimeSpan.Zero), "task"),
            At(Now.AddDays(-3), "session", 4),
            At(Now.AddDays(-30), "task"),
        ];

        var days = ActivityDays.Count(items, Now, 7, plusTwo);

        days.Select(d => d.Day)
            .Should()
            .Equal("2026-12-10", "2026-12-11", "2026-12-12", "2026-12-13", "2026-12-14", "2026-12-15", "2026-12-16");
        days[^1].Should().Be(new ActivityDayTotal("2026-12-16", 12, 2, 1, 146));
        days[3].Should().Be(new ActivityDayTotal("2026-12-13", 4, 0, 1, 0));
        days[4].Changes.Should().Be(1, "it was the 14th at UTC+2");
        days.Take(3)
            .Should()
            .OnlyContain(d => d.Calls == 0 && d.Changes == 0, "the line 30 days ago is outside the window");
        ActivityDays.Add(days, days)[^1].Should().Be(new ActivityDayTotal("2026-12-16", 24, 4, 2, 292));
        ActivityDays.Count(items, Now, 7, TimeSpan.Zero)[3].Changes.Should().Be(1, "at UTC it was the 13th");
    }

    private static string Stamp(DateTimeOffset at) => HarnessDatabase.FormatTime(at);

    private static void Memory(HarnessDatabase db, string id, string type, string content) =>
        Sql(
            db,
            "INSERT INTO memories(id,type,content,content_hash,scope_kind,scope_value,source_type,source_ref,created_by,created_at,updated_at) "
                + $"VALUES('{id}','{type}','{content}','{id}','project','','user','test','test','{Stamp(Now)}','{Stamp(Now)}')"
        );

    private static void Event(HarnessDatabase db, string id, string kind, string actor, DateTimeOffset at) =>
        Sql(db, $"INSERT INTO memory_events(memory_id,event,actor,at) VALUES('{id}','{kind}','{actor}','{Stamp(at)}')");

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Test-owned SQL seeds the activity tables with fixed values."
    )]
    private static void Sql(HarnessDatabase db, string sql)
    {
        using var c = db.OpenConnection();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
