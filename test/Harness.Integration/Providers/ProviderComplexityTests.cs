using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The roslyn-backed-mcp pack's complexity call against the fake MCP worker (TASK-0245): asked only of a loaded
/// workspace, a batch whose answer reaches the limit is split, and each item becomes a member with a relative path.
/// </summary>
[Collection("Provider processes")]
public sealed class ProviderComplexityTests
{
    private const string Name = "roslyn-backed-mcp";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ProviderConfiguration Pack(string worker, int limit) =>
        ConfigurationLoader.PackDefaults(Name)! with
        {
            Command = "dotnet",
            Args = [ProviderFixture.Worker, "normal", worker],
            TimeoutMs = 10000,
            Shared = false,
            Env = new(StringComparer.Ordinal) { ["HARNESS_PROVIDER_CALLS"] = Path.Combine(worker, "calls.log") },
            Complexity = ConfigurationLoader.PackDefaults(Name)!.Complexity! with { Limit = limit },
        };

    private static string[] Called(string worker) =>
        File.Exists(Path.Combine(worker, "calls.log")) ? File.ReadAllLines(Path.Combine(worker, "calls.log")) : [];

    private static ProviderFixture Worker(string root)
    {
        var fixture = new ProviderFixture();
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("workspace_readiness_report.json", """{"workspace":{"verdict":"ready"}}""");
        JsonObject Item(string name, int line, int value, double maintainability) =>
            new()
            {
                ["symbolName"] = name,
                ["symbolKind"] = "Method",
                ["filePath"] = Path.Combine(root, "src", "A.cs"),
                ["line"] = line,
                ["cyclomaticComplexity"] = value,
                ["containingType"] = "A",
                ["maintainabilityIndex"] = maintainability,
            };
        fixture.Write(
            "get_complexity_metrics.json",
            new JsonObject
            {
                ["count"] = 2,
                ["metrics"] = new JsonArray(Item(".ctor", 3, 2, 71.5), Item("Run", 7, 12, 40.2)),
            }.ToJsonString()
        );
        return fixture;
    }

    [Fact]
    public async Task ALoadedWorkspaceIsAskedInBatchesAndAFullAnswerIsSplit()
    {
        using var repository = new ProviderFixture();
        // The server names the files under the root with its links resolved, as on macOS (/var is /private/var).
        using var fixture = Worker(Path.Combine(Path.GetTempPath(), "private", Path.GetFileName(repository.Root)));
        repository.Write("App.slnx", "<Solution />");
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root, limit: 2),
            repository.Root,
            new ProviderProcessFactory()
        );
        var measuring = provider.Should().BeAssignableTo<IComplexityProvider>().Subject;
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var members = await measuring.ComplexityAsync(["src/A.cs", "src/B.cs"], Token);

        // Two files answered with the limit's two items: asked again one file at a time.
        Called(fixture.Root).Count(tool => tool == "get_complexity_metrics").Should().Be(3);
        members.Should().HaveCount(4);
        members[0].Should().Be(new MeasuredMember("src/A.cs", 3, "A.A", "Method", 2, 72));
        members[1].Should().Be(new MeasuredMember("src/A.cs", 7, "A.Run", "Method", 12, 40));
        measuring.ComplexityBatch.Should().Be(10);
        measuring.ComplexitySource.Should().StartWith(Name + " get_complexity_metrics");
    }

    [Fact]
    public async Task TheCallsHarnessMakesItselfAreReportedAsItsOwnQueryTypes()
    {
        using var repository = new ProviderFixture();
        using var fixture = Worker(repository.Root);
        repository.Write("App.slnx", "<Solution />");
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root, limit: 2),
            repository.Root,
            new ProviderProcessFactory()
        );
        var observed = new System.Collections.Concurrent.ConcurrentQueue<(
            ProviderResult Result,
            ProviderRequest Request
        )>();
        provider
            .Should()
            .BeAssignableTo<IProviderCallSource>()
            .Subject.SetCallObserver((result, request) => observed.Enqueue((result, request)));
        await ((IProviderWarmup)provider).WarmAsync(Token);

        _ = await ((IComplexityProvider)provider).ComplexityAsync(["src/A.cs", "src/B.cs"], Token);

        var kinds = observed.Select(o => o.Result.Capability).ToList();
        kinds.Should().Contain("harness:workspace.load");
        kinds.Count(kind => kind == "harness:complexity").Should().Be(3);
        observed.Should().OnlyContain(o => o.Result.Provider == Name && o.Request.Capability == o.Result.Capability);
        observed.First(o => o.Result.Capability == "harness:complexity").Request.Query.Should().Be("2 files");
    }

    [Fact]
    public async Task WithoutALoadedWorkspaceNothingIsAskedAndNothingStarts()
    {
        using var repository = new ProviderFixture();
        using var fixture = Worker(repository.Root);
        repository.Write("App.slnx", "<Solution />");
        await using var provider = GenericMcpProvider.Build(
            Name,
            Pack(fixture.Root, limit: 1000),
            repository.Root,
            new ProviderProcessFactory()
        );

        var members = await ((IComplexityProvider)provider).ComplexityAsync(["src/A.cs"], Token);

        members.Should().BeNull();
        Called(fixture.Root).Should().BeEmpty("a measurement never starts a server");
    }
}
