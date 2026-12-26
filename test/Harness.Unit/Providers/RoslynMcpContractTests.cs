using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>
/// The roslyn-backed-mcp pack against the protocol of the Roslyn-Backed-MCP version it pins: every tool it calls and
/// every argument it sends are in that version's tools/list, and every answer field it reads is one that version
/// answers with. Taken from Darylmcd.RoslynMcp 5.5.0 (tools/list, and answers to workspace_load, find_references,
/// callers_callees, get_complexity_metrics, find_unused_symbols and find_type_mutations on this repository); when the pack moves to another
/// version, take them again from it.
/// </summary>
public sealed class RoslynMcpContractTests
{
    private const string Pinned = "5.5.0";

    /// <summary>Each tool's input properties (tools/list) and the answer fields seen from it, by version 5.5.0.</summary>
    private const string Surface = """
        {
          "workspace_load": {
            "inputs": ["autoRestore", "evictPolicy", "expandSanctionedRoots", "path", "prewarm", "verbose"],
            "answers": ["workspaceId", "projectCount", "documentCount"]
          },
          "workspace_reload": {
            "inputs": ["autoRestore", "verbose", "workspaceId"],
            "answers": ["workspaceId", "workspaceVersion", "projectCount", "isStale", "isReady", "restoreHint"]
          },
          "workspace_readiness_report": {
            "inputs": ["workspaceId"],
            "answers": ["reportKind", "loadedWorkspaces", "workspace", "workspace.verdict", "workspace.projectCount",
              "workspace.readinessSummary", "workspace.readinessSummary.workspaceErrorCount",
              "workspace.readinessSummary.restoreHint", "workspace.readinessSummary.isStale",
              "workspace.readinessSummary.isReady"]
          },
          "workspace_close": {
            "inputs": ["drainProcesses", "workspaceId"],
            "answers": ["success", "workspaceId"]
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
          "get_complexity_metrics": {
            "inputs": ["filePath", "filePaths", "limit", "minComplexity", "projectName", "workspaceId"],
            "answers": ["count", "metrics", "metrics.symbolName", "metrics.symbolKind", "metrics.filePath",
              "metrics.line", "metrics.cyclomaticComplexity", "metrics.linesOfCode", "metrics.maxNestingDepth",
              "metrics.parameterCount", "metrics.containingType", "metrics.maintainabilityIndex"]
          },
          "symbol_search": {
            "inputs": ["allowElicitation", "kind", "limit", "namespace", "offset", "projectName", "query", "summary",
              "workspaceId"],
            "answers": ["count", "totalCount", "hasMore", "offset", "limit", "summary", "symbols", "symbols.name",
              "symbols.fullyQualifiedName", "symbols.symbolHandle", "symbols.kind", "symbols.filePath",
              "symbols.startLine", "symbols.startColumn"]
          },
          "callers_callees": {
            "inputs": ["calleesLimit", "callersLimit", "column", "filePath", "line", "metadataName", "symbolHandle",
              "workspaceId"],
            "answers": ["symbol", "callers", "callers.filePath", "callers.startLine", "callers.startColumn",
              "callers.endLine", "callers.endColumn", "callers.containingMember", "callers.previewText",
              "callers.classification", "callees", "hasMoreCallers", "hasMoreCallees", "error", "category", "message"]
          },
          "find_unused_symbols": {
            "inputs": ["excludeConventionInvoked", "excludeEnums", "excludeRecordProperties", "excludeTestProjects",
              "excludeTests", "includePublic", "limit", "projectName", "workspaceId"],
            "answers": ["count", "unusedSymbols", "unusedSymbols.symbolName", "unusedSymbols.symbolKind",
              "unusedSymbols.filePath", "unusedSymbols.line", "unusedSymbols.column", "unusedSymbols.containingType",
              "unusedSymbols.symbolHandle", "unusedSymbols.confidence"]
          },
          "find_type_mutations": {
            "inputs": ["column", "filePath", "limit", "line", "metadataName", "symbolHandle", "workspaceId"],
            "answers": ["type", "type.name", "type.fullyQualifiedName", "type.kind", "type.location", "mutatingMembers",
              "mutatingMembers.name", "mutatingMembers.fullyQualifiedName", "mutatingMembers.kind",
              "mutatingMembers.filePath", "mutatingMembers.line", "mutatingMembers.externalCallers",
              "mutatingMembers.externalCallers.callerPhase", "mutatingMembers.externalCallers.location",
              "mutatingMembers.mutationScopes", "summary", "limit", "hasMore", "totalMutatingMembers", "error",
              "category", "message"]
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
        List<(string Tool, IEnumerable<string> Arguments)> calls =
        [
            (Pack.Load!.Tool, Pack.Load.Args.Keys),
            (Pack.Load.Close, Pack.Load.CloseArgs.Keys),
            (Pack.Refresh!.Tool, Pack.Refresh.Args.Keys),
            (Pack.Readiness!.Tool, Pack.Readiness.Args.Keys),
            (Pack.Complexity!.Tool, [.. Pack.Complexity.Args.Keys, Pack.Complexity.Files]),
            (Pack.Mutations!.Tool, Pack.Mutations.Args.Keys),
            (Pack.Symbols!.Known, Pack.Symbols.KnownArgs.Keys),
            (Pack.Symbols.Tool, [.. Pack.Symbols.Args.Keys, Pack.Symbols.Page]),
        ];
        foreach (var (_, mapping) in Pack.Capabilities.Where(pair => pair.Value.Walk.Length is 0))
        {
            calls.Add((mapping.Tool, mapping.Args.Keys));
            if (mapping.Overloads is { } overloads)
            {
                calls.Add((overloads.Tool, [.. overloads.Args.Keys, overloads.Page]));
                calls.Add((mapping.Tool, [overloads.Arg]));
            }
        }

        calls
            .Select(call => call.Tool)
            .Distinct()
            .Should()
            .BeEquivalentTo(
                "workspace_load",
                "workspace_close",
                "workspace_reload",
                "workspace_readiness_report",
                "get_complexity_metrics",
                "find_references",
                "callers_callees",
                "symbol_search",
                "find_unused_symbols",
                "find_type_mutations"
            );
        foreach (var (tool, arguments) in calls)
        {
            Inputs(tool).Should().Contain(arguments, $"{tool} of {Pinned} takes every argument the pack sends it");
        }
    }

    [Fact]
    public void EveryAnswerFieldThePackReadsIsOneThePinnedVersionAnswers()
    {
        Answers(Pack.Load!.Tool).Should().Contain(Pack.Load.Value);
        var symbols = Pack.Symbols!;
        Answers(symbols.Tool)
            .Should()
            .Contain(
                new[] { symbols.Qualified, symbols.Name, symbols.Kind, symbols.Path, symbols.Value }
                    .Select(field => symbols.Items + "." + field)
                    .Append(symbols.Items)
                    .Append(symbols.More)
            );
        foreach (var (capability, mapping) in Pack.Capabilities.Where(pair => pair.Value.Walk.Length is 0))
        {
            var answers = Answers(mapping.Tool);
            answers.Should().Contain(mapping.Items, capability);
            answers.Should().Contain(mapping.Fields.Values.Select(field => mapping.Items + "." + field), capability);
            if (capability is Capabilities.ArchDeadCode)
            {
                // Not a question about a name, and an answer without a paging flag: cut when one more than asked comes.
                mapping.Truncated.Should().BeEmpty();
                mapping.Miss.Should().BeEmpty();
                continue;
            }

            answers.Should().Contain(mapping.Truncated, capability);
            mapping.Miss.Should().Contain("NotFound", "a name the workspace does not know answers category NotFound");
            if (mapping.Overloads is { } overloads)
            {
                var listed = Answers(overloads.Tool);
                listed.Should().Contain([overloads.Items, overloads.Items + "." + overloads.Value, overloads.Next]);
            }
        }

        Pack.Capabilities["code.impact"]
            .Walk.Should()
            .Be("code.callers", "impact walks the callers, not impact_analysis");
    }

    [Fact]
    public void DeadCodeIsReadWithTheReadOnlyToolWithoutPublicSymbols()
    {
        Pack.Only.Should().Contain(Capabilities.ArchDeadCode);
        var mapping = Pack.Capabilities[Capabilities.ArchDeadCode];
        mapping.Tool.Should().Be("find_unused_symbols");
        Pack.Capabilities.Values.Select(capability => capability.Tool)
            .Should()
            .NotContain(tool =>
                tool.Contains("remove", StringComparison.Ordinal) || tool.Contains("apply", StringComparison.Ordinal)
            );
        mapping.Args["workspaceId"].GetString().Should().Be("{load}");
        mapping.Args["limit"].GetString().Should().Be("{limit_more}", "one more than asked says the answer was cut");
        mapping
            .Args["includePublic"]
            .GetBoolean()
            .Should()
            .BeFalse("a library's public member may be used outside the solution");
        mapping.Args["excludeTests"].GetBoolean().Should().BeTrue();
        mapping.Args["excludeConventionInvoked"].GetBoolean().Should().BeTrue();
        mapping.Fields.Should().ContainKeys("name", "label", "path", "start_line", "related_name");
        mapping.Evidence.Should().Be("exact");
    }

    [Theory]
    [InlineData(
        """{"error":true,"category":"Timeout","message":"The Request timer expired"}""",
        "The Request timer expired"
    )]
    [InlineData("""{"error":"no such workspace"}""", "no such workspace")]
    [InlineData("""{"error":{"message":"nested"}}""", "nested")]
    public void AToolErrorSaysTheServersMessageWhetherErrorIsTheMessageOrOnlyAFlag(string answer, string message)
    {
        var result = new ModelContextProtocol.Protocol.CallToolResult
        {
            IsError = true,
            Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = answer }],
        };

        Harness
            .Providers.Mcp.McpMapping.ToolError("roslyn-backed-mcp", "workspace_load", result)
            .Detail.Should()
            .Be(message);
    }

    [Fact]
    public void TheWorkspaceIsClosedReloadedAndReportedByItsIdWithTheFieldsThePinnedVersionAnswers()
    {
        Pack.Load!.CloseArgs["workspaceId"].GetString().Should().Be("{load}");
        Pack.Refresh!.Args["workspaceId"].GetString().Should().Be("{load}");
        Pack.Refresh.Paths.Should().Contain(["*.slnx", "*.sln", "*.csproj"]);
        var readiness = Pack.Readiness!;
        readiness.Args["workspaceId"].GetString().Should().Be("{load}");
        Answers(readiness.Tool)
            .Should()
            .Contain([readiness.Verdict, readiness.Projects, readiness.Errors, readiness.Hint, readiness.Behind]);
    }

    [Fact]
    public void ComplexityIsMeasuredFromTheWorkspaceWithTheFieldsThePinnedVersionAnswers()
    {
        var complexity = Pack.Complexity!;
        complexity.Tool.Should().Be("get_complexity_metrics");
        complexity.Args["workspaceId"].GetString().Should().Be("{load}");
        complexity
            .Args["limit"]
            .GetInt32()
            .Should()
            .Be(complexity.Limit, "a full answer is split at the limit it asks");
        complexity.Limit.Should().Be(1000, "5.5.0 (as 5.4.1) refuses a limit above 1000 and has no paging");
        complexity.Files.Should().Be("filePaths");
        complexity.Batch.Should().BeInRange(1, 40);
        Answers(complexity.Tool)
            .Should()
            .Contain([
                complexity.Items,
                .. new[]
                {
                    complexity.Path,
                    complexity.Line,
                    complexity.Name,
                    complexity.Type,
                    complexity.Kind,
                    complexity.Value,
                    complexity.Maintainability,
                }.Select(field => complexity.Items + "." + field),
            ]);
    }

    [Fact]
    public void SideEffectsAreAskedPerTypeByItsNamesPositionWithTheFieldsThePinnedVersionAnswers()
    {
        var mutations = Pack.Mutations!;
        mutations.Tool.Should().Be("find_type_mutations");
        mutations.Args["workspaceId"].GetString().Should().Be("{load}");
        mutations.Args["filePath"].GetString().Should().Be("{file}");
        mutations.Args["line"].GetString().Should().Be("{line}");
        mutations.Args["column"].GetString().Should().Be("{column}", "5.5.0 finds the type by its name token");
        mutations.Args["limit"].GetInt32().Should().BePositive();
        mutations.Batch.Should().BeInRange(1, 8);
        Answers(mutations.Tool)
            .Should()
            .Contain([
                mutations.Type,
                mutations.Items,
                mutations.Truncated,
                .. new[]
                {
                    mutations.Name,
                    mutations.Kind,
                    mutations.Path,
                    mutations.Line,
                    mutations.Scopes,
                    mutations.Callers,
                }.Select(field => mutations.Items + "." + field),
                mutations.Items + "." + mutations.Callers + "." + mutations.Phase,
            ]);
    }
}
