using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Memory;
using Harness.Core.Projects;
using Harness.Mcp;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Unit.Tools;

/// <summary>The list tools page their results within the response budget (TASK-0250).</summary>
public sealed class ListPagingTests
{
    private const int Budget = 3_000;

    [Fact]
    public async Task GoalsCurrentPagesThroughTheServerAndEveryGoalComesOnce()
    {
        await using var session = new MemoryOnlySession(Enumerable.Range(0, 40).Select(i => Goal(i)).ToArray());
        var runtime = new HarnessRuntime("test", "commit", ".NET test", "windows/amd64") { ResponseBytes = Budget };
        List<string> ids = [];
        var cursor = "";
        for (var pages = 0; pages < 50; pages++)
        {
            var result = await HarnessMcpServer.CallAsync(
                new CallToolRequestParams
                {
                    Name = "goals_current",
                    Arguments = Arguments(cursor.Length is 0 ? "{}" : $"{{\"cursor\":\"{cursor}\"}}"),
                },
                session,
                runtime,
                TestContext.Current.CancellationToken
            );
            result.IsError.Should().NotBe(true);
            var text = ((TextContentBlock)result.Content[0]).Text;
            Encoding.UTF8.GetByteCount(text).Should().BeLessThanOrEqualTo(Budget);
            var page = JsonElement.Parse(text);
            page.GetProperty("total").GetInt32().Should().Be(40);
            ids.AddRange(page.GetProperty("memories").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
            result.StructuredContent!.Value.GetRawText().Should().Be(text);
            if (!page.TryGetProperty("next_cursor", out var next))
            {
                break;
            }

            page.GetProperty("truncated").GetBoolean().Should().BeTrue();
            cursor = next.GetString()!;
        }

        ids.Should().Equal(Enumerable.Range(0, 40).Select(i => $"mem_{i:D4}"));
    }

    [Fact]
    public async Task AWrongCursorIsAToolError()
    {
        await using var session = new MemoryOnlySession([Goal(0)]);
        var result = await HarnessMcpServer.CallAsync(
            new CallToolRequestParams { Name = "goals_current", Arguments = Arguments("{\"cursor\":\"nonsense\"}") },
            session,
            new HarnessRuntime("test", "commit", ".NET test", "windows/amd64"),
            TestContext.Current.CancellationToken
        );
        result.IsError.Should().BeTrue();
        ((TextContentBlock)result.Content[0]).Text.Should().Contain("cursor is malformed");
    }

    [Fact]
    public void ArchitectureFindingsPageTheirGroupsAndCutAGroupTooBigForAPage()
    {
        var groups = Enumerable
            .Range(0, 12)
            .Select(i => new JsonObject
            {
                ["where"] = $"src/Area{i}/",
                ["summary"] = "complexity",
                ["findings"] = new JsonArray([
                    .. Enumerable
                        .Range(0, i == 5 ? 400 : 3)
                        .Select(f =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["key"] = $"complexity:Area{i}.Method{f}",
                                    ["severity"] = "warn",
                                    ["message"] = $"Method{f} has cyclomatic complexity 2{f % 10}",
                                }
                        ),
                ]),
            });
        var pages = PageAll("architecture_findings", Result("groups", groups, ("rule", "ok")));
        pages
            .SelectMany(page => page["groups"]!.AsArray())
            .Select(g => g!["where"]!.GetValue<string>())
            .Should()
            .Equal(Enumerable.Range(0, 12).Select(i => $"src/Area{i}/"));
        var big = pages
            .SelectMany(page => page["groups"]!.AsArray())
            .Single(g => g!["where"]!.GetValue<string>() == "src/Area5/")!;
        big["findings"]!
            .AsArray()
            .Count.Should()
            .BeInRange(1, 399, "the group alone exceeded the budget and was trimmed");
        pages.Should().AllSatisfy(page => page["rule"]!.GetValue<string>().Should().Be("ok"));
    }

    [Fact]
    public void TaskBlueprintsPage()
    {
        var blueprints = Enumerable
            .Range(0, 30)
            .Select(i => new JsonObject
            {
                ["id"] = $"BP-{i:D3}",
                ["title"] = "Blueprint " + i,
                ["goal"] = new string('g', 300),
                ["tasks"] = 4,
            });
        var pages = PageAll("task_blueprints", Result("blueprints", blueprints));
        pages.Count.Should().BeGreaterThan(1);
        pages
            .SelectMany(page => page["blueprints"]!.AsArray())
            .Select(b => b!["id"]!.GetValue<string>())
            .Should()
            .Equal(Enumerable.Range(0, 30).Select(i => $"BP-{i:D3}"));
    }

    [Fact]
    public void ScmMergeRequestsPageAndADiffTooBigForAPageIsCutAndMarked()
    {
        var requests = Enumerable
            .Range(1, 60)
            .Select(i => new JsonObject
            {
                ["id"] = i,
                ["title"] = "Merge request number " + i,
                ["web_url"] = $"https://example.invalid/mr/{i}",
            });
        PageAll("scm_list_merge_requests", Result("merge_requests", requests, ("scm", "work")))
            .SelectMany(page => page["merge_requests"]!.AsArray())
            .Select(r => r!["id"]!.GetValue<int>())
            .Should()
            .Equal(Enumerable.Range(1, 60));

        var files = new[] { ("a.cs", 200), ("huge.cs", 50_000), ("b.cs", 200) }.Select(f => new JsonObject
        {
            ["old_path"] = f.Item1,
            ["new_path"] = f.Item1,
            ["diff"] = new string('+', f.Item2),
            ["truncated"] = false,
        });
        var pages = PageAll("scm_get_merge_request_diff", Result("files", files, ("truncated", false)));
        var huge = pages
            .SelectMany(page => page["files"]!.AsArray())
            .Single(f => f!["new_path"]!.GetValue<string>() == "huge.cs")!;
        huge["truncated"]!.GetValue<bool>().Should().BeTrue();
        huge["diff"]!.GetValue<string>().Should().EndWith("…");
        pages.SelectMany(page => page["files"]!.AsArray()).Should().HaveCount(3);
    }

    [Fact]
    public void AnItemWithoutAnythingToCutKeepsItsFields()
    {
        var item = new JsonObject { ["id"] = new string('x', 5000), ["count"] = 3 };
        var fitted = (JsonObject)ListPaging.Fit(item, 200, null);
        fitted.Select(p => p.Key).Should().Equal("id", "count");
        Encoding.UTF8.GetByteCount(ResultPages.Text(fitted)).Should().BeLessThanOrEqualTo(200);
    }

    [Fact]
    public void EveryPagedToolsSchemaTakesACursorAndDescribesThePage()
    {
        var assembly = typeof(ListPaging).Assembly;
        foreach (var (tool, paged) in ListPaging.Tools)
        {
            using var stream = assembly.GetManifestResourceStream($"Harness.Mcp.Schemas.{tool}.json")!;
            using var reader = new StreamReader(stream);
            var schema = JsonElement.Parse(reader.ReadToEnd());
            schema
                .GetProperty("inputSchema")
                .GetProperty("properties")
                .TryGetProperty("cursor", out _)
                .Should()
                .BeTrue(tool);
            var output = schema.GetProperty("outputSchema").GetProperty("properties");
            foreach (var field in new[] { paged.List, "total", "next_cursor", "truncated" })
            {
                output.TryGetProperty(field, out _).Should().BeTrue($"{tool} describes {field}");
            }
        }
    }

    private static List<JsonObject> PageAll(string tool, JsonObject result)
    {
        List<JsonObject> pages = [];
        var cursor = "";
        while (pages.Count < 100)
        {
            var arguments = cursor.Length is 0 ? null : Arguments($"{{\"cursor\":\"{cursor}\"}}");
            var page = ListPaging.Page(tool, arguments, JsonElement.Parse(result.ToJsonString()), Budget)!;
            Encoding.UTF8.GetByteCount(ResultPages.Text(page)).Should().BeLessThanOrEqualTo(Budget);
            pages.Add(page);
            if (page["next_cursor"] is not { } next)
            {
                break;
            }

            cursor = next.GetValue<string>();
        }

        return pages;
    }

    private static JsonObject Result(
        string list,
        IEnumerable<JsonObject> items,
        params (string Name, JsonNode? Value)[] rest
    )
    {
        var result = new JsonObject { [list] = new JsonArray([.. items]) };
        foreach (var (name, value) in rest)
        {
            result[name] = value;
        }

        return result;
    }

    private static Dictionary<string, JsonElement> Arguments(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    private static MemoryRecord Goal(int index)
    {
        var at = new MemoryTimestamp(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return new MemoryRecord(
            $"mem_{index:D4}",
            "goal",
            "Goal number " + index + ": " + new string('g', 200),
            MemoryScope.Project,
            new MemorySource("user", "", "test"),
            null,
            "",
            "",
            null,
            null,
            at,
            at
        );
    }

    /// <summary>A state session that only answers memory searches.</summary>
    private sealed class MemoryOnlySession(IReadOnlyList<MemoryRecord> memories) : IHarnessStateSession, IMemorySession
    {
        public Task<MemorySearchResult> SearchMemoryAsync(MemoryQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new MemorySearchResult(memories.Take(query.Limit).ToArray()));

        public Task<IReadOnlyDictionary<string, object?>> DiagnosticsAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task PutAsync(string key, string value, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<MemoryPutResult> PutMemoryAsync(MemoryInput input, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MemoryPutResult> SupersedeMemoryAsync(
            string id,
            MemoryInput input,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<MemoryDetail> ReadMemoryAsync(string id, bool history, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<MemoryProposalResult> ProposeMemoryAsync(
            MemoryProposalInput input,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<IReadOnlyList<MemoryProposal>> ListProposalsAsync(
            string status,
            int limit,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<MemoryApprovalResult> ApproveMemoryAsync(
            string id,
            MemoryApprovalInput input,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();

        public Task<MemoryProposal> RejectMemoryAsync(
            string id,
            string by,
            string note,
            CancellationToken cancellationToken
        ) => throw new NotSupportedException();
    }
}
