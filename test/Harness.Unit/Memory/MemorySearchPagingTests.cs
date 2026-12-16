using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Memory;
using Harness.Core.Serialization;
using Harness.Mcp;
using Harness.Mcp.Memory;
using Xunit;

namespace Harness.Unit.Memory;

/// <summary>memory_search in pages (TASK-0248): cursor, next_cursor, total, truncated and the response budget.</summary>
public sealed class MemorySearchPagingTests
{
    private const int Budget = 4_000;
    private const string Full = "{\"detail\":\"full\"}";

    [Fact]
    public async Task FollowingNextCursorReturnsEveryMemoryExactlyOnce()
    {
        var session = new FakeMemorySession(Enumerable.Range(0, 47).Select(i => Memory(i, "fact " + i)).ToArray());
        List<string> ids = [];
        var cursor = "";
        var pages = 0;
        do
        {
            var page = await Search(
                session,
                Budget,
                cursor.Length is 0 ? "{\"limit\":10}" : $"{{\"limit\":10,\"cursor\":\"{cursor}\"}}"
            );
            page.GetProperty("total").GetInt32().Should().Be(47);
            ids.AddRange(page.GetProperty("memories").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString()! : "";
            pages++;
        } while (cursor.Length is not 0 && pages < 100);

        ids.Should().Equal(Enumerable.Range(0, 47).Select(Id));
        pages.Should().Be(5);
    }

    [Fact]
    public async Task ThePageStopsBeforeTheBudgetAndSaysItWasTruncated()
    {
        var longContent = new string('x', 900);
        var session = new FakeMemorySession(Enumerable.Range(0, 30).Select(i => Memory(i, longContent)).ToArray());
        List<string> ids = [];
        var cursor = "";
        do
        {
            var text = await SearchText(
                session,
                Budget,
                cursor.Length is 0 ? "{\"limit\":100}" : $"{{\"limit\":100,\"cursor\":\"{cursor}\"}}"
            );
            Encoding.UTF8.GetByteCount(text).Should().BeLessThanOrEqualTo(Budget);
            var page = JsonElement.Parse(text);
            var count = page.GetProperty("memories").GetArrayLength();
            count.Should().BeInRange(1, 99);
            ids.AddRange(page.GetProperty("memories").EnumerateArray().Select(m => m.GetProperty("id").GetString()!));
            cursor = page.TryGetProperty("next_cursor", out var next) ? next.GetString()! : "";
            if (cursor.Length is not 0)
            {
                page.GetProperty("truncated").GetBoolean().Should().BeTrue();
            }
        } while (cursor.Length is not 0);

        ids.Should().Equal(Enumerable.Range(0, 30).Select(Id));
    }

    [Fact]
    public async Task AMemoryLargerThanTheBudgetIsCutToFitAndThePagingGoesOn()
    {
        var session = new FakeMemorySession([
            Memory(0, "small"),
            Memory(1, new string('é', 10_000)),
            Memory(2, "after"),
        ]);
        var first = JsonElement.Parse(await SearchText(session, Budget, Full));
        first.GetProperty("memories").GetArrayLength().Should().Be(1);
        first.GetProperty("truncated").GetBoolean().Should().BeTrue();

        var text = await SearchText(
            session,
            Budget,
            $"{{\"detail\":\"full\",\"cursor\":\"{first.GetProperty("next_cursor").GetString()}\"}}"
        );
        Encoding.UTF8.GetByteCount(text).Should().BeLessThanOrEqualTo(Budget);
        var second = JsonElement.Parse(text);
        var cut = second.GetProperty("memories")[0];
        cut.GetProperty("id").GetString().Should().Be(Id(1));
        cut.GetProperty("content_truncated").GetBoolean().Should().BeTrue();
        cut.GetProperty("content").GetString().Should().EndWith("…");
        second.GetProperty("truncated").GetBoolean().Should().BeTrue();

        var third = await Search(
            session,
            Budget,
            $"{{\"detail\":\"full\",\"cursor\":\"{second.GetProperty("next_cursor").GetString()}\"}}"
        );
        third.GetProperty("memories")[0].GetProperty("id").GetString().Should().Be(Id(2));
        third.TryGetProperty("next_cursor", out _).Should().BeFalse();
        third.TryGetProperty("truncated", out _).Should().BeFalse();
    }

    [Fact]
    public async Task AWholeListThatFitsHasNoCursorAndIsNotTruncated()
    {
        var session = new FakeMemorySession([Memory(0, "a"), Memory(1, "b")]);
        var page = await Search(session, Budget, "{}");
        page.GetProperty("total").GetInt32().Should().Be(2);
        page.GetProperty("memories").GetArrayLength().Should().Be(2);
        page.TryGetProperty("next_cursor", out _).Should().BeFalse();
        page.TryGetProperty("truncated", out _).Should().BeFalse();
    }

    [Theory]
    [InlineData("not a cursor!")]
    [InlineData("bm90LWEtY3Vyc29y")]
    public async Task AMalformedCursorIsRejected(string cursor)
    {
        var session = new FakeMemorySession([Memory(0, "a")]);
        var search = () => Search(session, Budget, $"{{\"cursor\":\"{cursor}\"}}");
        (await search.Should().ThrowAsync<ArgumentException>()).WithMessage("cursor is malformed*");
    }

    [Fact]
    public async Task ACursorOfAnotherQueryIsRejected()
    {
        var session = new FakeMemorySession(Enumerable.Range(0, 30).Select(i => Memory(i, "fact")).ToArray());
        var first = await Search(session, Budget, "{\"query\":\"fact\",\"limit\":5}");
        var cursor = first.GetProperty("next_cursor").GetString();

        var other = () => Search(session, Budget, $"{{\"query\":\"other\",\"cursor\":\"{cursor}\"}}");
        (await other.Should().ThrowAsync<ArgumentException>()).WithMessage("cursor belongs to a different query*");

        // the page size may change between pages of one query
        var same = await Search(session, Budget, $"{{\"query\":\"fact\",\"limit\":7,\"cursor\":\"{cursor}\"}}");
        same.GetProperty("memories")[0].GetProperty("id").GetString().Should().Be(Id(5));
    }

    [Fact]
    public void QueryKeysIgnoreThePagingArgumentsAndTheirOrder()
    {
        static Dictionary<string, JsonElement> Arguments(string json) =>
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        ResultPages
            .QueryKey("memory_search", Arguments("{\"query\":\"a\",\"types\":[\"fact\"],\"limit\":3,\"cursor\":\"x\"}"))
            .Should()
            .Be(ResultPages.QueryKey("memory_search", Arguments("{\"types\":[\"fact\"],\"query\":\"a\"}")));
        ResultPages
            .QueryKey("memory_search", Arguments("{\"query\":\"a\"}"))
            .Should()
            .NotBe(ResultPages.QueryKey("memory_search", Arguments("{\"query\":\"b\"}")));
    }

    [Fact]
    public async Task TheSummaryIsTheDefaultAndCutsContentWithAMarker()
    {
        var content = string.Join(' ', Enumerable.Repeat("word", 80));
        var session = new FakeMemorySession([Memory(0, content), Memory(1, "short")]);
        var page = await Search(session, 100_000, "{}");
        var cut = page.GetProperty("memories")[0];
        cut.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("id", "type", "content");
        cut.GetProperty("content").GetString().Should().EndWith("…");
        cut.GetProperty("content").GetString()!.Length.Should().BeLessThanOrEqualTo(MemoryTools.SummaryLength + 1);
        page.GetProperty("memories")[1].GetProperty("content").GetString().Should().Be("short");
        page.GetProperty("hint").GetString().Should().Contain("memory_get");

        var full = await Search(session, 100_000, Full);
        full.GetProperty("memories")[0].GetProperty("content").GetString().Should().Be(content);
        full.GetProperty("memories")[0].GetProperty("source_ref").GetString().Should().Be("TASK-0248");
        full.TryGetProperty("hint", out _).Should().BeFalse();
    }

    [Fact]
    public async Task ASummaryPageOfTypicalMemoriesIsAboutAThirdOfTheFullPage()
    {
        // typical: about 400 characters of content, as the project's own memories average
        var content = string.Join(' ', Enumerable.Repeat("Harness keeps the answer", 17));
        var session = new FakeMemorySession(Enumerable.Range(0, 100).Select(i => Memory(i, content)).ToArray());
        var summary = await SearchText(session, 1_000_000, "{\"limit\":100}");
        var full = await SearchText(session, 1_000_000, "{\"limit\":100,\"detail\":\"full\"}");
        JsonElement.Parse(summary).GetProperty("memories").GetArrayLength().Should().Be(100);
        JsonElement.Parse(full).GetProperty("memories").GetArrayLength().Should().Be(100);
        ((double)summary.Length / full.Length).Should().BeLessThanOrEqualTo(0.34);
    }

    [Theory]
    [InlineData("goals_current", "{}")]
    [InlineData("constraints_current", "{}")]
    [InlineData("decisions_for", "{\"scope\":\"project\"}")]
    public async Task TheAreaToolsKeepFullMemories(string tool, string json)
    {
        var content = string.Join(' ', Enumerable.Repeat("word", 80));
        var session = new FakeMemorySession([Memory(0, content)]);
        var result = await MemoryTools.CallAsync(
            tool,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json),
            session,
            "test",
            TestContext.Current.CancellationToken
        );
        var memory = JsonElement.Parse(HarnessJson.Serialize(result)).GetProperty("memories")[0];
        memory.GetProperty("content").GetString().Should().Be(content);
        memory.GetProperty("source_ref").GetString().Should().Be("TASK-0248");
    }

    [Fact]
    public async Task AnUnknownDetailIsRejected()
    {
        var session = new FakeMemorySession([Memory(0, "a")]);
        var search = () => Search(session, Budget, "{\"detail\":\"brief\"}");
        (await search.Should().ThrowAsync<ArgumentException>()).WithMessage("detail must be summary or full*");
    }

    private static async Task<JsonElement> Search(FakeMemorySession session, int budget, string json) =>
        JsonElement.Parse(await SearchText(session, budget, json));

    private static async Task<string> SearchText(FakeMemorySession session, int budget, string json)
    {
        var result = await MemoryTools.CallAsync(
            "memory_search",
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json),
            session,
            "test",
            TestContext.Current.CancellationToken,
            budget
        );
        return HarnessJson.Serialize(
            result,
            new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }
        );
    }

    // as harness writes them: mem_ and 16 hex digits
    private static string Id(int index) =>
        "mem_" + index.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);

    private static MemoryRecord Memory(int index, string content)
    {
        var at = new MemoryTimestamp(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        return new MemoryRecord(
            Id(index),
            "fact",
            content,
            MemoryScope.Project,
            new MemorySource("agent", "TASK-0248", "claude-code 2.1.341"),
            null,
            "",
            "",
            null,
            null,
            at,
            at
        );
    }

    private sealed class FakeMemorySession(IReadOnlyList<MemoryRecord> memories) : IMemorySession
    {
        public Task<MemorySearchResult> SearchMemoryAsync(MemoryQuery query, CancellationToken cancellationToken) =>
            Task.FromResult(new MemorySearchResult(memories.Take(query.Limit).ToArray()));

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
