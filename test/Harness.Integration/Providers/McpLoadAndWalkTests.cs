using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>A pack's env, its load step and a walk (code.impact), against the fake MCP worker.</summary>
public sealed class McpLoadAndWalkTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static IProvider Provider(ProviderFixture fixture, ProviderConfiguration configuration) =>
        GenericMcpProvider.Build(
            "roslyn",
            configuration with
            {
                Command = "dotnet",
                Args = [ProviderFixture.Worker, "normal", fixture.Root],
                TimeoutMs = ProviderFixture.HangGuardMs,
            },
            fixture.Root,
            new ProviderProcessFactory(),
            policy: new() { BaseBackoff = TimeSpan.FromMilliseconds(1), MaxBackoff = TimeSpan.FromMilliseconds(1) }
        );

    private static JsonObject Call(string member, string file, int line) =>
        new()
        {
            ["filePath"] = file,
            ["startLine"] = line,
            ["containingMember"] = member,
            ["previewText"] = "    service.Run();",
            ["classification"] = null,
        };

    [Fact]
    public async Task ThePackAnswersReferencesCallersAndImpactInTheWorkspaceItLoaded()
    {
        using var fixture = new ProviderFixture();
        // a short or unknown name is searched among the solution's symbols: none here
        fixture.Write("symbol_search.json", """{"symbols":[],"hasMore":false}""");
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1","projectCount":3}""");
        var handler = Path.Combine(fixture.Root, "src", "Web", "Handler.cs");
        fixture.Write(
            "find_references.json",
            new JsonObject
            {
                ["items"] = new JsonArray(
                    new JsonObject
                    {
                        ["filePath"] = handler,
                        ["startLine"] = 12,
                        ["containingMember"] =
                            "App.Web.Handler.Handle(App.Request, System.Threading.CancellationToken)",
                        ["previewText"] = "    service.Run();",
                        ["classification"] = "Read",
                    }
                ),
                ["hasMore"] = true,
            }.ToJsonString()
        );
        // Run <- Handle (two call sites), Execute; Handle <- Post; Execute <- Run (a cycle), Tick; Post, Tick <- none.
        fixture.Write(
            "callers_callees.keyed.json",
            new JsonObject
            {
                ["key"] = "metadataName",
                ["answers"] = new JsonObject
                {
                    ["App.Core.Service.Run"] = new JsonObject
                    {
                        ["callers"] = new JsonArray(
                            Call(
                                "App.Web.Handler.Handle(App.Request, System.Threading.CancellationToken)",
                                handler,
                                12
                            ),
                            Call(
                                "App.Web.Handler.Handle(App.Request, System.Threading.CancellationToken)",
                                handler,
                                20
                            ),
                            Call("App.Jobs.Job.Execute()", Path.Combine(fixture.Root, "src", "Jobs", "Job.cs"), 5)
                        ),
                        ["hasMoreCallers"] = false,
                    },
                    ["App.Web.Handler.Handle"] = new JsonObject
                    {
                        ["callers"] = new JsonArray(
                            Call("App.Web.Api.Post()", Path.Combine(fixture.Root, "src", "Web", "Api.cs"), 30)
                        ),
                    },
                    ["App.Jobs.Job.Execute"] = new JsonObject
                    {
                        ["callers"] = new JsonArray(
                            Call("App.Core.Service.Run()", Path.Combine(fixture.Root, "src", "Core", "Service.cs"), 9),
                            Call(
                                "App.Jobs.Scheduler.Tick()",
                                Path.Combine(fixture.Root, "src", "Jobs", "Scheduler.cs"),
                                8
                            )
                        ),
                    },
                    ["App.Web.Api.Post"] = new JsonObject { ["callers"] = new JsonArray() },
                    ["App.Jobs.Scheduler.Tick"] = new JsonObject { ["callers"] = new JsonArray() },
                },
                ["default"] = new JsonObject
                {
                    ["error"] = true,
                    ["category"] = "NotFound",
                    ["message"] = "The requested item was not found.",
                },
            }.ToJsonString()
        );
        await using var provider = Provider(fixture, ConfigurationLoader.PackDefaults("roslyn-backed-mcp")!);
        provider
            .Capabilities()
            .Select(capability => (capability.Capability, capability.Evidence))
            .Should()
            .Equal(
                ("arch.dead_code", "exact"),
                ("code.callers", "exact"),
                ("code.impact", "exact"),
                ("code.references", "exact")
            );

        var references = await provider.ExecuteAsync(
            new(Capabilities.References, "App.Core.Service.Run", Limit: 5),
            Token
        );
        references.Error.Should().BeNull();
        references.Truncated.Should().BeTrue();
        var reference = references.Items.Should().ContainSingle().Subject;
        reference.Name.Should().Be("Handle");
        reference.QualifiedName.Should().Be("App.Web.Handler.Handle(App.Request, System.Threading.CancellationToken)");
        reference.Path.Should().Be("src/Web/Handler.cs");
        reference.StartLine.Should().Be(12);
        reference.Snippet.Should().Be("service.Run();");
        reference.Label.Should().Be("Read");
        var loadArguments = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "workspace_load.args"), Token)
        )!;
        loadArguments["path"]!.GetValue<string>().Should().Be(Path.Combine(fixture.Root, "App.slnx"));
        var referenceArguments = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "find_references.args"), Token)
        )!;
        referenceArguments["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        referenceArguments["metadataName"]!.GetValue<string>().Should().Be("App.Core.Service.Run");
        referenceArguments["limit"]!.GetValue<long>().Should().Be(5);

        var callers = await provider.ExecuteAsync(new(Capabilities.Callers, "App.Core.Service.Run"), Token);
        callers.Error.Should().BeNull();
        callers
            .Items.Select(item => (item.Name, item.Path, item.StartLine))
            .Should()
            .Equal(
                ("Handle", "src/Web/Handler.cs", 12),
                ("Handle", "src/Web/Handler.cs", 20),
                ("Execute", "src/Jobs/Job.cs", 5)
            );
        var callerArguments = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "callers_callees.args"), Token)
        )!;
        callerArguments["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        callerArguments["callersLimit"]!.GetValue<long>().Should().Be(20);
        callerArguments["calleesLimit"]!.GetValue<long>().Should().Be(1);

        // Each member once, at the hop it was first reached; the cycle back to Run ends there.
        var observed = new System.Collections.Concurrent.ConcurrentQueue<ProviderRequest>();
        ((IProviderCallSource)provider).SetCallObserver((_, request) => observed.Enqueue(request));
        var impact = await provider.ExecuteAsync(new(Capabilities.Impact, "App.Core.Service.Run"), Token);
        // each hop's question is a call harness makes itself (TASK-0265)
        observed.Where(request => request.Capability == "harness:impact.hop").Should().HaveCountGreaterThan(1);
        observed
            .Should()
            .Contain(request => request.Capability == "harness:impact.hop" && request.Query == "App.Core.Service.Run");
        ((IProviderCallSource)provider).SetCallObserver(null);
        impact.Error.Should().BeNull();
        impact.Truncated.Should().BeFalse();
        impact
            .Items.Select(item => (item.Name, item.Depth, item.Label))
            .Should()
            .Equal(("Handle", 1, "calls"), ("Execute", 1, "calls"), ("Post", 2, "calls"), ("Tick", 2, "calls"));

        // A path keeps the walk going through members outside it but answers only those inside.
        var jobs = await provider.ExecuteAsync(new(Capabilities.Impact, "App.Core.Service.Run", "src/Jobs"), Token);
        jobs.Items.Select(item => item.Name).Should().Equal("Execute", "Tick");
        var limited = await provider.ExecuteAsync(new(Capabilities.Impact, "App.Core.Service.Run", Limit: 3), Token);
        limited.Items.Should().HaveCount(3);
        limited.Truncated.Should().BeTrue();

        // A name the workspace does not know is no callers and no impact, not an error.
        (await provider.ExecuteAsync(new(Capabilities.Callers, "Run"), Token))
            .Should()
            .Match<ProviderResult>(result => result.Error == null && result.Items.Count == 0);
        (await provider.ExecuteAsync(new(Capabilities.Impact, "Run"), Token))
            .Should()
            .Match<ProviderResult>(result => result.Error == null && result.Items.Count == 0);
    }

    [Fact]
    public async Task AnOverloadedNameIsAskedOnceForEachOverloadByItsHandle()
    {
        using var fixture = new ProviderFixture();
        // a short or unknown name is searched among the solution's symbols: none here
        fixture.Write("symbol_search.json", """{"symbols":[],"hasMore":false}""");
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        var service = Path.Combine(fixture.Root, "src", "Service.cs");
        static JsonObject Found(params JsonObject[] calls) =>
            new()
            {
                ["items"] = new JsonArray(calls),
                ["callers"] = new JsonArray(calls.Select(call => call.DeepClone()).ToArray()),
            };
        var notFound = new JsonObject { ["error"] = true, ["category"] = "NotFound" };
        var answers = new JsonObject
        {
            ["key"] = new JsonArray("symbolHandle", "metadataName"),
            ["answers"] = new JsonObject
            {
                ["App.Service.Save"] = new JsonObject
                {
                    ["ambiguous"] = true,
                    ["candidates"] = new JsonArray(
                        new JsonObject { ["label"] = "Save(string)", ["symbolHandle"] = "h1" },
                        new JsonObject { ["label"] = "Save(string, int)", ["symbolHandle"] = "h2" }
                    ),
                },
                ["h1"] = Found(Call("App.Api.Put()", service, 3)),
                ["h2"] = Found(Call("App.Api.Post()", service, 7), Call("App.Api.Patch()", service, 9)),
                ["App.Service.Run"] = Found(Call("App.Api.Get()", service, 1)),
            },
            ["default"] = notFound,
        };
        fixture.Write("find_references.keyed.json", answers.ToJsonString());
        fixture.Write("callers_callees.keyed.json", answers.ToJsonString());
        await using var provider = Provider(fixture, ConfigurationLoader.PackDefaults("roslyn-backed-mcp")!);

        foreach (var capability in new[] { Capabilities.References, Capabilities.Callers })
        {
            var overloaded = await provider.ExecuteAsync(new(capability, "App.Service.Save"), Token);
            overloaded.Error.Should().BeNull();
            overloaded
                .Items.Select(item => (item.Name, item.StartLine))
                .Should()
                .Equal(("Put", 3), ("Post", 7), ("Patch", 9));
            var single = await provider.ExecuteAsync(new(capability, "App.Service.Run"), Token);
            single.Items.Select(item => item.Name).Should().Equal("Get");
            (await provider.ExecuteAsync(new(capability, "App.Service.Missing"), Token))
                .Should()
                .Match<ProviderResult>(result => result.Error == null && result.Items.Count == 0);
        }

        // Each overload is asked by its handle alone, not by the name that listed it.
        var limited = await provider.ExecuteAsync(new(Capabilities.Callers, "App.Service.Save", Limit: 2), Token);
        limited.Items.Should().HaveCount(2);
        limited.Truncated.Should().BeTrue();
        var arguments = JsonNode
            .Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "callers_callees.args"), Token))!
            .AsObject();
        arguments["symbolHandle"]!.GetValue<string>().Should().Be("h2");
        arguments.ContainsKey("metadataName").Should().BeFalse();
        arguments["workspaceId"]!.GetValue<string>().Should().Be("ws-1");

        // The walk asks each caller by its name again, so a member's overloads are walked too.
        (await provider.ExecuteAsync(new(Capabilities.Impact, "App.Service.Save"), Token))
            .Items.Select(item => (item.Name, item.Depth))
            .Should()
            .Equal(("Put", 1), ("Post", 1), ("Patch", 1));
    }

    [Fact]
    public async Task APagedListOfOverloadsIsReadToItsLastPage()
    {
        using var fixture = new ProviderFixture();
        fixture.Write("App.slnx", "<Solution />");
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        var service = Path.Combine(fixture.Root, "src", "Service.cs");
        static JsonObject Found(JsonObject call) =>
            new() { ["items"] = new JsonArray(call), ["callers"] = new JsonArray(call.DeepClone()) };
        static JsonObject Page(int offset, int? next, params string[] handles) =>
            new()
            {
                ["ambiguous"] = true,
                ["count"] = 3,
                ["candidateOffset"] = offset,
                ["candidates"] = new JsonArray([
                    .. handles.Select(handle => (JsonNode)new JsonObject { ["symbolHandle"] = handle }),
                ]),
                ["hasMore"] = next is not null,
                ["nextCandidateOffset"] = next,
            };
        // as 5.4.0 and later answer: the candidates come in pages, the next asked for by candidateOffset
        var answers = new JsonObject
        {
            ["key"] = new JsonArray("candidateOffset", "symbolHandle", "metadataName"),
            ["answers"] = new JsonObject
            {
                ["App.Service.Save"] = Page(0, 2, "h1", "h2"),
                ["2"] = Page(2, null, "h3"),
                ["h1"] = Found(Call("App.Api.Put()", service, 3)),
                ["h2"] = Found(Call("App.Api.Post()", service, 7)),
                ["h3"] = Found(Call("App.Api.Patch()", service, 9)),
            },
            ["default"] = new JsonObject { ["error"] = true, ["category"] = "NotFound" },
        };
        fixture.Write("find_references.keyed.json", answers.ToJsonString());
        fixture.Write("callers_callees.keyed.json", answers.ToJsonString());
        await using var provider = Provider(fixture, ConfigurationLoader.PackDefaults("roslyn-backed-mcp")!);

        foreach (var capability in new[] { Capabilities.References, Capabilities.Callers })
        {
            var overloaded = await provider.ExecuteAsync(new(capability, "App.Service.Save"), Token);
            overloaded.Error.Should().BeNull();
            overloaded
                .Items.Select(item => (item.Name, item.StartLine))
                .Should()
                .Equal(("Put", 3), ("Post", 7), ("Patch", 9));
        }
    }

    [Fact]
    public async Task TheLoadAndAFailureAboutALimitAreRecordedButAMissIsNot()
    {
        using var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("refs.json", """{"error":true,"message":"Rate limit exceeded: 120 per 60 s"}""");
        fixture.Write("refs.error", "");
        fixture.Write("find.json", """{"error":true,"category":"NotFound","message":"no symbol"}""");
        fixture.Write("find.error", "");
        var configuration = new ProviderConfiguration
        {
            Type = "mcp",
            Load = new()
            {
                Tool = "workspace_load",
                Args = new(StringComparer.Ordinal) { ["path"] = JsonSerializer.SerializeToElement("{root}") },
                Value = "workspaceId",
            },
            Capabilities = new(StringComparer.Ordinal)
            {
                [Capabilities.References] = new() { Tool = "refs", Items = "items" },
                [Capabilities.Callers] = new() { Tool = "find", Items = "items" },
            },
        };
        var directory = Path.Combine(fixture.Root, "observed");
        var observations = new ProviderObservations(directory);
        await using (
            var provider = GenericMcpProvider.Build(
                "roslyn",
                configuration with
                {
                    Command = "dotnet",
                    Args = [ProviderFixture.Worker, "normal", fixture.Root],
                    TimeoutMs = ProviderFixture.HangGuardMs,
                },
                fixture.Root,
                new ProviderProcessFactory(),
                observations: observations
            )
        )
        {
            (await provider.ExecuteAsync(new(Capabilities.References, "x"), Token)).Error.Should().NotBeNull();
            (await provider.ExecuteAsync(new(Capabilities.Callers, "x"), Token)).Error.Should().NotBeNull();
        }

        var calls = observations.Read("roslyn", fixture.Root);
        calls.Select(call => (call.Tool, call.Ok)).Should().Equal(("workspace_load", true), ("refs", false));
        calls[1].Error.Should().Contain("Rate limit exceeded");
    }

    [Fact]
    public async Task TheLoadRunsOncePerServerProcessAgainAfterARestartAndItsFailuresAreTheAnswer()
    {
        using var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("refs.json", """{"items":[]}""");
        var configuration = new ProviderConfiguration
        {
            Type = "mcp",
            Load = new()
            {
                Tool = "workspace_load",
                Args = new(StringComparer.Ordinal) { ["path"] = JsonSerializer.SerializeToElement("{root}") },
                Value = "workspaceId",
            },
            Capabilities = new(StringComparer.Ordinal)
            {
                [Capabilities.References] = new()
                {
                    Tool = "refs",
                    Args = new(StringComparer.Ordinal) { ["ws"] = JsonSerializer.SerializeToElement("{load}") },
                    Items = "items",
                },
                [Capabilities.Callers] = new() { Tool = "crash", Items = "items" },
            },
        };
        var loads = Path.Combine(fixture.Root, "workspace_load.args");
        await using (var provider = Provider(fixture, configuration))
        {
            (await provider.ExecuteAsync(new(Capabilities.References, "x"), Token)).Error.Should().BeNull();
            JsonNode.Parse(await File.ReadAllTextAsync(loads, Token))!["path"]!
                .GetValue<string>()
                .Should()
                .Be(fixture.Root);
            File.Delete(loads);
            (await provider.ExecuteAsync(new(Capabilities.References, "x"), Token)).Error.Should().BeNull();
            File.Exists(loads).Should().BeFalse("the running server keeps what it loaded");

            (await provider.ExecuteAsync(new(Capabilities.Callers, "x"), Token)).Error.Should().NotBeNull();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            while ((await provider.ExecuteAsync(new(Capabilities.References, "x"), timeout.Token)).Error is not null)
            {
                await Task.Delay(50, timeout.Token);
            }

            File.Exists(loads).Should().BeTrue("a restarted server has lost the workspace and loads it again");
            JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "refs.args"), Token))!["ws"]!
                .GetValue<string>()
                .Should()
                .Be("ws-1");
        }

        fixture.Write("workspace_load.json", """{"other":1}""");
        await using (var provider = Provider(fixture, configuration))
        {
            var missing = await provider.ExecuteAsync(new(Capabilities.References, "x"), Token);
            missing.Error.Should().BeOfType<ProviderException>().Which.Message.Should().Contain("\"workspaceId\"");
        }

        var solution = configuration with
        {
            Load = configuration.Load with
            {
                Args = new(StringComparer.Ordinal) { ["path"] = JsonSerializer.SerializeToElement("{solution}") },
            },
        };
        await using (var provider = Provider(fixture, solution))
        {
            (await provider.ExecuteAsync(new(Capabilities.References, "x"), Token))
                .Error.Should()
                .BeOfType<ProviderException>()
                .Which.Message.Should()
                .Contain("no single .slnx, .sln or .csproj");
        }
    }

    [Fact]
    public async Task TheServerGetsThePacksEnvironmentWithTheRootFilledIn()
    {
        using var fixture = new ProviderFixture();
        var configuration = new ProviderConfiguration
        {
            Type = "mcp",
            Env = new(StringComparer.Ordinal) { ["HARNESS_PROVIDER_TEST"] = "roots={root}" },
            Capabilities = new(StringComparer.Ordinal) { [Capabilities.Overview] = new() { Tool = "echo" } },
        };
        await using var provider = Provider(fixture, configuration);
        var overview = await provider.ExecuteAsync(new(Capabilities.Overview), Token);
        overview.Error.Should().BeNull();
        overview.Summary!["environment"].GetString().Should().Be("roots=" + fixture.Root);
    }
}
