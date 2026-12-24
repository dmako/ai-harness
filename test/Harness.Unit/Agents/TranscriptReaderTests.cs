using System.Text;
using AwesomeAssertions;
using Harness.Core.Tasks;
using Harness.Infrastructure.Agents;
using Xunit;

namespace Harness.Unit.Agents;

/// <summary>The partial and malformed Codex lines; AgentUsageTests covers the usual rollout.</summary>
public sealed class TranscriptReaderTests
{
    private static string Line(string type, string payload) =>
        $$"""{"timestamp":"2026-12-01T10:00:00Z","type":"{{type}}","payload":{{payload}}}""";

    private static string Totals(string total) =>
        Line("event_msg", $$$"""{"type":"token_count","info":{"total_token_usage":{{{total}}}}}""");

    private static TranscriptRead Read(params string[] lines)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
            return TranscriptReader.Read("codex", "s", path, 0, [], TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LinesWithoutUsableDataAreSkippedAndKeepTheState()
    {
        var read = Read(
            """{"timestamp":"2026-12-01T10:00:00Z","type":"event_msg"}""",
            Line("event_msg", "42"),
            Line("turn_context", "{}"),
            Line("event_msg", """{"type":"token_count"}"""),
            Line("event_msg", """{"type":"token_count","info":null}"""),
            Line("event_msg", """{"type":"token_count","info":{}}"""),
            Totals("7"),
            Line("response_item", """{"type":"message"}""")
        );

        read.Entries.Should().BeEmpty();
        read.State.Should().BeEmpty();
    }

    [Fact]
    public void CachedInputIsTakenOutOfInputAndOneCounterGoingBackRestartsAllOfThem()
    {
        var read = Read(
            Line("turn_context", """{"model":"gpt-test"}"""),
            Line("turn_context", """{"model":""}"""),
            Totals(
                """{"input_tokens":100,"cached_input_tokens":60,"cache_write_input_tokens":10,"output_tokens":8,"reasoning_output_tokens":2}"""
            ),
            Totals("""{"input_tokens":10,"cached_input_tokens":60,"cache_write_input_tokens":10,"output_tokens":8}"""),
            Line("event_msg", """{"type":"task_complete","duration_ms":-5}""")
        );

        read.Entries.Select(entry => (entry.Model, entry.Tokens, entry.ActiveMs))
            .Should()
            .Equal(
                ("gpt-test", new TokenCounts(30, 60, 10, 8, 2), 0L),
                ("gpt-test", new TokenCounts(0, 60, 10, 8, 0), 0L),
                ("gpt-test", TokenCounts.Zero, 0L)
            );
        read.State["totals"]!.ToJsonString().Should().Be("[0,60,10,8,0]");
    }
}
