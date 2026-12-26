using System.Globalization;

namespace Harness.Core.Reports;

/// <summary>A day of the activity feed: agents' calls (the failed apart) in sessions, and task and knowledge changes.</summary>
public sealed record ActivityDayTotal(string Day, int Calls, int Failed, int Sessions, int Changes)
{
    public ActivityDayTotal Plus(ActivityDayTotal other) =>
        this with
        {
            Calls = Calls + other.Calls,
            Failed = Failed + other.Failed,
            Sessions = Sessions + other.Sessions,
            Changes = Changes + other.Changes,
        };
}

/// <summary>
/// The activity feed's days, counted from every line of the window however many lines the feed then shows, so the day
/// strip keeps its earlier days when one day has more lines than the feed's limit.
/// </summary>
public static class ActivityDays
{
    /// <summary>
    /// The <paramref name="days"/> days to <paramref name="now"/>'s day, oldest first, as seen at
    /// <paramref name="offset"/> from UTC (the reader's time zone): a session counts on the day it ended, a change on
    /// its day; syncs are not counted.
    /// </summary>
    public static IReadOnlyList<ActivityDayTotal> Count(
        IEnumerable<ActivityItem> items,
        DateTimeOffset now,
        int days,
        TimeSpan offset
    )
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        var first = now.ToOffset(offset).Date.AddDays(1 - days);
        var totals = Enumerable
            .Range(0, days)
            .Select(i => new ActivityDayTotal(
                first.AddDays(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                0,
                0,
                0,
                0
            ))
            .ToArray();
        foreach (var item in items)
        {
            if (
                !DateTimeOffset.TryParse(
                    item.At,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var at
                )
            )
            {
                continue;
            }
            var index = (at.ToOffset(offset).Date - first).Days;
            if (index < 0 || index >= days)
            {
                continue;
            }
            totals[index] = item.Kind switch
            {
                "session" => totals[index] with
                {
                    Calls = totals[index].Calls + (item.Count ?? 0),
                    Failed = totals[index].Failed + (item.Failed ?? 0),
                    Sessions = totals[index].Sessions + 1,
                },
                "sync" => totals[index],
                _ => totals[index] with { Changes = totals[index].Changes + (item.Count ?? 1) },
            };
        }
        return totals;
    }

    /// <summary>Several projects' days added up, day by day (the lists cover the same days).</summary>
    public static IReadOnlyList<ActivityDayTotal> Add(
        IReadOnlyList<ActivityDayTotal>? sum,
        IReadOnlyList<ActivityDayTotal> days
    ) => sum is null ? days : [.. sum.Zip(days, (a, b) => a.Plus(b))];
}
