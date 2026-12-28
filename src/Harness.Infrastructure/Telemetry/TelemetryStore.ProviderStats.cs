using Harness.Core.Telemetry;

namespace Harness.Infrastructure.Telemetry;

/// <summary>
/// One query type of a provider over the window: its calls by result and how they took (TASK-0265). The questions harness
/// did not ask are in <paramref name="Results"/> as <see cref="ProviderCallResults.Skipped"/>, with the latest one's
/// reason, and in nothing else: neither calls, averages, durations nor the last call (TASK-0324).
/// </summary>
public sealed record ProviderKindStats(
    string Kind,
    bool Internal,
    int Calls,
    IReadOnlyDictionary<string, int> Results,
    double AverageItems,
    long AverageBytes,
    long MedianMs,
    long P95Ms,
    int Sampled,
    string? Last,
    string? SkipReason = null
);

/// <summary>Calls of one day, query type and result.</summary>
public sealed record ProviderDayCount(string Day, string Kind, string Result, int Calls);

/// <summary>A recorded call, as kept in provider_calls; a skipped one's error is the reason it was not asked.</summary>
public sealed record ProviderRecentCall(
    string At,
    string Kind,
    string Query,
    string Result,
    int Items,
    long DurationMs,
    string? Error
);

public sealed record ProviderCallStats(
    IReadOnlyList<ProviderKindStats> Kinds,
    IReadOnlyList<ProviderDayCount> Days,
    IReadOnlyList<ProviderRecentCall> Recent,
    string? SampledSince
);

public sealed partial class TelemetryStore
{
    /// <summary>
    /// A provider's calls since <paramref name="since"/>: counts from the daily aggregates, which outlive the raw
    /// calls; durations' median and p95 and the recent calls from the raw calls the provider still keeps. The
    /// <paramref name="recent"/> calls are the latest of harness's own registry lookups and, apart from them, of the
    /// others, as one refresh makes hundreds of lookups (TASK-0321).
    /// </summary>
    /// <param name="registry">
    /// Whether harness's own registry lookups under this name count: not for a provider of the user's own.
    /// </param>
    public ProviderCallStats ProviderStats(string provider, DateTimeOffset since, int recent = 40, bool registry = true)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var day = Day(since);
        var from = Stamp(since);
        var rows = Query(
            "SELECT day,kind,result,calls,items,response_bytes,last_at FROM provider_call_days WHERE provider=$provider AND day >= $day ORDER BY day",
            ("$provider", provider),
            ("$day", day)
        );
        if (!registry)
        {
            rows = [.. rows.Where(r => !ProviderCallResults.IsRegistry(Text(r[1])))];
        }

        var durations = Query(
                "SELECT capability,duration_ms FROM provider_calls WHERE provider=$provider AND at >= $from AND result <> 'skipped'",
                ("$provider", provider),
                ("$from", from)
            )
            .GroupBy(r => Text(r[0]), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(r => Long(r[1])).ToList(), StringComparer.Ordinal);
        var reasons = SkipReasons(provider, from);
        var kinds = rows.GroupBy(r => Text(r[1]), StringComparer.Ordinal)
            .Select(group =>
                KindStats(
                    group.Key,
                    [.. group],
                    durations.GetValueOrDefault(group.Key) ?? [],
                    reasons.GetValueOrDefault(group.Key)
                )
            )
            .OrderBy(kind => kind.Internal)
            .ThenByDescending(kind => kind.Calls)
            .ThenBy(kind => kind.Kind, StringComparer.Ordinal)
            .ToList();
        var days = rows.Select(r => new ProviderDayCount(Text(r[0]), Text(r[1]), Text(r[2]), Int(r[3]))).ToList();
        var oldest =
            Query(
                "SELECT MIN(at) FROM provider_calls WHERE provider=$provider AND ($registry OR " + NotRegistry + ")",
                ("$provider", provider),
                ("$registry", registry)
            )[0][0] as string;
        return new(kinds, days, RecentCalls(provider, from, recent, registry), oldest);
    }

    private List<ProviderRecentCall> RecentCalls(string provider, string from, int limit, bool registry) =>
        Query(
                """
                SELECT at,capability,query,result,items,duration_ms,error FROM (
                    SELECT * FROM (SELECT * FROM provider_calls
                        WHERE provider=$provider AND at >= $from AND capability NOT LIKE $lookups
                        ORDER BY id DESC LIMIT $limit)
                    UNION ALL
                    SELECT * FROM (SELECT * FROM provider_calls
                        WHERE provider=$provider AND at >= $from AND capability LIKE $lookups
                        ORDER BY id DESC LIMIT $own)
                ) ORDER BY id DESC
                """,
                ("$provider", provider),
                ("$from", from),
                ("$lookups", ProviderCallResults.Registry + "%"),
                ("$limit", limit),
                ("$own", registry ? limit : 0)
            )
            .Select(r => new ProviderRecentCall(
                Text(r[0]),
                Text(r[1]),
                Text(r[2]),
                Text(r[3]),
                Int(r[4]),
                Long(r[5]),
                r[6] as string
            ))
            .ToList();

    private static ProviderKindStats KindStats(string kind, List<object?[]> rows, List<long> taken, string? skipReason)
    {
        var results = rows.GroupBy(r => Text(r[2]), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(r => Int(r[3])), StringComparer.Ordinal);
        var made = rows.Where(r => Text(r[2]) is not ProviderCallResults.Skipped).ToList();
        var calls = made.Sum(r => Int(r[3]));
        return new(
            kind,
            ProviderCallResults.IsInternal(kind),
            calls,
            results,
            calls is 0 ? 0 : Math.Round((double)made.Sum(r => Long(r[4])) / calls, 1, MidpointRounding.AwayFromZero),
            calls is 0 ? 0 : made.Sum(r => Long(r[5])) / calls,
            Percentile(taken, 50),
            Percentile(taken, 95),
            taken.Count,
            made.Count is 0 ? null : made.Max(r => Text(r[6])),
            skipReason
        );
    }

    /// <summary>Why harness last did not ask, by query type, from the raw rows still kept.</summary>
    private Dictionary<string, string> SkipReasons(string provider, string from) =>
        Query(
                """
                SELECT capability,error FROM provider_calls WHERE id IN
                    (SELECT MAX(id) FROM provider_calls
                     WHERE provider=$provider AND at >= $from AND result='skipped' AND error IS NOT NULL GROUP BY capability)
                """,
                ("$provider", provider),
                ("$from", from)
            )
            .ToDictionary(r => Text(r[0]), r => Text(r[1]), StringComparer.Ordinal);
}
