using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The roslyn-backed-mcp pack's arch.dead_code (TASK-0274) against the fake MCP worker answering what
/// Darylmcd.RoslynMcp 5.5.0's find_unused_symbols answered on this repository: asked only of a loaded workspace, its
/// items mapped to symbols, and the known false positives among them left out of the findings.
/// </summary>
[Collection("Provider processes")]
public sealed class DeadCodePackTests
{
    private const string Name = "roslyn-backed-mcp";

    /// <summary>
    /// find_unused_symbols on Harness.slnx (workspace loaded with prewarm; includePublic false, excludeTests true):
    /// six of its twenty items, without their symbol handles, the root written as {root}.
    /// </summary>
    private const string Recorded = """
        {"count":20,"unusedSymbols":[
          {"symbolName":"BindTelemetrySettings","symbolKind":"Method","filePath":"{root}/src/Harness.Cli/CommandBindings.cs","line":449,"column":80,"containingType":"CommandBindings","confidence":"high"},
          {"symbolName":"HookEventSettings","symbolKind":"NamedType","filePath":"{root}/src/Harness.Cli/Hooks/HookCommands.cs","line":41,"column":23,"containingType":null,"confidence":"high"},
          {"symbolName":"Register","symbolKind":"Method","filePath":"{root}/src/Harness.Cli/Serialization/ProjectJsonContext.cs","line":46,"column":26,"containingType":"ProjectJsonContext","confidence":"high"},
          {"symbolName":"Program","symbolKind":"NamedType","filePath":"{root}/src/Harness.Ui.Desktop/Program.cs","line":12,"column":23,"containingType":null,"confidence":"high"},
          {"symbolName":"CriterionKey","symbolKind":"Method","filePath":"{root}/src/Harness.Ui/Views/TaskFormView.axaml.cs","line":22,"column":18,"containingType":"TaskFormView","confidence":"high"},
          {"symbolName":"CrashAsync","symbolKind":"Method","filePath":"{root}/test/Harness.Integration/Web/SharedBrowser.cs","line":53,"column":25,"containingType":"SharedBrowser","confidence":"high"}],
         "_meta":{"gateMode":"rw-lock","queuedMs":0,"heldMs":24122,"elapsedMs":24129,"autoResolution":"explicit"}}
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

    private static ProviderFixture Worker(string root)
    {
        var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("workspace_readiness_report.json", """{"workspace":{"verdict":"ready"}}""");
        // The root as a JSON string's content: a Windows path's backslashes escaped.
        var escaped = JsonSerializer.Serialize(root)[1..^1];
        fixture.Write("find_unused_symbols.json", Recorded.Replace("{root}", escaped, StringComparison.Ordinal));
        return fixture;
    }

    private static ProviderFixture Repository()
    {
        var repository = new ProviderFixture();
        foreach (
            var folder in new[]
            {
                "src/Harness.Cli/Serialization",
                "src/Harness.Ui",
                "src/Harness.Ui.Desktop",
                "test/Harness.Integration",
            }
        )
        {
            Directory.CreateDirectory(Path.Combine(repository.Root, folder));
        }

        repository.Write("Harness.slnx", "<Solution />");
        repository.Write("src/Harness.Cli/Harness.Cli.csproj", "<Project />");
        repository.Write("src/Harness.Ui/Harness.Ui.csproj", "<Project />");
        repository.Write("src/Harness.Ui.Desktop/Harness.Ui.Desktop.csproj", "<Project />");
        repository.Write("test/Harness.Integration/Harness.Integration.csproj", "<Project />");
        // Register's declaration as it is in the repository, at the line the server names.
        repository.Write(
            "src/Harness.Cli/Serialization/ProjectJsonContext.cs",
            string.Concat(Enumerable.Repeat("\n", 37))
                + """
                internal sealed partial class ProjectJsonContext : JsonSerializerContext
                {
                    [ModuleInitializer]
                    [SuppressMessage(
                        "Usage",
                        "CA2255",
                        Justification = "Register the assembly's generated wire metadata before any serialization entry point runs."
                    )]
                    internal static void Register() => HarnessJson.Register(Default);
                }
                """
        );
        return repository;
    }

    [Fact]
    public async Task TheRecordedAnswerIsMappedToSymbolsAndItsFalsePositivesLeaveTheFindings()
    {
        using var repository = Repository();
        using var fixture = Worker(repository.Root);
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            repository.Root,
            new ProviderProcessFactory()
        );
        provider
            .Capabilities()
            .Should()
            .Contain(info => info.Capability == Capabilities.ArchDeadCode && info.EvidenceOf() == "exact");
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var answer = await provider.ExecuteAsync(new(Capabilities.ArchDeadCode, Limit: DeadCodeReader.Asked), Token);

        answer.Error.Should().BeNull();
        answer.Truncated.Should().BeFalse();
        answer.Items.Should().HaveCount(6);
        var first = answer.Items[0];
        (first.Kind, first.Name, first.Label, first.Path, first.StartLine, first.Related?.Name)
            .Should()
            .Be(
                (
                    "symbol",
                    "BindTelemetrySettings",
                    "Method",
                    "src/Harness.Cli/CommandBindings.cs",
                    449,
                    "CommandBindings"
                )
            );
        (first.Provider, first.Tool).Should().Be((Name, "find_unused_symbols"));
        answer.Items[1].Related.Should().BeNull("a type has no containing type");
        var arguments = JsonNode.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "find_unused_symbols.args"), Token)
        )!;
        arguments["workspaceId"]!.GetValue<string>().Should().Be("ws-1");
        arguments["limit"]!
            .GetValue<long>()
            .Should()
            .Be(DeadCodeReader.Asked + 1, "one more than asked says it was cut");
        arguments["includePublic"]!.GetValue<bool>().Should().BeFalse();
        arguments["excludeTests"]!.GetValue<bool>().Should().BeTrue();

        var cut = await provider.ExecuteAsync(new(Capabilities.ArchDeadCode, Limit: 5), Token);
        cut.Items.Should().HaveCount(5);
        cut.Truncated.Should().BeTrue();

        var findings = DeadCodeReader.Findings(answer.Items, answer.Truncated, repository.Root);
        findings
            .Select(f => (f.Key, f.Project))
            .Should()
            .Equal(
                (
                    "dead-code:src/Harness.Cli/Hooks/HookCommands.cs#HookEventSettings",
                    "src/Harness.Cli/Harness.Cli.csproj"
                ),
                (
                    "dead-code:src/Harness.Cli/CommandBindings.cs#CommandBindings.BindTelemetrySettings",
                    "src/Harness.Cli/Harness.Cli.csproj"
                ),
                (
                    "dead-code:test/Harness.Integration/Web/SharedBrowser.cs#SharedBrowser.CrashAsync",
                    "test/Harness.Integration/Harness.Integration.csproj"
                )
            );
        findings[1]
            .Evidence.Should()
            .Equal("src/Harness.Cli/CommandBindings.cs:449 (CommandBindings.BindTelemetrySettings)");
        DeadCodeReader
            .Findings(cut.Items, cut.Truncated, repository.Root)
            .Should()
            .Contain(f => f.Key == "dead-code:roslyn-backed-mcp#cut");
    }

    [Fact]
    public async Task WithoutALoadedWorkspaceDeadCodeIsNotAskedAndNothingStarts()
    {
        using var repository = Repository();
        using var fixture = Worker(repository.Root);
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root),
            repository.Root,
            new ProviderProcessFactory()
        );

        var answer = await provider.ExecuteAsync(new(Capabilities.ArchDeadCode, Limit: DeadCodeReader.Asked), Token);

        answer.Skipped.Should().BeTrue("harness did not ask, so nothing failed (TASK-0324)");
        answer.Error.Should().NotBeNull();
        answer.Error.Message.Should().Contain("no running server holds the workspace");
        Called(fixture.Root).Should().BeEmpty("a sync never starts a server for dead code");
    }
}
