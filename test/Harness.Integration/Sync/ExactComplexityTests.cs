using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.Complexity;
using Harness.Infrastructure.Architecture.Metrics;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Sync;
using Harness.Providers.Registry;
using Xunit;

namespace Harness.Integration.Sync;

/// <summary>
/// Exact C# complexity from the complexity provider (TASK-0245): a sync measures the files whose content changed while
/// a server holds the workspace, keeps the others' values, and counts from source what it could not measure.
/// </summary>
public sealed class ExactComplexityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASyncMeasuresChangedFilesOnlyAndTheirValuesReplaceTheCount()
    {
        using var fixture = await ComplexityFixture.CreateAsync();
        await using var provider = new FakeMeasurer { ["App/Router.cs#Route"] = 40, ["Lib/Clock.cs#Tick"] = 3 };

        var first = await fixture.SyncAsync(provider);

        // The sync fixture has two C# files of its own.
        first.Metrics.Should().Be("exact for 4 of 4 C# files (measured 4, kept 0)");
        provider.Calls.SelectMany(call => call).Should().Contain(["App/Router.cs", "Lib/Clock.cs"]).And.HaveCount(4);
        var measured = await fixture.RouteAsync();
        measured.Measure.Should().Be(40);
        measured.Level.Should().Be("warn");
        measured.Source.Tool.Should().Be(ComplexityReader.Measured);
        measured.Why.Should().Contain("Measured by Roslyn-Backed-MCP (maintainability index 30)");
        fixture.Store.Status().State.Should().Be("ready");

        // Only the changed file is asked again; the other keeps its stored values.
        provider.Calls.Clear();
        provider["App/Router.cs#Route"] = 41;
        fixture.Inner.Write("App/Router.cs", ComplexityFixture.Router(15));
        await fixture.Inner.CommitAsync("one more branch");
        var second = await fixture.SyncAsync(provider);
        second.Metrics.Should().Be("exact for 4 of 4 C# files (measured 1, kept 3)");
        provider.Calls.Should().ContainSingle().Which.Should().Equal("App/Router.cs");
        (await fixture.RouteAsync()).Measure.Should().Be(41);
        fixture.Store.Load()!.Commit.Should().Be(second.State.Commit);
    }

    [Fact]
    public async Task WithoutARunningServerChangedFilesAreCountedFromSourceUntilALaterSyncMeasuresThem()
    {
        using var fixture = await ComplexityFixture.CreateAsync();
        await using var provider = new FakeMeasurer { ["App/Router.cs#Route"] = 40, ["Lib/Clock.cs#Tick"] = 3 };
        await fixture.SyncAsync(provider);

        provider.Running = false;
        fixture.Inner.Write("App/Router.cs", ComplexityFixture.Router(15));
        await fixture.Inner.CommitAsync("one more branch");
        var waiting = await fixture.SyncAsync(provider);

        waiting.Metrics.Should().Contain("exact for 3 of 4 C# files (measured 0, kept 3)");
        waiting.Metrics.Should().Contain("no running roslyn-backed-mcp server holds the workspace");
        var counted = await fixture.RouteAsync();
        counted.Measure.Should().Be(15);
        counted.Source.Tool.Should().Be("internal/complexity");
        var status = fixture.Store.Status();
        status.State.Should().Be("partial");
        status.Detail.Should().Contain("exact for 3 of 4 C# files");
        status.Fix.Should().Be(ComplexityStore.Fix);

        // A later sync with the server running measures it, although nothing else changed.
        provider.Running = true;
        provider["App/Router.cs#Route"] = 16;
        (await fixture.SyncAsync(provider)).Metrics.Should().Be("exact for 4 of 4 C# files (measured 1, kept 3)");
        (await fixture.RouteAsync()).Measure.Should().Be(16);
    }

    [Fact]
    public async Task AFailedAnswerIsReportedByDoctorAndLeavesTheCount()
    {
        using var fixture = await ComplexityFixture.CreateAsync();
        await using var provider = new FakeMeasurer
        {
            Failure = new ProviderException("roslyn-backed-mcp", "workspace is not loaded", "get_complexity_metrics"),
        };

        var result = await fixture.SyncAsync(provider);

        result.Metrics.Should().Contain("workspace is not loaded");
        (await fixture.RouteAsync()).Source.Tool.Should().Be("internal/complexity");
        var status = fixture.Store.Status();
        status.State.Should().Be("failed");
        status.Detail.Should().Contain("workspace is not loaded");
        (await fixture.Inner.Lifecycle.InspectAsync(fixture.Inner.Root, Token))
            .Checks("test")
            .Should()
            .ContainSingle(check => check.Name == "metrics")
            .Which.Level.Should()
            .Be("warn");
    }

    [Fact]
    public async Task ASyncMeasuresOnlyWithinItsTimeAndTheNextGoesOn()
    {
        // Each sync gets one answer and then a call that only the sync's budget ends, so how many files a sync
        // measures does not depend on how punctually a loaded machine fires timers.
        using var fixture = await ComplexityFixture.CreateAsync(timeoutMs: 300);
        await using var provider = new FakeMeasurer
        {
            ["App/Router.cs#Route"] = 40,
            ["Lib/Clock.cs#Tick"] = 3,
            AnswersPerSync = 1,
        };

        var first = await fixture.SyncAsync(provider);

        first.Metrics.Should().Contain("exact for 1 of 4 C# files (measured 1, kept 0)");
        first.Metrics.Should().Contain("timeout_ms");
        var second = await fixture.SyncAsync(provider);
        second.Metrics.Should().StartWith("exact for 2 of 4 C# files (measured 1, kept 1)");
    }

    [Fact]
    public async Task DisabledExactComplexityIsNeitherMeasuredNorShown()
    {
        using var fixture = await ComplexityFixture.CreateAsync(enabled: false);
        await using var provider = new FakeMeasurer { ["App/Router.cs#Route"] = 40 };

        var result = await fixture.SyncAsync(provider);

        result.Metrics.Should().BeEmpty();
        provider.Calls.Should().BeEmpty();
        (await fixture.RouteAsync()).Source.Tool.Should().Be("internal/complexity");
        (await fixture.Inner.Lifecycle.InspectAsync(fixture.Inner.Root, Token))
            .Checks("test")
            .Should()
            .NotContain(check => check.Name == "metrics");
    }

    [Fact]
    public async Task WhatTheMetricsExeWorkerLeftIsRemovedAndItsRunsAreIgnored()
    {
        using var fixture = await ComplexityFixture.CreateAsync();
        var runs = Path.Combine(fixture.Store.Directory, "runs");
        Directory.CreateDirectory(runs);
        await File.WriteAllTextAsync(
            Path.Combine(runs, "0123456789abcdef0123456789abcdef01234567.json"),
            """{"commit":"0123456","state":"done","members":[{"path":"App/Router.cs","line":4,"name":"Router.Route","kind":"method","complexity":99,"maintainability":1,"project":""}]}""",
            Token
        );
        await File.WriteAllTextAsync(Path.Combine(fixture.Store.Directory, "worker.json"), "{}", Token);
        var tools = Path.Combine(
            Path.GetDirectoryName(Path.GetFullPath(fixture.Inner.Lifecycle.GlobalConfigurationPath))!,
            "tools",
            "metrics-5.6.0"
        );
        Directory.CreateDirectory(tools);

        await using var provider = new FakeMeasurer { ["App/Router.cs#Route"] = 40 };
        await fixture.SyncAsync(provider);

        (await fixture.RouteAsync()).Measure.Should().Be(40);
        Directory.Exists(runs).Should().BeFalse();
        File.Exists(Path.Combine(fixture.Store.Directory, "worker.json")).Should().BeFalse();
        Directory.Exists(Path.GetDirectoryName(tools)).Should().BeFalse();
    }

    /// <summary>
    /// A complexity provider that answers the values it is told about, at the line the member's declaration starts:
    /// "File.cs#Member" = complexity.
    /// </summary>
    private sealed class FakeMeasurer : Dictionary<string, int>, IComplexityProvider
    {
        public List<string[]> Calls { get; } = [];
        public bool Running { get; set; } = true;
        public ProviderException? Failure { get; init; }

        /// <summary>Calls answered per sync; a later call waits until it is cancelled. Null answers every call.</summary>
        public int? AnswersPerSync { get; init; }
        public int Answered { get; set; }
        public string Root { get; set; } = "";

        public string Name => "roslyn-backed-mcp";
        public string ComplexitySource => "roslyn-backed-mcp get_complexity_metrics fake";
        public int ComplexityBatch => 1;

        public async Task<IReadOnlyList<MeasuredMember>?> ComplexityAsync(
            IReadOnlyList<string> files,
            CancellationToken cancellationToken = default
        )
        {
            if (!Running)
            {
                return null;
            }

            Calls.Add(files.ToArray());
            if (AnswersPerSync is { } answers && Answered++ >= answers)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (Failure is not null)
            {
                throw Failure;
            }

            return this.Where(pair => files.Contains(pair.Key.Split('#')[0]))
                .Select(pair =>
                {
                    var (file, name) = (pair.Key.Split('#')[0], pair.Key.Split('#')[1]);
                    var lines = File.ReadAllLines(Path.Combine(Root, file));
                    var line = Array.FindIndex(lines, text => text.Contains($" {name}(", StringComparison.Ordinal)) + 1;
                    while (line > 1 && lines[line - 2].TrimStart().StartsWith('[', StringComparison.Ordinal))
                    {
                        line--;
                    }

                    var type = Path.GetFileNameWithoutExtension(file);
                    return new MeasuredMember(file, line, type + "." + name, "Method", pair.Value, 30);
                })
                .ToArray();
        }

        public IReadOnlyList<CapabilityInfo> Capabilities() => [];

        public ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new ProviderHealth("ok"));

        public Task<ProviderResult> ExecuteAsync(
            ProviderRequest request,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ComplexityFixture(SyncFixture inner, string projectId) : IDisposable
    {
        public SyncFixture Inner => inner;
        public ComplexityStore Store => ComplexityStore.For(inner.Lifecycle.GlobalConfigurationPath, projectId);

        public static async Task<ComplexityFixture> CreateAsync(bool enabled = true, int timeoutMs = 120000)
        {
            var inner = await SyncFixture.CreateAsync();
            try
            {
                inner.Write(
                    "Lib/Lib.csproj",
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>"
                );
                inner.Write(
                    "App/App.csproj",
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>"
                        + "<ItemGroup><ProjectReference Include=\"../Lib/Lib.csproj\" /></ItemGroup></Project>"
                );
                inner.Write(
                    "Lib/Clock.cs",
                    "namespace Lib;\npublic class Clock\n{\n    public int Tick(int a) => a + 1;\n}\n"
                );
                inner.Write("App/Router.cs", Router(14));
                inner.Write(
                    ".harness/config.toml",
                    $"[architecture.complexity.metrics]\nenabled = {(enabled ? "true" : "false")}\n"
                        + $"timeout_ms = {timeoutMs}\n"
                );
                await inner.CommitAsync("projects");
                using var database = inner.Database();
                var id = Harness.Infrastructure.Projects.ProjectStore.Load(database)!.Id;
                return new(inner, id);
            }
            catch
            {
                inner.Dispose();
                throw;
            }
        }

        /// <summary>A method of this complexity, with an attribute line before its name, as the server reports it.</summary>
        public static string Router(int complexity) =>
            "namespace App;\npublic class Router\n{\n    [System.Obsolete]\n    public int Route(int a)\n    {\n"
            + string.Concat(Enumerable.Repeat("        if (a > 0) { a--; }\n", complexity - 1))
            + "        return a;\n    }\n}\n";

        public async Task<ProjectSyncResult> SyncAsync(FakeMeasurer provider)
        {
            provider.Root = inner.Root;
            provider.Answered = 0;
            await using var registry = new ProviderRegistry();
            registry.Register(provider);
            return await new ProjectSynchronizer(inner.Lifecycle, providers: registry).RunAsync(
                inner.Root,
                token: Token
            );
        }

        public async Task<Finding> RouteAsync()
        {
            using var database = inner.Database();
            var sets = new FindingSets(
                inner.Root,
                projectId,
                database,
                inner.Lifecycle.GlobalConfigurationPath,
                inner.Lifecycle.Registry
            );
            return (await sets.ReadAsync("project", Token))
                .Groups.Single()
                .Findings.Should()
                .ContainSingle(finding => finding.Key == "complexity:App/Router.cs#Router.Route")
                .Which;
        }

        public void Dispose() => inner.Dispose();
    }
}
