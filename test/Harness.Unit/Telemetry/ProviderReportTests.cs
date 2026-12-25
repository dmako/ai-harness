using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Core.Reports;
using Harness.Core.Telemetry;
using Xunit;

namespace Harness.Unit.Telemetry;

/// <summary>
/// The providers a report speaks of (TASK-0246): only those the project serves with now, each named once among the
/// problems even when several of its capabilities fail or are slow.
/// </summary>
public sealed class ProviderReportTests
{
    private static ProviderMetrics Slow(string provider, string capability, long p95) =>
        new()
        {
            Provider = provider,
            Capability = capability,
            Calls = 40,
            P95MS = p95,
            HitShare = -1,
        };

    private static LocalReport Report(params ProviderMetrics[] providers) =>
        new()
        {
            Days = 30,
            Metrics = new() { Providers = providers },
        };

    [Fact]
    public void AProviderSlowInTwoCapabilitiesIsOneProblemNamingBoth()
    {
        var findings = ReportAnalyzer.Findings(
            Report(
                Slow("roslyn-backed-mcp", "code.callers", 30_400),
                Slow("roslyn-backed-mcp", "code.references", 12_800),
                Slow("ripwire", "code.references", 3_700)
            ),
            DateTimeOffset.UtcNow,
            []
        )!;

        var providers = findings.Where(f => f.Area is "providers").ToArray();
        providers.Should().HaveCount(2);
        var roslyn = providers.Single(f => f.Message.StartsWith("roslyn-backed-mcp ", StringComparison.Ordinal));
        roslyn.Level.Should().Be("problem");
        roslyn
            .Message.Should()
            .Be(
                "roslyn-backed-mcp callers was slow: p95 30.4 s over 40 calls; also references was slow: p95 12.8 s over 40 calls"
            );
        roslyn
            .Action.Should()
            .Be("lower its timeout or route the capability elsewhere; slow calls hold up get_context");
        providers.Single(f => f.Message.StartsWith("ripwire ", StringComparison.Ordinal)).Level.Should().Be("warn");
    }

    [Fact]
    public void AProblemAndAWarningOfOneProviderMergeUnderTheProblem()
    {
        var failing = Slow("roslyn-backed-mcp", "code.impact", 100) with { ErrorRate = 0.2, Errors = 8 };
        var findings = ReportAnalyzer.Findings(
            Report(Slow("roslyn-backed-mcp", "code.callers", 12_000), failing),
            DateTimeOffset.UtcNow,
            []
        )!;

        var only = findings.Should().ContainSingle(f => f.Area == "providers").Subject;
        only.Level.Should().Be("problem");
        only.Message.Should()
            .StartWith("roslyn-backed-mcp callers was slow")
            .And.Contain("; also impact failed 20% of 40 calls");
        only.Action.Should().Contain("lower its timeout").And.Contain("run harness doctor");
    }

    [Fact]
    public void ReportsServeOnlyEnabledProvidersWhosePackShipsAndTheBuiltInSearchAndNuGet()
    {
        var serving = RemovedPacks.Serving(
            new Dictionary<string, ProviderConfiguration>
            {
                ["roslyn-backed-mcp"] = new() { Pack = "roslyn-backed-mcp" },
                ["graphify-csharp"] = new() { Pack = "graphify-csharp", Type = RemovedPacks.ProviderType },
                ["graphify"] = new() { Pack = "graphify-csharp" },
                ["ripwire"] = new() { Pack = "ripwire", Enabled = false },
            }
        );

        serving
            .Should()
            .BeEquivalentTo(
                "roslyn-backed-mcp",
                SearchTools.ProviderName,
                PackageTools.ProviderName,
                PackageTools.NpmProviderName,
                PackageTools.PubProviderName
            );
        RemovedPacks
            .Serving(new Dictionary<string, ProviderConfiguration> { ["nuget"] = new() { Enabled = false } })
            .Should()
            .BeEquivalentTo(
                [SearchTools.ProviderName, PackageTools.NpmProviderName, PackageTools.PubProviderName],
                "a table turning the built-in NuGet provider off is respected"
            );
        RemovedPacks
            .Serving(new Dictionary<string, ProviderConfiguration> { ["npm"] = new() { Enabled = false } })
            .Should()
            .BeEquivalentTo(
                [SearchTools.ProviderName, PackageTools.ProviderName, PackageTools.PubProviderName],
                "a table turning the built-in npm provider off is respected"
            );
        RemovedPacks.Names.Should().Contain("graphify-csharp");
    }
}
