using System.Text.Json.Nodes;
using Harness.Core.Tasks;

namespace Harness.Infrastructure.Agents;

/// <summary>agent_sessions.cost_estimates: [{"model","priced_as"}] as JSON, or '' when the cost holds no estimate.</summary>
internal static class PriceEstimates
{
    public static string Format(IReadOnlyList<PriceEstimate> estimates) =>
        estimates.Count is 0
            ? ""
            : new JsonArray([
                .. estimates.Select(e => new JsonObject { ["model"] = e.Model, ["priced_as"] = e.PricedAs }),
            ]).ToJsonString();

    public static IReadOnlyList<PriceEstimate> Parse(string stored) =>
        stored.Length is 0
            ? []
            : JsonNode
                .Parse(stored)!
                .AsArray()
                .Select(e => new PriceEstimate((string)e!["model"]!, (string)e["priced_as"]!))
                .ToArray();
}
