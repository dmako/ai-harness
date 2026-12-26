using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// Agents' names (Member, Type.Member) against the fake MCP worker answering as Darylmcd.RoslynMcp 5.5.0 does
/// (TASK-0322): each symbol a name stands for is asked by its handle, and a name the server does not know never reaches
/// find_references, which takes seconds to say so.
/// </summary>
[Collection("Provider processes")]
public sealed class SymbolNamesTests : IDisposable
{
    private readonly ProviderFixture _fixture = new();
    private readonly JsonObject _calls = [];
    private readonly JsonObject _references = [];
    private readonly JsonObject _searches = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static JsonObject NotFound => new() { ["error"] = true, ["category"] = "NotFound" };

    public SymbolNamesTests()
    {
        _fixture.Write("App.slnx", "<Solution />");
        _fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        // Service.Run (h1) <- Api.Get; Service.Save (h2, h3 overloads) <- Api.Put, Api.Post; Job.Run (h4) <- Clock.Tick
        Symbol("App.Service.Run", "h1", "App.Api.Get()");
        Symbol("App.Jobs.Job.Run", "h4", "App.Jobs.Clock.Tick()");
        Symbol("App.Api.Get", "h5", "App.Web.Host.Start()");
        Answers("h2", "App.Api.Put()");
        Answers("h3", "App.Api.Post()");
        _calls["App.Service.Save"] = Calls("App.Api.Put()");
        _references["App.Service.Save"] = new JsonObject
        {
            ["candidates"] = new JsonArray(
                new JsonObject { ["symbolHandle"] = "h2" },
                new JsonObject { ["symbolHandle"] = "h3" }
            ),
        };
        _searches["Service.Save"] = Listed(
            Entry("App.Service.Save(string)", "Save", "h2"),
            Entry("App.Service.Save(string, int)", "Save", "h3"),
            Entry("App.Service.SaveAll()", "SaveAll", "no")
        );
        _searches["Run"] = Listed(
            Entry("App.Service.Run()", "Run", "h1"),
            Entry("App.Runner", "Runner", "no", kind: "Class"),
            Entry("App.Jobs.Job.Run(System.Func<int>)", "Run", "h4"),
            Entry("Lib.Tool.Run()", "Run", "no", file: null)
        );
        _searches["Service.Run"] = Listed(Entry("App.Service.Run()", "Run", "h1"));
    }

    public void Dispose() => _fixture.Dispose();

    [Theory]
    [InlineData(Capabilities.Callers)]
    [InlineData(Capabilities.References)]
    [InlineData(Capabilities.Impact)]
    public async Task AShortNameGivesTheAnswerOfTheFullOne(string capability)
    {
        await using var provider = Provider();

        var full = await provider.ExecuteAsync(new(capability, "App.Service.Run"), Token);
        var brief = await provider.ExecuteAsync(new(capability, "Service.Run"), Token);

        full.Items.Should().NotBeEmpty();
        full.Note.Should().BeEmpty("the name was asked as given");
        brief.Items.Should().Equal(full.Items, (one, other) => Same(one, other));
        (brief.Error, brief.Truncated).Should().Be((null, false));
        brief.Note.Should().Be("Service.Run is App.Service.Run");
        if (capability is Capabilities.Impact)
        {
            brief.Items.Select(item => (item.Name, item.Depth)).Should().Equal(("Get", 1), ("Start", 2));
        }
    }

    [Theory]
    [InlineData(Capabilities.Callers)]
    [InlineData(Capabilities.References)]
    [InlineData(Capabilities.Impact)]
    public async Task EveryOverloadOfAShortNameIsAskedAsTheFullOnesAre(string capability)
    {
        await using var provider = Provider();

        var full = await provider.ExecuteAsync(new(capability, "App.Service.Save"), Token);
        var brief = await provider.ExecuteAsync(new(capability, "Service.Save"), Token);

        brief.Items.Select(item => item.Name).Should().Equal("Put", "Post");
        brief.Items.Should().Equal(full.Items, (one, other) => Same(one, other));
        brief.Note.Should().Be("Service.Save is App.Service.Save (2 overloads)");
    }

    [Theory]
    [InlineData(Capabilities.Callers)]
    [InlineData(Capabilities.References)]
    [InlineData(Capabilities.Impact)]
    public async Task AnAmbiguousNameAsksEachOfTheSolutionsSymbolsAndSaysWhich(string capability)
    {
        await using var provider = Provider();

        var answer = await provider.ExecuteAsync(new(capability, "Run"), Token);

        answer.Items.Select(item => item.Name).Should().Contain(["Get", "Tick"]);
        answer.Truncated.Should().BeFalse();
        answer.Note.Should().Be("Run names 2 symbols, each asked: App.Service.Run, App.Jobs.Job.Run");
    }

    [Fact]
    public async Task ANameOfMoreSymbolsThanTheBoundAsksTheFirstOnesAndSaysSo()
    {
        // two full pages of one-letter matches, then the page where the symbols are
        var pages = new JsonObject
        {
            ["0"] = Page(0, 3, true),
            ["3"] = Page(3, 12, true),
            ["6"] = Page(15, 12, true),
        };
        _fixture.Write(
            "symbol_search.keyed.json",
            new JsonObject
            {
                ["key"] = new JsonArray("offset"),
                ["answers"] = pages,
                ["default"] = Page(0, 3, true),
            }.ToJsonString()
        );
        for (var index = 0; index < 30; index++)
        {
            Answers("p" + index, $"App.Caller{index}.Go()");
        }

        await using var provider = Provider(search: false);

        var answer = await provider.ExecuteAsync(new(Capabilities.Callers, "Parse", Limit: 50), Token);

        answer.Items.Should().HaveCount(GenericMcpProvider.SymbolBound);
        answer.Truncated.Should().BeTrue();
        answer.Note.Should().StartWith("Parse names at least 27 symbols, the first 10 asked: App.Type0.Parse, ");
        answer.Note.Should().EndWith("for another give its type too (Type.Member)");
        Called("symbol_search").Should().Be(5, "the first page, then four at once, then enough is found");
    }

    [Theory]
    [InlineData(Capabilities.Callers, "Missing")]
    [InlineData(Capabilities.Callers, "Service.Missing")]
    [InlineData(Capabilities.References, "App.Service.Missing")]
    [InlineData(Capabilities.Impact, "Service.Missing")]
    public async Task AnUnknownNameIsNotFoundWithoutAskingForItsReferences(string capability, string name)
    {
        await using var provider = Provider();
        ConcurrentQueue<(ProviderResult Result, ProviderRequest Request)> observed = [];
        ((IProviderCallSource)provider).SetCallObserver((result, request) => observed.Enqueue((result, request)));

        var answer = await provider.ExecuteAsync(new(capability, name), Token);

        (answer.Error, answer.Items.Count, answer.Truncated).Should().Be((null, 0, false));
        answer.Note.Should().StartWith($"no symbol of the solution is named {name} ");
        Called("find_references").Should().Be(0, "it compares an unknown name with every symbol, for seconds");
        observed.Should().Contain(call => call.Request.Capability == "harness:symbols" && call.Request.Query == name);
        observed.Should().OnlyContain(call => call.Result.Error == null, "not found is an answer");
    }

    [Fact]
    public async Task AConstructorAndAnExplicitInterfaceMemberAreFoundAmongTheirTypesMembers()
    {
        _searches["Service"] = Listed(
            Entry("App.Service", "Service", "no", kind: "Class"),
            Entry("App.Service.Service(int)", ".ctor", "h1"),
            Entry("App.Service.System.IDisposable.Dispose()", "System.IDisposable.Dispose", "h4")
        );
        _searches["App.Service"] = _searches["Service"]!.DeepClone();
        await using var provider = Provider();

        var built = await provider.ExecuteAsync(new(Capabilities.Callers, "Service.Service"), Token);
        built.Items.Select(item => item.Name).Should().Equal("Get");
        var disposed = await provider.ExecuteAsync(
            new(Capabilities.Callers, "App.Service.System.IDisposable.Dispose"),
            Token
        );
        disposed.Items.Select(item => item.Name).Should().Equal("Tick");
    }

    [Fact]
    public async Task AFailedSearchIsTheAnswersErrorNotAMissingSymbol()
    {
        _fixture.Write(
            "symbol_search.result.json",
            """{"isError":true,"content":[{"type":"text","text":"{\"error\":true,\"message\":\"no workspace\"}"}]}"""
        );
        await using var provider = Provider(search: false);

        var answer = await provider.ExecuteAsync(new(Capabilities.Callers, "Service.Run"), Token);

        answer.Error.Should().BeOfType<ProviderException>().Which.Detail.Should().Be("no workspace");
    }

    private static bool Same(ProviderItem one, ProviderItem other) =>
        (one.QualifiedName, one.Path, one.StartLine, one.Depth)
        == (other.QualifiedName, other.Path, other.StartLine, other.Depth);

    /// <summary>A symbol the server knows by its full name and handle, not overloaded, and its one caller.</summary>
    private void Symbol(string name, string handle, string caller)
    {
        _calls[name] = Calls(caller);
        _references[name] = Calls(caller);
        Answers(handle, caller);
    }

    private void Answers(string handle, string caller)
    {
        _calls[handle] = Calls(caller);
        _references[handle] = Calls(caller);
    }

    private JsonObject Calls(string caller)
    {
        var call = new JsonObject
        {
            ["filePath"] = Path.Combine(_fixture.Root, "src", "Callers.cs"),
            ["startLine"] = 3,
            ["containingMember"] = caller,
        };
        return new() { ["callers"] = new JsonArray(call), ["items"] = new JsonArray(call.DeepClone()) };
    }

    private JsonObject Entry(
        string qualified,
        string name,
        string handle,
        string kind = "Method",
        string? file = "Service.cs"
    ) =>
        new()
        {
            ["fullyQualifiedName"] = qualified,
            ["name"] = name,
            ["kind"] = kind,
            ["symbolHandle"] = handle,
            ["filePath"] = file is null ? null : Path.Combine(_fixture.Root, file),
        };

    private static JsonObject Listed(params JsonObject[] symbols) =>
        new() { ["symbols"] = new JsonArray(symbols), ["hasMore"] = false };

    private JsonObject Page(int from, int count, bool more)
    {
        var page = Listed([
            .. Enumerable.Range(from, count).Select(at => Entry($"App.Type{at}.Parse()", "Parse", "p" + at)),
        ]);
        page["hasMore"] = more;
        return page;
    }

    private int Called(string tool) =>
        File.ReadAllLines(Path.Combine(_fixture.Root, "calls.log")).Count(call => call == tool);

    private IProvider Provider(bool search = true)
    {
        Keyed("callers_callees", _calls, NotFound);
        Keyed("find_references", _references, NotFound);
        if (search)
        {
            Keyed("symbol_search", _searches, Listed());
        }

        return GenericMcpProvider.Build(
            "roslyn",
            ConfigurationLoader.PackDefaults("roslyn-backed-mcp")! with
            {
                Command = "dotnet",
                Args = [ProviderFixture.Worker, "normal", _fixture.Root],
                TimeoutMs = 10000,
                Shared = false,
                Env = new(StringComparer.Ordinal)
                {
                    ["HARNESS_PROVIDER_CALLS"] = Path.Combine(_fixture.Root, "calls.log"),
                },
            },
            _fixture.Root,
            new ProviderProcessFactory()
        );
    }

    private void Keyed(string tool, JsonObject answers, JsonObject otherwise) =>
        _fixture.Write(
            tool + ".keyed.json",
            new JsonObject
            {
                ["key"] = new JsonArray("symbolHandle", "metadataName", "query"),
                ["answers"] = answers.DeepClone(),
                ["default"] = otherwise,
            }.ToJsonString()
        );
}
