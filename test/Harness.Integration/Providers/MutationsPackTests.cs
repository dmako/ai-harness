using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The roslyn-backed-mcp pack's [mutations] (TASK-0283) against the fake MCP worker answering what
/// Darylmcd.RoslynMcp 5.5.0's find_type_mutations answered on this repository: asked about each type by the position
/// of its name, only of a loaded workspace, its members mapped with their scopes and callers; a server without the
/// tool fails the question saying so.
/// </summary>
[Collection("Provider processes")]
public sealed class MutationsPackTests
{
    private const string Name = "roslyn-backed-mcp";

    /// <summary>find_type_mutations on Harness.slnx for ComplexityStore (line 12), the root written as {root}.</summary>
    private const string Store = """
        {"type":{"name":"ComplexityStore","fullyQualifiedName":"Harness.Infrastructure.Architecture.Metrics.ComplexityStore","kind":"Class","containingType":null,"namespace":"Harness.Infrastructure.Architecture.Metrics","project":"Harness.Infrastructure","modifiers":["sealed","public"],
          "location":{"filePath":"{root}\\src\\Store.cs","startLine":12,"startColumn":21,"endLine":12,"endColumn":36}},
         "mutatingMembers":[{"name":"Save","fullyQualifiedName":"Harness.Infrastructure.Architecture.Metrics.ComplexityStore.Save(Harness.Core.Architecture.ComplexityMeasurement)","kind":"Method","filePath":"{root}\\src\\Store.cs","line":43,
           "externalCallers":[{"callerPhase":"PostConstruction","location":{"filePath":"{root}\\src\\ExactComplexity.cs","startLine":73,"startColumn":19,"endLine":73,"endColumn":23,"containingMember":"Harness.Infrastructure.Architecture.Metrics.ExactComplexity.MeasureAsync(...)","previewText":"store.Save(measurement);","classification":"PostConstruction"}}],
           "mutationScopes":["IO"]}],
         "summary":"Type 'ComplexityStore' has 1 mutating member(s) with 1 external caller(s).","limit":100,"hasMore":false,"totalMutatingMembers":1,
         "_meta":{"gateMode":"rw-lock","queuedMs":3,"heldMs":5048,"elapsedMs":5055,"autoResolution":"explicit"}}
        """;

    /// <summary>... for ArchitectureViewModel (line 81) with limit 2: its first two of more members.</summary>
    private const string ViewModel = """
        {"type":{"name":"ArchitectureViewModel","fullyQualifiedName":"Harness.Ui.ViewModels.ArchitectureViewModel","kind":"Class",
          "location":{"filePath":"{root}\\src\\ArchitectureViewModel.cs","startLine":81,"startColumn":29,"endLine":81,"endColumn":50}},
         "mutatingMembers":[
           {"name":"Show","fullyQualifiedName":"Harness.Ui.ViewModels.ArchitectureViewModel.Show(Harness.Ui.Navigation.Route)","kind":"Method","filePath":"{root}\\src\\ArchitectureViewModel.cs","line":133,"externalCallers":[],"mutationScopes":["FieldWrite"]},
           {"name":"StartCoupling","fullyQualifiedName":"Harness.Ui.ViewModels.ArchitectureViewModel.StartCoupling()","kind":"Method","filePath":"{root}\\src\\ArchitectureViewModel.cs","line":166,"externalCallers":[],"mutationScopes":["FieldWrite"]}],
         "summary":"Type 'ArchitectureViewModel' has 2 mutating member(s) with 0 external caller(s).","limit":2,"hasMore":true,"totalMutatingMembers":5}
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProviderConfiguration Pack(string worker) =>
        ConfigurationLoader.PackDefaults(Name)! with
        {
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "normal", worker],
            TimeoutMs = 10000,
            Shared = false,
            Env = new(StringComparer.Ordinal) { ["HARNESS_PROVIDER_CALLS"] = Path.Combine(worker, "calls.log") },
        };

    private static string[] Called(string worker) =>
        File.Exists(Path.Combine(worker, "calls.log")) ? File.ReadAllLines(Path.Combine(worker, "calls.log")) : [];

    private static ProviderFixture Worker(string root, bool offers = true)
    {
        var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("workspace_readiness_report.json", """{"workspace":{"verdict":"ready"}}""");
        if (offers)
        {
            // The root as a JSON string's content: a Windows path's backslashes escaped; the answers by line.
            var escaped = JsonSerializer.Serialize(root)[1..^1];
            string Rooted(string answer) => answer.Replace("{root}", escaped, StringComparison.Ordinal);
            fixture.Write(
                "find_type_mutations.keyed.json",
                new JsonObject
                {
                    ["key"] = "line",
                    ["answers"] = new JsonObject
                    {
                        ["12"] = JsonNode.Parse(Rooted(Store)),
                        ["81"] = JsonNode.Parse(Rooted(ViewModel)),
                    },
                    ["default"] = new JsonObject { ["mutatingMembers"] = new JsonArray(), ["hasMore"] = false },
                }.ToJsonString()
            );
        }

        return fixture;
    }

    private static ProviderFixture Repository()
    {
        var repository = new ProviderFixture();
        Directory.CreateDirectory(Path.Combine(repository.Root, "src"));
        repository.Write("Harness.slnx", "<Solution />");
        repository.Write("src/Harness.csproj", "<Project />");
        return repository;
    }

    [Fact]
    public async Task EachTypeIsAskedByItsNamesPositionAndItsMembersAreMappedWithScopesAndCallers()
    {
        using var repository = Repository();
        using var fixture = Worker(repository.Root);
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            repository.Root,
            new ProviderProcessFactory()
        );
        var mutations = (IMutationProvider)provider;
        mutations.MutationsSource.Should().StartWith("roslyn-backed-mcp find_type_mutations");
        mutations.MutationsBatch.Should().Be(4);
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var answers = await mutations.MutationsAsync(
            [
                new MutationTarget("src/Store.cs", 12, 21, "ComplexityStore"),
                new MutationTarget("src/ArchitectureViewModel.cs", 81, 29, "ArchitectureViewModel"),
            ],
            Token
        );

        answers.Should().NotBeNull().And.HaveCount(2);
        var store = answers.Single(answer => answer.Path == "src/Store.cs");
        (store.Type, store.Cut).Should().Be(("Harness.Infrastructure.Architecture.Metrics.ComplexityStore", false));
        var save = store.Members.Should().ContainSingle().Subject;
        (save.Path, save.Line, save.Name, save.Kind, save.Callers, save.Later)
            .Should()
            .Be(("src/Store.cs", 43, "Save", "Method", 1, 1));
        save.Scopes.Should().Equal(MutationScopes.IO);
        save.Qualified.Should().Be("ComplexityStore.Save");
        var model = answers.Single(answer => answer.Path == "src/ArchitectureViewModel.cs");
        model.Cut.Should().BeTrue("hasMore says it has more mutating members than the limit");
        model
            .Members.Select(member => (member.Name, member.Callers, member.Scopes.Single()))
            .Should()
            .Equal(("Show", 0, "FieldWrite"), ("StartCoupling", 0, "FieldWrite"));

        var arguments = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "find_type_mutations.args"), Token)
        )!;
        arguments["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        arguments["filePath"]!.GetValue<string>().Should().EndWithEquivalentOf(".cs");
        Path.IsPathRooted(arguments["filePath"]!.GetValue<string>()).Should().BeTrue();
        arguments["line"]!.GetValue<long>().Should().BeOneOf(12, 81);
        arguments["column"]!.GetValue<long>().Should().BeOneOf(21, 29);
        arguments["limit"]!.GetValue<long>().Should().Be(100);
        SideEffectsReader
            .Findings(answers.SelectMany(answer => answer.Members).ToArray(), new MutationsConfiguration())
            .Should()
            .ContainSingle()
            .Which.Title.Should()
            .Be("ComplexityStore.Save writes to files");
    }

    [Fact]
    public async Task WithoutALoadedWorkspaceNothingIsAskedAndNothingStarts()
    {
        using var repository = Repository();
        using var fixture = Worker(repository.Root);
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            repository.Root,
            new ProviderProcessFactory()
        );

        var answers = await ((IMutationProvider)provider).MutationsAsync(
            [new MutationTarget("src/Store.cs", 12, 21, "ComplexityStore")],
            Token
        );

        answers.Should().BeNull();
        Called(fixture.Root).Should().BeEmpty("a sync never starts a server for side effects");
    }

    [Fact]
    public async Task AServerWithoutTheToolFailsTheQuestionSayingSo()
    {
        using var repository = Repository();
        using var fixture = Worker(repository.Root, offers: false);
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            repository.Root,
            new ProviderProcessFactory()
        );
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var asking = () =>
            ((IMutationProvider)provider).MutationsAsync(
                [new MutationTarget("src/Store.cs", 12, 21, "ComplexityStore")],
                Token
            );

        (await asking.Should().ThrowAsync<ProviderException>())
            .Which.Message.Should()
            .Contain("does not offer find_type_mutations");
        Called(fixture.Root).Should().NotContain("find_type_mutations");
    }
}
