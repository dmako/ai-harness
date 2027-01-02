using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// A walk (code.impact) call by call: which members it asks for their callers and in what order, when it stops, and
/// what it makes of the answers (ARCH-0134).
/// </summary>
public sealed class ImpactWalkTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("harness-walk-").FullName;
    private readonly Dictionary<string, JsonObject> _answers = new(StringComparer.Ordinal);

    /// <summary>What happened, in order: each name asked ("name?"), its answer sent ("name."), and the questions.</summary>
    private readonly ConcurrentQueue<string> _log = [];
    private readonly ConcurrentQueue<(ProviderResult Result, string Query)> _hops = [];
    private readonly ConcurrentQueue<int> _limits = [];
    private Func<string, CancellationToken, Task> _asking = (_, _) => Task.CompletedTask;
    private JsonObject _symbols = new() { ["symbols"] = new JsonArray() };
    private int _depth;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task EachMemberIsAskedOnceOneAfterAnotherAndReported()
    {
        // B's parameters and A's second call site are no new members; A <- Start is a cycle
        Callers("Start", Caller("A(int)"), Caller("B"), Caller("A(string)"));
        Callers("A", Caller("Start()"), Caller("C"));
        Callers("B", Caller("C()"), Caller("D"));
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start"), Token);

        string[] asked = ["Start", "A", "B", "C", "D"];
        _log.Should().Equal(asked.SelectMany(name => new[] { name + "?", name + "." }));
        Found(impact).Should().Equal(("A(int)", 1), ("B", 1), ("C", 2), ("D", 2));
        (impact.Error, impact.Truncated, impact.TimedOut, impact.Note).Should().Be((null, false, false, ""));

        _hops.Select(hop => hop.Query).Should().Equal(asked);
        _hops.Select(hop => hop.Result.Items.Count).Should().Equal(3, 2, 2, 0, 0);
        _hops.Select(hop => hop.Result.Bytes).Should().Equal(asked.Select(Bytes));
        _hops.Should().OnlyContain(hop => hop.Result.Error == null && !hop.Result.Truncated && !hop.Result.TimedOut);
        impact.Bytes.Should().Be(asked.Sum(Bytes));
        _limits.Should().OnlyContain(limit => limit == 200, "a hop asks for more than the walk's own limit");
    }

    [Theory]
    [InlineData(0, 4)]
    [InlineData(2, 2)]
    public async Task TheWalkEndsAtTheMappingsDepth(int depth, int hops)
    {
        _depth = depth;
        for (var index = 0; index < 6; index++)
        {
            Callers("M" + index, Caller("M" + (index + 1)));
        }

        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "M0"), Token);

        Found(impact).Should().Equal(Enumerable.Range(1, hops).Select(hop => ("M" + hop, hop)));
        impact.Truncated.Should().BeFalse("the depth is what was asked for");
        Asked().Should().HaveCount(hops);
    }

    [Theory]
    [InlineData(3, 3, false)]
    [InlineData(2, 2, true)]
    [InlineData(0, 3, false)]
    public async Task TheAnswerIsCutOnlyWhenOneMoreMemberWouldHaveBeenAdded(int limit, int found, bool truncated)
    {
        // what is outside the path does not count, and the walk goes on through it
        Callers("Start", Caller("Out", "test/T.cs"), Caller("A"), Caller("Far", "src2/F.cs"), Caller("Nowhere", ""));
        Callers("Out", Caller("B"), Caller("Beyond", "test/T.cs"));
        Callers("Beyond", Caller("C"));
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start", "src", limit), Token);

        Found(impact).Should().Equal(new[] { ("A", 1), ("B", 2), ("C", 3) }.Take(found));
        impact.Truncated.Should().Be(truncated);
        string[] asked = ["Start", "Out", "A", "Far", "Nowhere", "B", "Beyond", "C"];
        Asked().Should().Equal(truncated ? asked.TakeWhile(name => name is not "C") : asked);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(21, true)]
    public async Task WithoutALimitTwentyMembersAreAnswered(int callers, bool truncated)
    {
        Callers("Start", [.. Enumerable.Range(0, callers).Select(index => Caller("M" + index))]);
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start"), Token);

        impact.Items.Should().HaveCount(20);
        impact.Truncated.Should().Be(truncated);
        Asked().Should().HaveCount(truncated ? 1 : 21, "a cut answer ends the walk");
    }

    [Theory]
    [InlineData(ProviderLimits.WalkCalls - 1, false)]
    [InlineData(ProviderLimits.WalkCalls, true)]
    public async Task AWalkMakesAtMostItsBoundOfCalls(int callers, bool truncated)
    {
        Callers("Start", [.. Enumerable.Range(0, callers).Select(index => Caller("M" + index))]);
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start", Limit: 1000), Token);

        impact.Items.Should().HaveCount(callers);
        impact.Truncated.Should().Be(truncated);
        Asked().Should().HaveCount(ProviderLimits.WalkCalls);
        _hops.Should().HaveCount(ProviderLimits.WalkCalls);
    }

    [Fact]
    public async Task AMemberIsNamedByItsFullNameElseItsNameAndKeepsItsLabel()
    {
        Callers(
            "Start",
            new() { ["name"] = "Short", ["label"] = "reads" },
            new() { ["label"] = "nameless" },
            new()
            {
                ["name"] = "Own",
                ["member"] = "App.Full(int)",
                ["label"] = "",
            }
        );
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start"), Token);

        impact
            .Items.Select(item => (item.Name, item.QualifiedName ?? "", item.Label))
            .Should()
            .Equal(("Short", "", "reads"), ("Own", "App.Full(int)", "calls"));
        Asked().Should().Equal("Start", "Short", "App.Full");
    }

    [Fact]
    public async Task AFailedCallOfTheFirstHopIsTheAnswerALaterOneIsPassedOver()
    {
        // the short name stands for two symbols: the first is answered, the second is not
        Listed("App.One.Run", "App.Two.Run");
        Callers("App.One.Run", Caller("App.A"), Caller("App.B"));
        Callers("App.A", Caller("App.C"));
        _answers["App.Two.Run"] = InMemoryServer.Text("""{"error":"two is broken"}""", error: true);
        _answers["App.B"] = InMemoryServer.Text("""{"error":"b is broken"}""", error: true);
        await using var provider = Provider();

        var failed = await provider.ExecuteAsync(new(Capabilities.Impact, "Run"), Token);

        failed.Error.Should().BeOfType<ProviderException>().Which.Detail.Should().Be("two is broken");
        failed.Items.Should().BeEmpty();
        failed.Bytes.Should().Be(Bytes("App.One.Run") + Bytes("App.Two.Run"));
        _hops.Select(hop => hop.Query).Should().Equal("App.One.Run", "App.Two.Run");
        _hops.Last().Result.Error!.Message.Should().Be(failed.Error.Message);

        _hops.Clear();
        var walked = await provider.ExecuteAsync(new(Capabilities.Impact, "App.One.Run"), Token);

        walked.Error.Should().BeNull();
        Found(walked).Should().Equal(("App.A", 1), ("App.B", 1), ("App.C", 2));
        walked.Truncated.Should().BeFalse();
        walked.Bytes.Should().Be(new[] { "App.One.Run", "App.A", "App.B", "App.C" }.Sum(Bytes));
        _hops
            .Select(hop => (hop.Query, hop.Result.Error is not null))
            .Should()
            .Equal(("App.One.Run", false), ("App.A", false), ("App.B", true), ("App.C", false));
    }

    [Fact]
    public async Task ALaterCallThatTimesOutMarksTheAnswer()
    {
        Callers("Start", Caller("Slow"), Caller("B"));
        Callers("B", Caller("C"));
        _asking = (name, token) => name is "Slow" ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        await using var provider = Provider(timeoutMs: 2000);

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Start"), Token);

        impact.Error.Should().BeNull();
        impact.TimedOut.Should().BeTrue();
        Found(impact).Should().Equal(("Slow", 1), ("B", 1), ("C", 2));
        _hops
            .Select(hop => (hop.Query, hop.Result.TimedOut))
            .Should()
            .Equal(("Start", false), ("Slow", true), ("B", false), ("C", false));
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public async Task ANameOfMoreSymbolsThanTheBoundCutsTheAnswer(int symbols, bool truncated)
    {
        Listed([.. Enumerable.Range(0, symbols).Select(index => $"App.Type{index}.Run")]);
        Callers("App.Type0.Run", Caller("App.Type1.Run"), Caller("A"));
        await using var provider = Provider();

        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "Run"), Token);

        Found(impact).Should().Equal(("A", 1));
        impact.Truncated.Should().Be(truncated);
        impact.Note.Should().StartWith($"Run names {symbols} symbols, ");
        _hops
            .Select(hop => hop.Query)
            .Should()
            .Equal(Enumerable.Range(0, 10).Select(index => $"App.Type{index}.Run").Append("A"));
    }

    [Fact]
    public async Task TheQuestionStaysOpenForTheWholeWalk()
    {
        Callers("Start", Caller("A"));
        Callers("A", Caller("B"));
        await using var provider = Provider(shared: true);

        await provider.ExecuteAsync(new(Capabilities.Impact, "Start"), Token);

        await ProviderFixture.EventuallyAsync(() => _log.Contains("closed"));
        _log.Should().Equal("open", "Start?", "Start.", "A?", "A.", "B?", "B.", "closed");
    }

    [Fact]
    public async Task ACancelledWalkAsksNoMoreAndEndsItsQuestion()
    {
        Callers("Start", Caller("A"), Caller("B"));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _asking = (name, _) => name is "A" ? cancelled.CancelAsync() : Task.CompletedTask;
        await using var provider = Provider(shared: true);

        await provider
            .Awaiting(walked => walked.ExecuteAsync(new(Capabilities.Impact, "Start"), cancelled.Token))
            .Should()
            .ThrowAsync<OperationCanceledException>();

        await ProviderFixture.EventuallyAsync(() => _log.Contains("closed"));
        Asked().Should().Equal("Start", "A");
        _hops.Select(hop => hop.Query).Should().Equal("Start");
    }

    private static JsonObject Caller(string member, string file = "src/App.cs") =>
        new() { ["member"] = member, ["file"] = file };

    private void Callers(string name, params JsonObject[] callers) =>
        _answers[name] = InMemoryServer.Text(new JsonObject { ["callers"] = new JsonArray(callers) }.ToJsonString());

    /// <summary>The symbols the search lists for any short name.</summary>
    private void Listed(params string[] symbols) =>
        _symbols = new()
        {
            ["symbols"] = new JsonArray([
                .. symbols.Select(name => new JsonObject { ["full"] = name, ["handle"] = name }),
            ]),
        };

    private static IEnumerable<(string Name, int Depth)> Found(ProviderResult result) =>
        result.Items.Select(item => (item.QualifiedName!, item.Depth));

    private IEnumerable<string> Asked() =>
        _log.Where(entry => entry.EndsWith('?', StringComparison.Ordinal)).Select(entry => entry[..^1]);

    private int Bytes(string name) =>
        Encoding.UTF8.GetByteCount(Answer(name)["content"]![0]!["text"]!.GetValue<string>());

    /// <summary>A name that was given no callers has none; a short one (Run) is not a full name.</summary>
    private JsonObject Answer(string name) =>
        _answers.GetValueOrDefault(name)
        ?? (
            name is "Run" ? InMemoryServer.Text("no such name", error: true) : InMemoryServer.Text("""{"callers":[]}""")
        );

    private async Task<JsonObject> AnswerAsync(string tool, JsonObject arguments, CancellationToken cancellationToken)
    {
        if (tool is "symbols")
        {
            return InMemoryServer.Text(_symbols.ToJsonString());
        }

        var name = arguments["name"]!.GetValue<string>();
        _log.Enqueue(name + "?");
        _limits.Enqueue(arguments["limit"]!.GetValue<int>());
        await _asking(name, cancellationToken);
        await Task.Yield();
        _log.Enqueue(name + ".");
        return Answer(name).DeepClone().AsObject();
    }

    private GenericMcpProvider Provider(int timeoutMs = ProviderFixture.HangGuardMs, bool shared = false)
    {
        static Dictionary<string, JsonElement> Args(params (string Name, string Value)[] args) =>
            args.ToDictionary(
                arg => arg.Name,
                arg => JsonSerializer.SerializeToElement(arg.Value),
                StringComparer.Ordinal
            );
        var overloads = _symbols["symbols"]!.AsArray().Count > 0;
        var provider = new GenericMcpProvider(
            "walked",
            new()
            {
                Type = "mcp",
                Command = "in-memory",
                TimeoutMs = timeoutMs,
                Shared = shared,
                Symbols = overloads
                    ? new()
                    {
                        Known = "callers",
                        Tool = "symbols",
                        Args = Args(("query", "{query}")),
                        Items = "symbols",
                        Qualified = "full",
                        Value = "handle",
                    }
                    : null,
                Capabilities = new(StringComparer.Ordinal)
                {
                    [Capabilities.Callers] = new()
                    {
                        Tool = "callers",
                        Args = Args(("name", "{query}"), ("limit", "{limit}")),
                        Items = "callers",
                        Miss = "no such name",
                        Fields = new(StringComparer.Ordinal)
                        {
                            ["name"] = "name",
                            ["qualified_name"] = "member",
                            ["path"] = "file",
                            ["label"] = "label",
                        },
                        Overloads = overloads
                            ? new()
                            {
                                Tool = "symbols",
                                Items = "none",
                                Arg = "name",
                            }
                            : null,
                    },
                    [Capabilities.Impact] = new() { Walk = Capabilities.Callers, Depth = _depth },
                },
            },
            _root,
            new InMemoryServer(AnswerAsync)
            {
                Shares = shared,
                Question = open => _log.Enqueue(open ? "open" : "closed"),
            },
            timeProvider: new HurryingClock()
        );
        provider.SetCallObserver(
            (result, request) =>
            {
                if (request.Capability is "harness:impact.hop")
                {
                    _hops.Enqueue((result, request.Query));
                }
            }
        );
        return provider;
    }

    /// <summary>An hour passes between two looks, so a server that was stopped may start again at once.</summary>
    private sealed class HurryingClock : TimeProvider
    {
        private long _hours;

        public override DateTimeOffset GetUtcNow() =>
            new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero).AddHours(Interlocked.Increment(ref _hours));
    }
}
