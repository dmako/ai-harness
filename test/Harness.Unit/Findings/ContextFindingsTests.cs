using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Mcp.Context;
using Xunit;

namespace Harness.Unit.Findings;

public sealed class ContextFindingsTests
{
    private static Finding Note(string key, string project = "", params string[] evidence) =>
        new(
            new ArchitectureFinding
            {
                Key = key,
                Kind = "cycle",
                Level = "info",
                Title = "t " + key,
                Basis = "fact",
                Project = project,
                Evidence = evidence.Length is 0 ? null : evidence,
                Source = new("harness", ""),
            }
        );

    private static Dictionary<string, object?> Run(int budget, params FindingContextGroup[] groups) =>
        Run("change it", budget, groups);

    private static Dictionary<string, object?> Run(string task, int budget, params FindingContextGroup[] groups)
    {
        Dictionary<string, object?> output = new()
        {
            ["code"] = new List<Dictionary<string, object?>>
            {
                new() { ["path"] = "src/b/z.cs" },
                new() { ["path"] = "src/b/a.cs" },
                new() { ["path"] = "web/x.ts" },
            },
        };
        ContextFindings.Add(output, groups, task, budget);
        return output;
    }

    private static string[] Seen(Dictionary<string, object?> output) =>
        ((List<object>)output["findings"]!)
            .Cast<Dictionary<string, object?>>()
            .Select(f => f["key"] + " " + f["see"])
            .ToArray();

    [Fact]
    public void AFindingIsSeenByItsEvidenceElseInAProjectsOwnFolder()
    {
        var output = Run(
            100_000,
            new FindingContextGroup(
                "project",
                "",
                [
                    Note("evidence", "", "none", "web/x.ts:4 (X)"),
                    Note("csproj", "src/b/B.csproj"),
                    Note("json", "src/b/package.json", "README", "  "),
                    Note("pubspec", "src/b/pubspec.yaml"),
                    Note("folder", "src/b/"),
                    Note("root", "B.csproj"),
                    Note("elsewhere", "other"),
                    Note("nothing"),
                ]
            ),
            new FindingContextGroup(
                "workspace ws",
                "api",
                [
                    Note("member", "", "api: src/b/z.cs:2"),
                    Note("other", "", "web: src/b/z.cs:2"),
                    Note("own", "src/b/B.csproj", "src/b/z.cs:2"),
                ]
            )
        );

        Seen(output)
            .Should()
            .Equal(
                "evidence web/x.ts",
                "csproj src/b/a.cs",
                "json src/b/a.cs",
                "pubspec src/b/a.cs",
                "folder src/b/a.cs",
                "member src/b/z.cs"
            );
        output.Should().NotContainKey("omitted");
    }

    [Fact]
    public void FindingsAreOrderedByLevelAndCarryTheirDetails()
    {
        static Finding Marked(string key, FindingMark mark) => Note(key, "", "web/x.ts") with { Mark = mark };
        var detailed = Note("problem", "", "web/x.ts") with
        {
            Level = "problem",
            Status = "new",
            Confidence = 0.5,
            Rule = new RuleReference("mem_1") { Line = "layers" },
            Source = new("roslyn", "tool"),
        };
        var output = Run(
            100_000,
            new FindingContextGroup(
                "project",
                "",
                [
                    Marked("design", new() { State = "by_design", Reason = "why" }),
                    Marked(
                        "review",
                        new()
                        {
                            State = "review",
                            Reason = "why",
                            ReviewReason = "grew",
                        }
                    ),
                    Marked("task", new() { State = "task", TaskId = "T-1" }),
                    Marked("odd", new() { State = "other" }),
                    Note("warn", "", "web/x.ts") with
                    {
                        Level = "warn",
                    },
                    detailed,
                ]
            )
        );

        var found = ((List<object>)output["findings"]!).Cast<Dictionary<string, object?>>().ToArray();
        found.Select(f => f["key"]).Should().Equal("problem", "warn", "design", "review", "task", "odd");
        found[0]
            .Keys.Should()
            .Equal("key", "kind", "level", "basis", "source", "title", "see", "where", "status", "confidence", "rule");
        found[0]["source"].Should().Be("roslyn tool");
        found[0]["rule"].Should().Be("layers (mem_1)");
        found[0]["confidence"].Should().Be(0.5);
        found[1].Keys.Should().Equal("key", "kind", "level", "basis", "source", "title", "see", "where");
        found[1]["source"].Should().Be("harness");
        found
            .Skip(2)
            .Select(f => f.GetValueOrDefault("mark"))
            .Should()
            .Equal("by design: why", "back for review (grew); by design: why", "task T-1", null);
    }

    /// <summary>A template is hardly ever among the context's code, so the task decides (TASK-0307).</summary>
    [Theory]
    [InlineData("set limits in deploy/templates/web.yaml", true)]
    [InlineData("set limits in web.yaml", true)]
    [InlineData("clean up deploy/", true)]
    [InlineData("release the Helm chart", true)]
    [InlineData("draw a chart of the sales", false)]
    public void AChartsFindingIsSeenByATaskAboutTheChart(string task, bool seen)
    {
        var chart = Note("chart", "deploy", "deploy/templates/web.yaml (Deployment web)") with
        {
            Source = new("harness", DeploymentFindings.Tool),
        };
        var output = Run(task, 100_000, new FindingContextGroup("project", "", [chart, Note("code", "other")]));
        output.ContainsKey("findings").Should().Be(seen);
        var only = Run(task, 100_000, new FindingContextGroup("project", "", [chart]));
        Seen(only).Should().Equal(["chart deploy/templates/web.yaml"], "there is nothing but the chart");
    }

    [Fact]
    public void WhatDoesNotFitTheBudgetIsCountedAsOmitted()
    {
        var group = new FindingContextGroup("project", "", [Note("one", "", "web/x.ts"), Note("two", "", "web/x.ts")]);
        var none = Run(10, group);
        none.Should().NotContainKey("findings").And.NotContainKey("findings_rule");
        none["omitted"].Should().Be(2);
        var all = Run(100_000, group);
        var one = Run(ContextJson.Size(all) + 19, group);
        Seen(one).Should().Equal("one web/x.ts");
        one["omitted"].Should().Be(1);
        Run(10, new FindingContextGroup("project", "", [])).Keys.Should().Equal("code");
    }
}
