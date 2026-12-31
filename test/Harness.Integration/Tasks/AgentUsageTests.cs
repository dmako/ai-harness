using AwesomeAssertions;
using Harness.Core.Hooks;
using Harness.Core.Tasks;
using Harness.Infrastructure.Agents;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;
using Xunit;

namespace Harness.Integration.Tasks;

/// <summary>
/// Agent session usage read from fixture transcripts (TASK-0114): Claude Code transcripts with a resumed session's
/// copied history, repeated message lines and a subagent, and Codex rollouts with cumulative token counts.
/// </summary>
public sealed class AgentUsageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Nine = new(2026, 11, 8, 9, 0, 0, TimeSpan.Zero);

    private static string At(int minute, int second = 0) =>
        Nine.AddMinutes(minute).AddSeconds(second).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string Prompt(string session, int minute, int second = 0) =>
        $$"""{"type":"user","sessionId":"{{session}}","timestamp":"{{At(minute, second)}}","message":{"role":"user","content":"PRIVATE PROMPT"} }""";

    private static string ToolResult(string session, int minute, int second = 0) =>
        $$"""{"type":"user","sessionId":"{{session}}","timestamp":"{{At(minute, second)}}","message":{"role":"user","content":[{"type":"tool_result","content":"PRIVATE OUTPUT"}]} }""";

    private static string Assistant(
        string session,
        int minute,
        int second,
        string id,
        string model,
        int input,
        int output,
        int cacheRead = 0,
        int cacheWrite = 0,
        int thinking = 0,
        string split = ""
    ) =>
        $$"""{"type":"assistant","sessionId":"{{session}}","timestamp":"{{At(minute, second)}}","message":{"id":"{{id}}","model":"{{model}}","content":[{"type":"text","text":"PRIVATE ANSWER"}],"usage":{"input_tokens":{{input}},"cache_read_input_tokens":{{cacheRead}},"cache_creation_input_tokens":{{cacheWrite}},{{split}}"output_tokens":{{output}},"output_tokens_details":{"thinking_tokens":{{thinking}} } } } }""";

    private static string Codex(int minute, int second, string type, string payload) =>
        $$"""{"timestamp":"{{At(minute, second)}}","type":"{{type}}","payload":{{payload}}}""";

    private static string TokenCount(int minute, int second, int input, int cached, int output, int reasoning) =>
        Codex(
            minute,
            second,
            "event_msg",
            $$"""{"type":"token_count","info":{"total_token_usage":{"input_tokens":{{input}},"cached_input_tokens":{{cached}},"cache_write_input_tokens":0,"output_tokens":{{output}},"reasoning_output_tokens":{{reasoning}} } } }"""
        );

    [Fact]
    public void AClaudeSessionCountsEachMessageOnceSkipsResumedHistoryAndAddsItsSubagents()
    {
        using var s = new State("TASK-0001");
        const string Session = "c1";
        var main = s.Claude(
            Session,
            // the earlier session's history a resumed session's file starts with
            Assistant("old", -30, 0, "msg_old", "claude-opus-5-5", 1000, 1000),
            Prompt(Session, 60),
            // one message, its blocks on two lines with the same usage
            Assistant(Session, 60, 5, "msg_1", "claude-opus-5-5", 10, 20, 100, 50, 5),
            Assistant(Session, 60, 6, "msg_1", "claude-opus-5-5", 10, 20, 100, 50, 5),
            ToolResult(Session, 60, 10),
            Assistant(Session, 60, 20, "msg_2", "claude-opus-5-5", 1, 30),
            // half an hour idle, then a new turn on a dated model id
            Prompt(Session, 90),
            Assistant(Session, 90, 10, "msg_3", "claude-haiku-5-5-20261001", 5, 5)
        );
        s.Subagent(
            Session,
            "agent-a1",
            Prompt(Session, 60, 12),
            Assistant(Session, 60, 15, "msg_s", "claude-opus-5-5", 100, 100)
        );
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Claim, 59);
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Complete, 100);

        s.Refresh().Should().Be(1);

        var session = s.Session("TASK-0001");
        (session.InputTokens, session.CacheReadTokens, session.CacheWriteTokens, session.OutputTokens)
            .Should()
            .Be((116L, 100L, 50L, 155L));
        session.ReasoningTokens.Should().Be(5);
        session.Model.Should().Be("claude-haiku-5-5-20261001, claude-opus-5-5");
        session.ActiveMs.Should().Be(33_000, "20 s and 10 s of turns and 3 s of the subagent; not the idle half hour");
        (session.FirstActivity, session.LastActivity).Should().Be(("2026-11-08T10:00:00Z", "2026-11-08T10:30:10Z"));
        session.TranscriptPath.Should().Be(main);
        var opus = (111 * 4.0 + 100 * 0.2 + 50 * 5.0 + 150 * 20.0) / 1e6;
        var haiku = (5 * 0.1 + 5 * 0.5) / 1e6;
        session.CostUsd.Should().BeApproximately(opus + haiku, 1e-12);
        s.StoredText().Should().NotContain("PRIVATE");
    }

    [Fact]
    public void LaterReadsContinueFromTheOffsetAndARotatedFileIsReadAgain()
    {
        using var s = new State("TASK-0001");
        const string Session = "c2";
        var main = s.Claude(
            Session,
            Prompt(Session, 60),
            Assistant(Session, 60, 10, "msg_1", "claude-opus-5-5", 10, 10)
        );
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Claim, 59);
        s.Refresh();
        s.Session("TASK-0001").InputTokens.Should().Be(10);

        // a line still being written is left for the next read
        File.AppendAllText(
            main,
            Assistant(Session, 61, 0, "msg_2", "claude-opus-5-5", 7, 3) + "\n" + "{\"type\":\"assi"
        );
        s.Refresh();
        s.Session("TASK-0001").InputTokens.Should().Be(17);
        s.Refresh();
        s.Session("TASK-0001").InputTokens.Should().Be(17, "nothing new was read twice");

        File.WriteAllText(
            main,
            Prompt(Session, 62) + "\n" + Assistant(Session, 62, 5, "msg_9", "claude-opus-5-5", 2, 2) + "\n"
        );
        s.Refresh();
        (s.Session("TASK-0001").InputTokens, s.Session("TASK-0001").OutputTokens).Should().Be((2L, 2L));
    }

    [Fact]
    public void CodexCumulativeTokenCountsBecomeDeltasAndTurnsGiveActiveTime()
    {
        using var s = new State("TASK-0001");
        const string Thread = "01a1b887-9e86-7943-b0c9-8aa4caa8d75a";
        s.CodexRollout(
            Thread,
            Codex(60, 0, "session_meta", $$"""{"id":"{{Thread}}","cwd":"C:\\repo"}"""),
            Codex(60, 0, "turn_context", """{"model":"gpt-test","cwd":"C:\\repo"}"""),
            Codex(60, 1, "event_msg", """{"type":"task_started"}"""),
            Codex(60, 2, "response_item", """{"type":"message","content":"PRIVATE"}"""),
            TokenCount(60, 30, 1000, 800, 50, 10),
            TokenCount(61, 0, 3000, 2500, 120, 30),
            Codex(
                61,
                1,
                "event_msg",
                """{"type":"task_complete","duration_ms":60000,"last_agent_message":"PRIVATE"}"""
            ),
            // a resumed thread in a new process counts from zero again
            TokenCount(80, 0, 500, 0, 5, 0)
        );
        s.Record("codex", Thread, "TASK-0001", HookTaskActions.Claim, 59);

        s.Refresh(
            new PriceConfiguration
            {
                Input = 1,
                CachedInput = 0.1,
                Output = 10,
            }
        );

        var session = s.Session("TASK-0001");
        (session.InputTokens, session.CacheReadTokens, session.OutputTokens, session.ReasoningTokens)
            .Should()
            .Be((1000L, 2500L, 125L, 30L));
        session.ActiveMs.Should().Be(60_000);
        session.Model.Should().Be("gpt-test");
        session.CostUsd.Should().BeApproximately((1000 * 1 + 2500 * 0.1 + 125 * 10.0) / 1e6, 1e-12);
        s.StoredText().Should().NotContain("PRIVATE");
    }

    [Fact]
    public void ASessionsUsageIsSharedBetweenItsTasksByTimeAndAnUnknownModelHasNoPrice()
    {
        using var s = new State("TASK-0001", "TASK-0002");
        const string Session = "c3";
        s.Claude(
            Session,
            Prompt(Session, 60),
            Assistant(Session, 70, 0, "msg_a", "claude-opus-5-5", 1, 0),
            Assistant(Session, 82, 0, "msg_lead", "claude-opus-5-5", 20, 0),
            Assistant(Session, 110, 0, "msg_b", "model-nobody-prices", 300, 0)
        );
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Claim, 60);
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Complete, 80);
        s.Record("claude-code", Session, "TASK-0002", HookTaskActions.Claim, 85);

        s.Refresh();

        s.Session("TASK-0001").InputTokens.Should().Be(1);
        var second = s.Session("TASK-0002");
        second.InputTokens.Should().Be(320, "the work leading to the claim and all after it while still working");
        second.CostUsd.Should().BeNull("a model it used has no price");
    }

    [Fact]
    public void ASessionWithoutATranscriptKeepsNoUsageAndNoError()
    {
        using var s = new State("TASK-0001");
        s.Record("codex", "no-such-thread", "TASK-0001", HookTaskActions.Claim, 0);
        s.Refresh().Should().Be(1);
        var session = s.Session("TASK-0001");
        (session.InputTokens, session.CostUsd, session.TranscriptPath).Should().Be((0L, (double?)null, ""));
    }

    [Fact]
    public void ThePriceTableShipsClaudeModelsAndTheConfigurationOverridesOrAddsModels()
    {
        var shipped = ConfigurationLoader.Prices(new HarnessConfiguration());
        shipped.Find("claude-opus-5-5")!.Price.Should().Be(new ModelPrice(4, 0.2, 5, 8, 20));
        shipped.Find("claude-opus-5-6")!.Should().Be(new PriceMatch(new(4, 0.2, 5, 8, 20), "claude-opus-5-6", false));
        shipped.Find("CLAUDE-SONNET-5-5-20261001").Should().Be(shipped.Find("claude-sonnet-5-5"));
        shipped
            .Find("claude-opus-5")!
            .Price.Should()
            .Be(new ModelPrice(5, 0.5, 6.25, 10, 25), "not the longer opus-5-5 entry");
        shipped.Find("gpt-6.1-terra")!.Should().Be(new PriceMatch(new(1, 0.05, 1.25, 2, 5), "gpt-6.1-terra", false));
        shipped.Find("gpt-5.5")!.Price.CacheWrite.Should().Be(5, "it has no cache write price: that is plain input");
        shipped.Find("codex-auto-review").Should().BeNull("no price is published for it");
        shipped
            .Prices.Where(p => p.Key.StartsWith("claude-", StringComparison.Ordinal))
            .Should()
            .OnlyContain(p =>
                Math.Abs(p.Value.CacheWrite - 1.25 * p.Value.Input) < 1e-9
                && Math.Abs(p.Value.CacheWriteHour - 2 * p.Value.Input) < 1e-9
            );
        shipped.Find("gpt-test").Should().BeNull();

        var configured = ConfigurationLoader.Prices(
            new HarnessConfiguration
            {
                Pricing = new()
                {
                    ["claude-opus-5-5"] = new PriceConfiguration { Output = 30 },
                    ["gpt-test"] = new PriceConfiguration { Input = 2, Output = 8 },
                },
            }
        );
        configured.Find("claude-opus-5-5")!.Price.Should().Be(new ModelPrice(4, 0.2, 5, 8, 30));
        configured.Find("gpt-test")!.Price.Should().Be(new ModelPrice(2, 2, 2, 4, 8));
    }

    [Theory]
    [InlineData("claude-opus-5-5", false)]
    [InlineData("claude-opus-5-5-20261001", false)]
    [InlineData("claude-opus-5-5@20261001", false)]
    [InlineData("claude-opus-5-5-latest", false)]
    [InlineData("Claude-Opus-5-5[1m]", false)]
    [InlineData("claude-opus-5-5-20261001[1m]", false)]
    [InlineData("claude-opus-5-5-2026-10-01", false)]
    [InlineData("claude-opus-5-5-1", true)]
    [InlineData("claude-opus-5-55", true)]
    [InlineData("claude-opus-5-5-fast", true)]
    [InlineData("claude-opus-5-5-20269901", true)]
    [InlineData("claude-opus-5-5-20261001-v2", true)]
    public void OnlyADatedOrAliasIdOfAnEntryHasItsPriceWithoutAnEstimate(string model, bool estimated)
    {
        var match = ConfigurationLoader.Prices(new HarnessConfiguration()).Find(model)!;
        (match.Entry, match.Estimated).Should().Be(("claude-opus-5-5", estimated));
    }

    [Fact]
    public void AnOverrideWithoutTheHourRateKeepsItOrTakesTwiceItsOwnInputAndItCanBeSet()
    {
        using var s = new State();
        var global = Path.Combine(s.Directory, "global.toml");
        var project = Path.Combine(s.Directory, "project.toml");
        File.WriteAllText(
            global,
            """
            [pricing."claude-opus-5-5"]
            input = 1.0
            cached_input = 0.1
            cache_write = 1.25
            output = 5.0
            [pricing."claude-opus-5"]
            cache_write = 7.0
            [pricing."claude-sonnet-5"]
            cache_write_1h = 3.0
            [pricing."claude-haiku-4-5"]
            input = 1.0
            cache_write_1h = 1.5
            """
        );
        File.WriteAllText(project, "[pricing.\"claude-haiku-4-5\"]\ncache_write_1h = 1.75\n");

        var prices = ConfigurationLoader.Prices(ConfigurationLoader.LoadFiles(global, project).Value);

        prices.Find("claude-opus-5-5")!.Price.Should().Be(new ModelPrice(1, 0.1, 1.25, 2, 5), "its own price list");
        prices.Find("claude-opus-5")!.Price.Should().Be(new ModelPrice(5, 0.5, 7, 10, 25), "the shipped hour rate");
        prices.Find("claude-sonnet-5")!.Price.Should().Be(new ModelPrice(2, 0.2, 2.5, 3, 10));
        prices.Find("claude-haiku-4-5")!.Price.CacheWriteHour.Should().Be(1.75, "the project's own comes last");

        File.WriteAllText(project, "[pricing.\"gpt-test\"]\ncache_write_1h = -1\n");
        FluentActions
            .Invoking(() => ConfigurationLoader.LoadFiles("", project))
            .Should()
            .Throw<InvalidDataException>()
            .WithMessage("*pricing.gpt-test*");
    }

    private static string Split(int minutes, int hour) =>
        $$"""
            "cache_creation":{"ephemeral_5m_input_tokens":{{minutes}},"ephemeral_1h_input_tokens":{{hour}} },
            """.Trim();

    [Fact]
    public void CacheWritesForAnHourHaveTheirOwnPriceAndWhatTheSplitLeavesOutIsAFiveMinuteWrite()
    {
        using var s = new State("TASK-0001");
        const string Session = "c5";
        const string Opus = "claude-opus-5-5";
        s.Claude(
            Session,
            Prompt(Session, 60),
            // one message on two lines is counted once, its split too
            Assistant(Session, 60, 1, "m1", Opus, 0, 0, cacheWrite: 1000, split: Split(200, 800)),
            Assistant(Session, 60, 2, "m1", Opus, 0, 0, cacheWrite: 1000, split: Split(200, 800)),
            // only a part is split, no split at all, and one that names more than the total
            Assistant(Session, 60, 3, "m2", Opus, 0, 0, cacheWrite: 1000, split: Split(0, 300)),
            Assistant(Session, 60, 4, "m3", Opus, 0, 0, cacheWrite: 1000),
            Assistant(Session, 61, 5, "m4", Opus, 0, 0, cacheWrite: 100, split: Split(0, 500))
        );
        s.Subagent(
            Session,
            "agent-a1",
            Assistant(Session, 60, 6, "s1", Opus, 0, 0, cacheWrite: 500, split: Split(400, 100)),
            Assistant(Session, 60, 7, "s2", Opus, 0, 0, cacheWrite: 500, split: "\"cache_creation\":null,")
        );
        s.Record("claude-code", Session, "TASK-0001", HookTaskActions.Claim, 59);

        s.Refresh();
        s.Refresh();

        var session = s.Session("TASK-0001");
        (session.CacheWriteTokens, session.CacheWriteHourTokens).Should().Be((4100L, 1300L));
        session.CostUsd.Should().BeApproximately((2800 * 5.0 + 1300 * 8.0) / 1e6, 1e-12);
        session.CostEstimates.Should().BeEmpty();
    }

    [Fact]
    public void ACostWithAnotherModelsPriceNamesTheModelAndTheEntryAndAnExactOneIsNotMarked()
    {
        using var s = new State("TASK-0001", "TASK-0002");
        s.Claude(
            "guess",
            Assistant("guess", 60, 0, "a", "claude-opus-5-9", 10, 0),
            Assistant("guess", 60, 1, "b", "claude-opus-5-5-20261001", 10, 0)
        );
        s.Claude(
            "none",
            Assistant("none", 60, 0, "a", "claude-opus-5-9", 10, 0),
            Assistant("none", 60, 1, "b", "model-nobody-prices", 10, 0)
        );
        s.Record("claude-code", "guess", "TASK-0001", HookTaskActions.Claim, 59);
        s.Record("claude-code", "none", "TASK-0002", HookTaskActions.Claim, 59);

        s.Refresh();

        var guess = s.Session("TASK-0001");
        guess.CostUsd.Should().BeApproximately((10 * 5.0 + 10 * 4.0) / 1e6, 1e-12);
        guess.CostEstimates.Should().Equal(new PriceEstimate("claude-opus-5-9", "claude-opus-5"));
        var view = System.Text.Json.Nodes.JsonNode.Parse(
            Harness
                .Core.Serialization.HarnessJson.SerializeToNode(
                    TaskViews.Session(guess),
                    Harness.Core.Telemetry.TelemetryJson.Options
                )!
                .ToJsonString()
        )!;
        view["cost_estimates"]!
            .ToJsonString()
            .Should()
            .Be("""[{"model":"claude-opus-5-9","priced_as":"claude-opus-5"}]""");
        var none = s.Session("TASK-0002");
        (none.CostUsd, none.CostEstimates.Count).Should().Be(((double?)null, 0));
        TaskViews.Session(none).Should().NotContainKey("cost_estimates");

        // once the model has its own price, the mark goes
        AgentUsageRefresh.Refresh(
            s.Database,
            ConfigurationLoader.Prices(
                new HarnessConfiguration
                {
                    Pricing = new()
                    {
                        ["claude-opus-5-9"] = new() { Input = 6, Output = 30 },
                    },
                }
            ),
            s.Roots,
            cancellationToken: Token
        );
        s.Session("TASK-0001").CostEstimates.Should().BeEmpty();
    }

    [Fact]
    public void AnUpgradedDatabaseKeepsItsUsageAtTheFiveMinuteRateAndReadsOnWithTheSplit()
    {
        using var s = new State("TASK-0001");
        const string Session = "old";
        const string Opus = "claude-opus-5-5";
        var main = s.Claude(Session, Assistant(Session, 60, 0, "m1", Opus, 1, 0, cacheWrite: 1000));
        var path = Path.Combine(s.Directory, "old.db");
        using (
            var old = HarnessDatabase.Open(path, new StorageOptions(), MigrationCatalog.All.Take(31).ToArray(), Token)
        )
        {
            new TaskStore(old).Import(
                [new TaskDefinition { Id = "TASK-0001", Title = "old" }],
                "fixture",
                cancellationToken: Token
            );
            new TaskStore(old).RecordSession(
                "claude-code",
                Session,
                "TASK-0001",
                HookTaskActions.Claim,
                Nine.AddMinutes(59),
                Token
            );
            using var connection = old.OpenConnection();
            using var command = connection.CreateCommand();
            // what harness before the split stored: the file read to its end, and a cost that was a silent guess
            command.CommandText = """
                INSERT INTO agent_transcripts(client,session_id,path,offset,state,read_at)
                VALUES('claude-code',$session,$path,$offset,'{"model":"claude-opus-5-5","last_id":"m1"}','2026-11-08T10:00:01Z');
                INSERT INTO agent_usage(client,session_id,path,minute,model,input,cache_write,first_at,last_at)
                VALUES('claude-code',$session,$path,'2026-11-08T10:00','claude-opus-5-5',1,1000,
                    '2026-11-08T10:00:00.000000000Z','2026-11-08T10:00:00.000000000Z');
                UPDATE agent_sessions SET cache_write_tokens=1000,input_tokens=1,cost_usd=9;
                """;
            command.Parameters.AddWithValue("$session", Session);
            command.Parameters.AddWithValue("$path", main);
            command.Parameters.AddWithValue("$offset", new FileInfo(main).Length);
            command.ExecuteNonQuery();
        }

        using var database = HarnessDatabase.Open(path, cancellationToken: Token);
        var store = new TaskStore(database);
        AgentSession Read() => store.Sessions("TASK-0001", Token).Should().ContainSingle().Subject;
        var before = Read();
        (before.CacheWriteTokens, before.CacheWriteHourTokens, before.CostUsd)
            .Should()
            .Be((1000L, 0L, (double?)null), "a cost that may be an unmarked guess waits for the next refresh");

        var prices = ConfigurationLoader.Prices(new HarnessConfiguration());
        AgentUsageRefresh.Refresh(database, prices, s.Roots, cancellationToken: Token);
        Read().CostUsd.Should().BeApproximately((1 * 4.0 + 1000 * 5.0) / 1e6, 1e-12, "priced as before");

        // the same minute goes on with the split
        File.AppendAllText(
            main,
            Assistant(Session, 60, 9, "m2", Opus, 0, 0, cacheWrite: 1000, split: Split(0, 1000)) + "\n"
        );
        AgentUsageRefresh.Refresh(database, prices, s.Roots, cancellationToken: Token);
        var after = Read();
        (after.CacheWriteTokens, after.CacheWriteHourTokens).Should().Be((2000L, 1000L));
        after.CostUsd.Should().BeApproximately((1 * 4.0 + 1000 * 5.0 + 1000 * 8.0) / 1e6, 1e-12);
    }

    [Fact]
    public void NegativePricesAreRefusedInTheConfiguration()
    {
        using var s = new State();
        var path = Path.Combine(s.Directory, "config.toml");
        File.WriteAllText(path, "[pricing.\"gpt-test\"]\ninput = -1\n");
        FluentActions
            .Invoking(() => ConfigurationLoader.LoadFiles(path, ""))
            .Should()
            .Throw<InvalidDataException>()
            .WithMessage("*pricing.gpt-test*");
        File.WriteAllText(path, "[pricing.\"gpt-test\"]\ninput = 1.5\ncached_input = 0.15\noutput = 6\n");
        ConfigurationLoader.LoadFiles(path, "").Value.Pricing["gpt-test"].CachedInput.Should().Be(0.15);
    }

    private sealed class State : IDisposable
    {
        public State(params string[] tasks)
        {
            Directory = Path.Combine(Path.GetTempPath(), "harness-usage-" + Guid.NewGuid().ToString("N"));
            Roots = new(Path.Combine(Directory, "claude", "projects"), Path.Combine(Directory, "codex"));
            System.IO.Directory.CreateDirectory(Directory);
            Database = HarnessDatabase.Open(Path.Combine(Directory, "h.db"), cancellationToken: Token);
            Store = new(Database);
            Store.Import(
                tasks.Select(id => new TaskDefinition { Id = id, Title = id }).ToArray(),
                "fixture",
                cancellationToken: Token
            );
        }

        public string Directory { get; }
        public TranscriptRoots Roots { get; }
        public HarnessDatabase Database { get; }
        public TaskStore Store { get; }

        public string Claude(string session, params string[] lines) =>
            Write(Path.Combine(Roots.ClaudeProjects, "C--repo", session + ".jsonl"), lines);

        public void Subagent(string session, string agent, params string[] lines) =>
            Write(Path.Combine(Roots.ClaudeProjects, "C--repo", session, "subagents", agent + ".jsonl"), lines);

        public void CodexRollout(string thread, params string[] lines) =>
            Write(
                Path.Combine(
                    Roots.CodexHome,
                    "sessions",
                    "2026",
                    "11",
                    "08",
                    $"rollout-2026-11-08T10-00-00-{thread}.jsonl"
                ),
                lines
            );

        private static string Write(string path, string[] lines)
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, string.Join("\n", lines) + "\n");
            return path;
        }

        public void Record(string client, string session, string task, string action, int minute) =>
            Store.RecordSession(client, session, task, action, Nine.AddMinutes(minute), Token);

        public int Refresh(PriceConfiguration? gpt = null) =>
            AgentUsageRefresh.Refresh(
                Database,
                ConfigurationLoader.Prices(
                    new HarnessConfiguration { Pricing = gpt is null ? new() : new() { ["gpt-test"] = gpt } }
                ),
                Roots,
                cancellationToken: Token
            );

        public AgentSession Session(string task) => Store.Sessions(task, Token).Should().ContainSingle().Subject;

        public string StoredText()
        {
            using var connection = Database.OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT group_concat(state,' ') || (SELECT group_concat(model,' ') FROM agent_usage) FROM agent_transcripts";
            return command.ExecuteScalar() as string ?? "";
        }

        public void Dispose()
        {
            Database.Dispose();
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}
