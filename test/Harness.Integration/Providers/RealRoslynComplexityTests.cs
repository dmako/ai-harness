using System.Diagnostics;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Clones;
using Harness.Infrastructure.Architecture.Complexity;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Providers.Mcp;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>
/// The pinned Roslyn-Backed-MCP measures a sample project (TASK-0245): every member harness counts is matched with the
/// server's value, the values agree with harness's own count, and measuring stays well within a sync's time. Runs the
/// real server through dnx (it downloads it from nuget.org), so only with HARNESS_REAL_ROSLYN=1; CI sets it on
/// Windows, Linux and macOS.
/// </summary>
[Collection("Provider processes")]
public sealed class RealRoslynComplexityTests
{
    private const string Name = "roslyn-backed-mcp";

    private const string Samples = """
        using System;
        using System.Collections.Generic;
        using System.Linq;

        namespace Samples;

        public class Router
        {
            private readonly Dictionary<string, int> _routes = new();

            public int Count => _routes.Count;

            public Router(bool strict) : this(strict ? 1 : 2) { }

            private Router(int mode) { _ = mode; }

            [Obsolete("kept for the sample")]
            public int Plain(int a) { return a; }

            public int Branches(int a, bool b)
            {
                if (a > 0 && b) { return 1; }
                for (var i = 0; i < a; i++) { a--; }
                foreach (var key in _routes.Keys) { a += key.Length; }
                while (a > 10) { a /= 2; }
                do { a++; } while (a < 0);
                return a > 5 || b ? a : -a;
            }

            public string Map(int code) => code switch { 200 => "ok", 404 => "missing", 500 => "error", _ => "other" };

            public int Cases(DayOfWeek day)
            {
                switch (day)
                {
                    case DayOfWeek.Saturday:
                    case DayOfWeek.Sunday:
                        return 0;
                    default:
                        return 1;
                }
            }

            public int? Nulls(string? s, int[]? xs) => s?.Length ?? xs?[0];

            public string Holes(bool a, string? b) => $"{(a ? "yes" : "no")} {b?.Length ?? 0}";

            public string[] Collection(bool a, string[] b) => a ? ["x"] : b;

            public int Guarded(Func<int> run)
            {
                try { return run(); }
                catch (InvalidOperationException e) when (e.Message.Length > 0) { return -1; }
                catch (Exception) { return -2; }
            }

            public int Local(int x)
            {
                return Inner(x) + _routes.Values.Count(v => v > 0 && v < 10);

                static int Inner(int y) => y > 0 ? 1 : 0;
            }
        }
        """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ThePinnedServerMeasuresEveryCountedMemberAsHarnessCountsIt()
    {
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HARNESS_REAL_ROSLYN") is "1",
            "Set HARNESS_REAL_ROSLYN=1 to run Roslyn-Backed-MCP through dnx (it is downloaded from nuget.org)."
        );
        using var repository = new ProviderFixture();
        Directory.CreateDirectory(Path.Combine(repository.Root, "src"));
        repository.Write("Samples.slnx", """<Solution><Project Path="src/Samples.csproj" /></Solution>""");
        repository.Write(
            "src/Samples.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><TargetFramework>net11.0</TargetFramework><Nullable>enable</Nullable></PropertyGroup>
            </Project>
            """
        );
        repository.Write("src/Samples.cs", Samples);
        await using var provider = GenericMcpProvider.Build(
            Name,
            ConfigurationLoader.PackDefaults(Name)! with
            {
                Shared = false,
            },
            repository.Root,
            new ProviderProcessFactory()
        );
        await ((IProviderWarmup)provider).WarmAsync(Token);

        var measuring = Stopwatch.StartNew();
        var exact = await ((IComplexityProvider)provider).ComplexityAsync(["src/Samples.cs"], Token);
        measuring.Stop();

        exact.Should().NotBeNull("the warm-up loaded the workspace");
        measuring.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "one file is measured well within a sync");
        var extractor = new CloneExtractor(new AnalysisRepository(repository.Root, ["src/Samples.cs"], Token));
        var counted = extractor
            .Complexity()
            .ToDictionary(member => (member.Name, member.Line), member => member.Complexity);
        var joined = new ComplexityReader(extractor)
            .Values(new Dictionary<string, ComplexityThresholds> { ["csharp"] = new(11, 21, 51) }, exact)
            .Where(value => counted.ContainsKey((value.Member.Name, value.Member.Line)))
            .ToArray();
        joined
            .Should()
            .HaveCount(counted.Count)
            .And.OnlyContain(value => value.Measured, "every counted member is matched");
        joined
            .Select(value => (value.Member.Name, value.Member.Line, value.Member.Complexity))
            .Should()
            .BeEquivalentTo(
                counted.Select(pair => (pair.Key.Name, pair.Key.Line, pair.Value)),
                "harness counts as the server does"
            );
        exact.Should().Contain(member => member.Name == "Router.Map" && member.Complexity == 5);
    }
}
