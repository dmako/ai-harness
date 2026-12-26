using System.Text.Json.Nodes;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Core.Telemetry;
using Harness.Core.Web;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;
using Harness.Providers.Registry;

namespace Harness.Cli.Ui;

/// <summary>
/// A provider's statistics (Agents › Tools &amp; providers, TASK-0265): per query type its calls by result, durations,
/// answer sizes and last call; calls per day by query type and result; the recent calls. Counts come from the daily
/// aggregates, durations and recent calls from the raw calls the provider still keeps. The built-in package providers
/// are asked for together (TASK-0321), each query type, day and call naming its own.
/// </summary>
internal sealed partial class UiReadService
{
    /// <summary>GET /api/projects/{id}/provider-stats?provider=X&amp;days=N, or provider=X,Y,… for several at once.</summary>
    private async Task<JsonNode?> ProviderStatsAsync(
        JsonObject project,
        HarnessDatabase database,
        UiReadRequest request,
        CancellationToken token
    )
    {
        var name = request.Parameter("provider");
        var location = await lifecycle
            .LocateAsync(UiProjectCatalog.Text(project, "root"), cancellationToken: token)
            .ConfigureAwait(false);
        var configured = location.Configuration.Value.Providers;
        var names = configured.ContainsKey(name) ? [name] : Split(name).Distinct(StringComparer.Ordinal).ToArray();
        var serving = names.All(configured.ContainsKey)
            ? configured
            : Listed(configured, ProviderRouting.DetectLanguages(location.Root)).ToDictionary(StringComparer.Ordinal);
        if (
            names.Length is 0
            || names.FirstOrDefault(one => serving.GetValueOrDefault(one)?.IsEnabled() is not true) is { }
        )
        {
            throw new UiRequestException(404, "no enabled provider " + name);
        }

        var days = Days(request);
        var store = new TelemetryStore(database);
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        return StatsView(
            name,
            days,
            [
                .. names.Select(one =>
                    (
                        one,
                        // a provider of the user's own that takes a built-in one's place did not make harness's lookups
                        store.ProviderStats(
                            one,
                            since,
                            RecentShown,
                            PackageTools.Find(one) is not { } package || PackageTools.BuiltIn(configured, package)
                        )
                    )
                ),
            ]
        );
    }

    /// <summary>How many recent calls are listed: of harness's own registry lookups, and of the others.</summary>
    private const int RecentShown = 40;

    /// <summary>
    /// The statistics of one provider or several side by side: nothing is added up over providers, so every duration's
    /// percentiles are those of its own provider's calls.
    /// </summary>
    private static JsonNode? StatsView(
        string name,
        int days,
        IReadOnlyList<(string Provider, ProviderCallStats Stats)> all
    )
    {
        var kinds = all.SelectMany(one => one.Stats.Kinds.Select(kind => (one.Provider, Kind: kind)))
            .OrderBy(row => row.Kind.Internal)
            .ThenByDescending(row => row.Kind.Calls)
            .ThenBy(row => row.Kind.Kind, StringComparer.Ordinal);
        var recent = all.SelectMany(one => one.Stats.Recent.Select(call => (one.Provider, Call: call)))
            .OrderByDescending(row => row.Call.At, StringComparer.Ordinal)
            .GroupBy(row => ProviderCallResults.IsRegistry(row.Call.Kind))
            .SelectMany(group => group.Take(RecentShown))
            .OrderByDescending(row => row.Call.At, StringComparer.Ordinal);
        return UiJson.Node(
            new JsonObjectMap
            {
                ["provider"] = name,
                ["days"] = days,
                ["results"] = ProviderCallResults.All.ToList(),
                ["kinds"] = kinds
                    .Select(row => new JsonObjectMap
                    {
                        ["provider"] = row.Provider,
                        ["kind"] = row.Kind.Kind,
                        ["internal"] = row.Kind.Internal,
                        ["calls"] = row.Kind.Calls,
                        ["results"] = Counts(row.Kind.Results),
                        ["average_items"] = row.Kind.AverageItems,
                        ["average_bytes"] = row.Kind.AverageBytes,
                        ["median_ms"] = row.Kind.MedianMs,
                        ["p95_ms"] = row.Kind.P95Ms,
                        ["sampled"] = row.Kind.Sampled,
                        ["last"] = row.Kind.Last,
                        ["skip_reason"] = row.Kind.SkipReason,
                    })
                    .ToList(),
                ["series"] = all.SelectMany(one =>
                        one.Stats.Days.Select(day => new JsonObjectMap
                        {
                            ["provider"] = one.Provider,
                            ["day"] = day.Day,
                            ["kind"] = day.Kind,
                            ["result"] = day.Result,
                            ["calls"] = day.Calls,
                        })
                    )
                    .ToList(),
                ["recent"] = recent
                    .Select(row => new JsonObjectMap
                    {
                        ["provider"] = row.Provider,
                        ["at"] = row.Call.At,
                        ["kind"] = row.Call.Kind,
                        ["query"] = row.Call.Query,
                        ["result"] = row.Call.Result,
                        ["items"] = row.Call.Items,
                        ["duration_ms"] = row.Call.DurationMs,
                        // a question harness did not ask has a reason, not an error (TASK-0324)
                        ["error"] = row.Call.Result is ProviderCallResults.Skipped ? null : row.Call.Error,
                        ["reason"] = row.Call.Result is ProviderCallResults.Skipped ? row.Call.Error : null,
                    })
                    .ToList(),
                ["sampled_since"] = all.Select(one => one.Stats.SampledSince)
                    .OfType<string>()
                    .Min(StringComparer.Ordinal),
            }
        );
    }

    private static JsonObjectMap Counts(IReadOnlyDictionary<string, int> counts)
    {
        var map = new JsonObjectMap();
        foreach (var result in ProviderCallResults.All.Where(counts.ContainsKey))
        {
            map[result] = counts[result];
        }

        return map;
    }
}
