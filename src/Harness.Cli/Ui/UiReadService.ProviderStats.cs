using System.Text.Json.Nodes;
using Harness.Core.Serialization;
using Harness.Core.Telemetry;
using Harness.Core.Web;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;

namespace Harness.Cli.Ui;

/// <summary>
/// A provider's statistics (Agents › Tools &amp; providers, TASK-0265): per query type its calls by result, durations,
/// answer sizes and last call; calls per day by query type and result; the recent calls. Counts come from the daily
/// aggregates, durations and recent calls from the raw calls the provider still keeps.
/// </summary>
internal sealed partial class UiReadService
{
    /// <summary>GET /api/projects/{id}/provider-stats?provider=X&amp;days=N.</summary>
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
        if (
            name.Length is 0
            || !location.Configuration.Value.Providers.TryGetValue(name, out var configured)
            || !configured.IsEnabled()
        )
        {
            throw new UiRequestException(404, "no enabled provider " + name);
        }

        var days = Days(request);
        var stats = new TelemetryStore(database).ProviderStats(name, DateTimeOffset.UtcNow.AddDays(-days));
        return UiJson.Node(
            new JsonObjectMap
            {
                ["provider"] = name,
                ["days"] = days,
                ["results"] = ProviderCallResults.All.ToList(),
                ["kinds"] = stats
                    .Kinds.Select(kind => new JsonObjectMap
                    {
                        ["kind"] = kind.Kind,
                        ["internal"] = kind.Internal,
                        ["calls"] = kind.Calls,
                        ["results"] = Counts(kind.Results),
                        ["average_items"] = kind.AverageItems,
                        ["average_bytes"] = kind.AverageBytes,
                        ["median_ms"] = kind.MedianMs,
                        ["p95_ms"] = kind.P95Ms,
                        ["sampled"] = kind.Sampled,
                        ["last"] = kind.Last,
                        ["skip_reason"] = kind.SkipReason,
                    })
                    .ToList(),
                ["series"] = stats
                    .Days.Select(day => new JsonObjectMap
                    {
                        ["day"] = day.Day,
                        ["kind"] = day.Kind,
                        ["result"] = day.Result,
                        ["calls"] = day.Calls,
                    })
                    .ToList(),
                ["recent"] = stats
                    .Recent.Select(call => new JsonObjectMap
                    {
                        ["at"] = call.At,
                        ["kind"] = call.Kind,
                        ["query"] = call.Query,
                        ["result"] = call.Result,
                        ["items"] = call.Items,
                        ["duration_ms"] = call.DurationMs,
                        // a question harness did not ask has a reason, not an error (TASK-0324)
                        ["error"] = call.Result is ProviderCallResults.Skipped ? null : call.Error,
                        ["reason"] = call.Result is ProviderCallResults.Skipped ? call.Error : null,
                    })
                    .ToList(),
                ["sampled_since"] = stats.SampledSince,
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
