using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>
/// The roslyn-backed-mcp pack against the protocol of the Roslyn-Backed-MCP version it pins: every tool it calls and
/// every argument it sends are in that version's tools/list, and every answer field it reads is one that version
/// answers with. Taken from Darylmcd.RoslynMcp 5.4.1 (tools/list, and answers to workspace_load, find_references and
/// callers_callees on this repository); when the pack moves to another version, take them again from it.
/// </summary>
public sealed class RoslynMcpContractTests
{
    private const string Pinned = "5.4.1";

    /// <summary>Each tool's input properties (tools/list) and the answer fields seen from it, by version 5.4.1.</summary>
    private const string Surface = """
        {
          "workspace_load": {
            "inputs": ["autoRestore", "evictPolicy", "expandSanctionedRoots", "path", "prewarm", "verbose"],
            "answers": ["workspaceId", "projectCount", "documentCount"]
          },
          "find_references": {
            "inputs": ["allowElicitation", "candidateOffset", "column", "filePath", "limit", "line", "metadataName",
              "offset", "projectFilter", "summary", "symbolHandle", "workspaceId"],
            "answers": ["count", "totalCount", "hasMore", "offset", "limit", "summary", "items", "items.filePath",
              "items.startLine", "items.startColumn", "items.endLine", "items.endColumn", "items.containingMember",
              "items.previewText", "items.classification", "nextOffset", "ambiguous", "metadataName", "candidateOffset",
              "candidates", "candidates.label", "candidates.symbolHandle", "candidates.kind", "nextCandidateOffset",
              "error", "category", "message", "closestMatches"]
          },
          "callers_callees": {
            "inputs": ["calleesLimit", "callersLimit", "column", "filePath", "line", "metadataName", "symbolHandle",
              "workspaceId"],
            "answers": ["symbol", "callers", "callers.filePath", "callers.startLine", "callers.startColumn",
              "callers.endLine", "callers.endColumn", "callers.containingMember", "callers.previewText",
              "callers.classification", "callees", "hasMoreCallers", "hasMoreCallees", "error", "category", "message"]
          }
        }
        """;

    private static readonly JsonObject Tools = JsonNode.Parse(Surface)!.AsObject();

    private static string[] Inputs(string tool) =>
        Tools[tool]?["inputs"]?.AsArray().Select(name => name!.GetValue<string>()).ToArray()
        ?? throw new InvalidOperationException($"{tool} is not a tool of Darylmcd.RoslynMcp {Pinned}");

    private static string[] Answers(string tool) =>
        Tools[tool]!["answers"]!.AsArray().Select(name => name!.GetValue<string>()).ToArray();

    private static ProviderConfiguration Pack => ConfigurationLoader.PackDefaults("roslyn-backed-mcp")!;

    [Fact]
    public void ThePackPinsTheVersionThisContractWasTakenFrom() =>
        Pack.Args.Should().Contain($"Darylmcd.RoslynMcp@{Pinned}");

    [Fact]
    public void EveryToolAndArgumentThePackSendsIsInThePinnedVersion()
    {
        List<(string Tool, IEnumerable<string> Arguments)> calls = [(Pack.Load!.Tool, Pack.Load.Args.Keys)];
        foreach (var (_, mapping) in Pack.Capabilities.Where(pair => pair.Value.Walk.Length is 0))
        {
            calls.Add((mapping.Tool, mapping.Args.Keys));
            if (mapping.Overloads is { } overloads)
            {
                calls.Add((overloads.Tool, [.. overloads.Args.Keys, overloads.Page]));
                calls.Add((mapping.Tool, [overloads.Arg]));
            }
        }

        calls.Select(call => call.Tool).Distinct().Should().BeEquivalentTo("workspace_load", "find_references", "callers_callees");
        foreach (var (tool, arguments) in calls)
        {
            Inputs(tool).Should().Contain(arguments, $"{tool} of {Pinned} takes every argument the pack sends it");
        }
    }

    [Fact]
    public void EveryAnswerFieldThePackReadsIsOneThePinnedVersionAnswers()
    {
        Answers(Pack.Load!.Tool).Should().Contain(Pack.Load.Value);
        foreach (var (capability, mapping) in Pack.Capabilities.Where(pair => pair.Value.Walk.Length is 0))
        {
            var answers = Answers(mapping.Tool);
            answers.Should().Contain(mapping.Items, capability);
            answers.Should().Contain(mapping.Truncated, capability);
            answers.Should().Contain(mapping.Fields.Values.Select(field => mapping.Items + "." + field), capability);
            mapping.Miss.Should().Contain("NotFound", "a name the workspace does not know answers category NotFound");
            if (mapping.Overloads is { } overloads)
            {
                var listed = Answers(overloads.Tool);
                listed.Should().Contain([overloads.Items, overloads.Items + "." + overloads.Value, overloads.Next]);
            }
        }

        Pack.Capabilities["code.impact"].Walk.Should().Be("code.callers", "impact walks the callers, not impact_analysis");
    }
}
