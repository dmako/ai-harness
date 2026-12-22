using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Unit.Providers;

/// <summary>
/// roslyn-config (TASK-0243): the Roslyn-Backed-MCP settings checked against the repository and what the provider was
/// measured doing, each with the value harness proposes, and the fix that writes them into the provider's table.
/// </summary>
public sealed class RoslynProviderCheckTests
{
    private const string Name = "roslyn-backed-mcp";
    private static readonly string Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo"));

    /// <summary>The pack's provider, as a table with only these lines in a project config loads it.</summary>
    private static ProviderConfiguration Provider(string table = "")
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "config.toml");
        File.WriteAllText(path, $"[providers.{Name}]\n{table}");
        return ConfigurationLoader.LoadFiles("", path).Value.Providers[Name];
    }

    private static ProviderConfiguration Without(ProviderConfiguration provider, params string[] keys)
    {
        var env = new Dictionary<string, string>(provider.Env, StringComparer.Ordinal);
        foreach (var key in keys)
        {
            env.Remove(key);
        }

        return provider with
        {
            Env = env,
        };
    }

    private static RoslynCheck Check(ProviderConfiguration provider, RoslynContext? context = null) =>
        RoslynProviderCheck.Evaluate(Name, provider, context ?? new RoslynContext { Root = Root, Projects = 21 });

    private static RoslynFinding Single(RoslynCheck check, string id) =>
        check.Findings.Should().ContainSingle(finding => finding.Id == id).Subject;

    private static ProviderObservedCall Failed(string tool, string error, long ms = 1000) =>
        new(DateTimeOffset.UtcNow, tool, ms, false, false, error);

    [Fact]
    public void ThePacksSettingsFitAnOrdinarySolution()
    {
        var check = Check(Provider());

        check.Findings.Should().BeEmpty();
        (check.Level, check.Fix).Should().Be(("ok", null));
        check.Detail.Should().Be("[providers.roslyn-backed-mcp] settings fit the repository");
        RoslynProviderCheck
            .Find(new Dictionary<string, ProviderConfiguration> { [Name] = Provider() })!
            .Value.Name.Should()
            .Be(Name);
        RoslynProviderCheck
            .Find(new Dictionary<string, ProviderConfiguration> { [Name] = Provider("enabled = false\n") })
            .Should()
            .BeNull();
    }

    [Fact]
    public void EverySettingTheCheckReadsIsListedWithItsDefault()
    {
        RoslynProviderCheck
            .Settings.Select(setting => setting.Name)
            .Should()
            .Contain([
                RoslynProviderCheck.SanctionedRoots,
                RoslynProviderCheck.MaxWorkspaces,
                RoslynProviderCheck.RequestTimeout,
                RoslynProviderCheck.BuildTimeout,
                RoslynProviderCheck.RateLimit,
                RoslynProviderCheck.RateWindow,
                RoslynProviderCheck.FailOpen,
            ])
            .And.OnlyHaveUniqueItems();
        RoslynProviderCheck
            .Settings.Should()
            .OnlyContain(setting => setting.Default.Length > 0 && setting.Effect.Length > 0);
        var pack = File.ReadAllText(
            Path.Combine(
                AppContext.BaseDirectory,
                "..",
                "..",
                "..",
                "..",
                "..",
                "src",
                "Harness.Infrastructure",
                "Configuration",
                "Packs",
                "roslyn-backed-mcp.toml"
            )
        );
        RoslynProviderCheck
            .Settings.Should()
            .OnlyContain(setting => pack.Contains(setting.Name, StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutSanctionedRootsTheServerRefusesEveryPathSoItFails()
    {
        var finding = Single(Check(Without(Provider(), RoslynProviderCheck.SanctionedRoots)), "sanctioned-roots");

        (finding.Level, finding.Current, finding.Proposed).Should().Be(("fail", "", "{root}"));
        finding.Change.Should().Be("ROSLYNMCP_SANCTIONED_ROOTS: (unset) to {root}");
        var open = Without(
            Provider("env = { ROSLYNMCP_PATH_VALIDATION_FAIL_OPEN = \"true\" }\n"),
            RoslynProviderCheck.SanctionedRoots
        );
        Single(Check(open), "sanctioned-roots").Level.Should().Be("warn");
    }

    [Fact]
    public void SanctionedRootsMustHoldEveryWorktreeTheProviderServes()
    {
        var other = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "repo-feature"));
        var fixedRoot = Provider($"env = {{ ROSLYNMCP_SANCTIONED_ROOTS = {TomlValues.Toml(Root)} }}\n");
        var context = new RoslynContext { Root = Root, Worktrees = [Root, other] };

        var finding = Single(Check(fixedRoot, context), "sanctioned-roots");

        (finding.Level, finding.Current, finding.Proposed).Should().Be(("fail", Root, "{root}"));
        finding.Message.Should().Contain(other).And.NotContain(Root + ",");
        Check(Provider(), context).Findings.Should().BeEmpty("each worktree sanctions its own root");
        var parent = Provider($"env = {{ ROSLYNMCP_SANCTIONED_ROOTS = {TomlValues.Toml(Path.GetTempPath())} }}\n");
        Check(parent, context).Findings.Should().BeEmpty("both lie below it");
        Check(Provider("env = { ROSLYNMCP_SANCTIONED_ROOTS = \".\" }\n"), context)
            .Findings.Should()
            .BeEmpty("it starts in the worktree");
    }

    [Fact]
    public void MaxWorkspacesMustHoldTheSolutionsOneServerLoads()
    {
        var zero = Single(Check(Provider("env = { ROSLYNMCP_MAX_WORKSPACES = \"0\" }\n")), "max-workspaces");
        (zero.Level, zero.Current, zero.Proposed).Should().Be(("warn", "0", "16"));
        zero.Message.Should().Contain("fewer than the 1 solution(s)");
        Single(Check(Provider("env = { ROSLYNMCP_MAX_WORKSPACES = \"many\" }\n")), "max-workspaces")
            .Message.Should()
            .Contain("is many");
        Single(Check(Provider(), new() { Root = Root, Solutions = 20 }), "max-workspaces").Proposed.Should().Be("20");

        var refused = Check(
            Provider("env = { ROSLYNMCP_MAX_WORKSPACES = \"16\" }\n"),
            new()
            {
                Root = Root,
                Observed = [Failed("workspace_load", "The server is already tracking 16 workspaces.")],
            }
        );
        var full = Single(refused, "max-workspaces");
        (full.Current, full.Proposed).Should().Be(("16", "32"));
        full.Message.Should().Contain("refused a load");
    }

    [Fact]
    public void TheRequestTimeoutBoundsTheLoadMeasuredOrEstimatedFromTheProjects()
    {
        var unset = Without(Provider(), RoslynProviderCheck.RequestTimeout);
        var estimated = Single(Check(unset, new() { Root = Root, Projects = 100 }), "request-timeout");
        (estimated.Current, estimated.Proposed).Should().Be(("", "240"));
        estimated.Message.Should().Contain("(120 s)").And.Contain("about 120 s for 100 projects");

        var measured = Check(
            Provider(),
            new()
            {
                Root = Root,
                Projects = 10,
                Observed = [new(DateTimeOffset.UtcNow, "workspace_load", 250_000, true)],
            }
        );
        var slow = Single(measured, "request-timeout");
        (slow.Current, slow.Proposed).Should().Be(("300", "510"));
        slow.Message.Should().Contain("measured 250 s");

        var failed = Check(
            Provider(),
            new()
            {
                Root = Root,
                Observed =
                [
                    Failed(
                        "workspace_load",
                        "The Request timer expired after 300,1s (configured for 300,0s). Increase ROSLYNMCP_REQUEST_TIMEOUT_SECONDS if this operation needs more time.",
                        300_100
                    ),
                ],
            }
        );
        Single(failed, "request-timeout").Proposed.Should().Be("600");
        var harness = Single(failed, "timeout-ms");
        (harness.Current, harness.Proposed)
            .Should()
            .Be(("300000", "600000"), "harness waits as long as the server may");
    }

    [Fact]
    public void TheBuildTimeoutIsProposedFromTheBuildsMeasuredAndTheFailuresAtIt()
    {
        var near = Single(
            Check(
                Provider(),
                new() { Root = Root, Observed = [new(DateTimeOffset.UtcNow, "build_workspace", 280_000, true)] }
            ),
            "build-timeout"
        );
        (near.Current, near.Proposed).Should().Be(("", "570"));
        near.Message.Should().Contain("ROSLYNMCP_BUILD_TIMEOUT_SECONDS (300 s)").And.Contain("measured 280 s");
        Check(
            Provider(),
            new() { Root = Root, Observed = [new(DateTimeOffset.UtcNow, "build_workspace", 60_000, true)] }
        )
            .Findings.Should()
            .BeEmpty();

        var failed = Check(
            Provider("env = { ROSLYNMCP_BUILD_TIMEOUT_SECONDS = \"120\" }\n"),
            new()
            {
                Root = Root,
                Observed =
                [
                    Failed(
                        "workspace_load",
                        "The restore phase has no time budget left (ROSLYNMCP_BUILD_TIMEOUT_SECONDS)."
                    ),
                ],
            }
        );
        Single(failed, "build-timeout").Proposed.Should().Be("240");
    }

    [Fact]
    public void AFailureNamingAnotherTimeoutProposesTwiceItsValue()
    {
        var check = Check(
            Provider(),
            new()
            {
                Root = Root,
                Observed =
                [
                    Failed(
                        "workspace_load",
                        "workspace auto-restore timed out before completing; raise ROSLYNMCP_RESTORE_TIMEOUT_SECONDS or run dotnet restore"
                    ),
                ],
            }
        );

        var restore = Single(check, "restore-timeout");
        (restore.Key, restore.Proposed).Should().Be(("ROSLYNMCP_RESTORE_TIMEOUT_SECONDS", "180"));
    }

    [Fact]
    public void AFailureFromBeforeTheConfigurationChangedNoLongerCounts()
    {
        var at = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero);
        ProviderObservedCall[] observed =
        [
            new(at, "callers_callees", 10, false, false, "Rate limit exceeded"),
            new(at, "workspace_load", 290_000, true),
        ];

        var check = Check(
            Provider(),
            new()
            {
                Root = Root,
                Observed = observed,
                Since = at.AddMinutes(1),
            }
        );

        check.Findings.Should().NotContain(finding => finding.Id == "rate-limit");
        Single(check, "request-timeout").Message.Should().Contain("measured 290 s", "a duration still counts");
        Single(
            Check(
                Provider(),
                new()
                {
                    Root = Root,
                    Observed = observed,
                    Since = at,
                }
            ),
            "rate-limit"
        );
    }

    [Fact]
    public void TheRateLimitMustLetOneImpactSearchThrough()
    {
        var low = Single(Check(Provider("env = { ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS = \"120\" }\n")), "rate-limit");
        (low.Current, low.Proposed).Should().Be(("120", "400"));
        low.Message.Should().Contain("200 calls one impact search");

        var refused = Check(
            Provider(),
            new() { Root = Root, Observed = [Failed("callers_callees", "Rate limit exceeded: 400 per 60 s")] }
        );
        Single(refused, "rate-limit").Proposed.Should().Be("800");
    }

    [Fact]
    public void HarnessTimeoutMsMustOutlastTheLoadAndTheServersRequestTimeout()
    {
        var short_ = Single(Check(Provider("timeout_ms = 60000\n")), "timeout-ms");
        (short_.Key, short_.Current, short_.Proposed).Should().Be(("timeout_ms", "60000", "300000"));
        short_.Message.Should().Contain("below ROSLYNMCP_REQUEST_TIMEOUT_SECONDS (300 s)");

        var given = Check(
            Provider(),
            new()
            {
                Root = Root,
                Observed = [new(DateTimeOffset.UtcNow, "workspace_load", 300_000, false, true, "timed out")],
            }
        );
        var timedOut = given.Findings.Single(finding => finding.Id == "timeout-ms");
        (timedOut.Current, timedOut.Proposed).Should().Be(("300000", "600000"));
        timedOut.Message.Should().Contain("1 call(s) outlasted timeout_ms (300 s)");
    }

    [Fact]
    public void MemoryMbMustHoldTheLoadedSolutionMeasuredOrEstimated()
    {
        var estimated = Single(Check(Provider(), new() { Root = Root, Projects = 300 }), "memory-mb");
        (estimated.Current, estimated.Proposed).Should().Be(("3072", "5120"));
        estimated.Message.Should().Contain("300 projects need about 3400 MB");

        var restarted = Single(
            Check(
                Provider(),
                new()
                {
                    Root = Root,
                    Projects = 20,
                    PeakMemoryBytes = 3000L * 1048576,
                    Restarts = 2,
                }
            ),
            "memory-mb"
        );
        restarted.Message.Should().Contain("restarted 2 time(s)").And.Contain("3000 MB");
        restarted.Proposed.Should().Be("4608");
        Check(Provider("memory_mb = 0\n"), new() { Root = Root, Projects = 900 })
            .Findings.Should()
            .NotContain(finding => finding.Id == "memory-mb", "0 is unbounded");
    }

    [Fact]
    public void TheCheckIsAHealthCheckWhoseFixHarnessUiPreviews()
    {
        var check = Check(Provider("env = { ROSLYNMCP_MAX_WORKSPACES = \"0\" }\n"));
        var health = RoslynProviderFix.Health(check);

        (health.Name, health.Level).Should().Be(("roslyn-config", "warn"));
        HarnessFix.Command(health.Fix!).Should().Equal("doctor", "--fix", "roslyn-config");
        HarnessFix.Previewed(health).Should().BeTrue();
    }

    [Fact]
    public void ProjectsAreCountedFromTheSolution()
    {
        using var directory = new TemporaryDirectory();
        var slnx = Path.Combine(directory.Path, "App.slnx");
        File.WriteAllText(
            slnx,
            """<Solution><Folder Name="/src/"><Project Path="src/A/A.csproj" /><Project Path="src/B/B.csproj" /></Folder><Project Path="tools/C.vbproj" /></Solution>"""
        );
        var sln = Path.Combine(directory.Path, "App.sln");
        File.WriteAllText(
            sln,
            "Project(\"{FAE04EC0}\") = \"A\", \"src\\A\\A.csproj\", \"{1}\"\nEndProject\nProject(\"{2150E333}\") = \"src\", \"src\", \"{2}\"\nEndProject\n"
        );

        RoslynProviderCheck.ProjectCount(slnx).Should().Be(2);
        RoslynProviderCheck.ProjectCount(sln).Should().Be(1);
        RoslynProviderCheck
            .ProjectCount(Path.Combine(directory.Path, "App.csproj"))
            .Should()
            .Be(0, "it does not exist");
        RoslynProviderCheck.ProjectCount("").Should().Be(0);
    }

    [Fact]
    public void TheFixAddsServerSettingsToTheTablesEnvAndKeepsTheOnesItSets()
    {
        var text = "# mine\n[providers.roslyn-backed-mcp]   # C#\nenv = { EXTRA = \"1\" }\ntimeout_ms = 60000\n";
        RoslynFinding[] proposed =
        [
            new("max-workspaces", "warn", "", RoslynProviderCheck.MaxWorkspaces, "0", "16"),
            new("timeout-ms", "warn", "", "timeout_ms", "60000", "300000"),
        ];

        var update = RoslynProviderFix.Write(text, Name, proposed);

        update.Problem.Should().BeEmpty();
        update
            .Text.Should()
            .Be(
                "# mine\n[providers.roslyn-backed-mcp]   # C#\nenv = { EXTRA = \"1\", ROSLYNMCP_MAX_WORKSPACES = \"16\" }\ntimeout_ms = 300000\n"
            );
        RoslynProviderFix
            .Write(update.Text, Name, proposed)
            .Changed.Should()
            .BeFalse("a second run has nothing to set");

        var subtable = "[providers.roslyn-backed-mcp]\n\n[providers.roslyn-backed-mcp.env]\nEXTRA = \"1\"\n";
        RoslynProviderFix
            .Write(subtable, Name, proposed)
            .Text.Should()
            .Be(
                "[providers.roslyn-backed-mcp]\ntimeout_ms = 300000\n\n[providers.roslyn-backed-mcp.env]\nEXTRA = \"1\"\nROSLYNMCP_MAX_WORKSPACES = \"16\"\n"
            );
        RoslynProviderFix
            .Write("", Name, proposed)
            .Text.Should()
            .Be("[providers.roslyn-backed-mcp]\ntimeout_ms = 300000\nenv = { ROSLYNMCP_MAX_WORKSPACES = \"16\" }\n");
    }

    [Fact]
    public void AWrittenEnvKeepsThePacksOtherSettings()
    {
        using var directory = new TemporaryDirectory();
        var path = Path.Combine(directory.Path, "config.toml");
        var update = RoslynProviderFix.Write(
            "[providers.roslyn-backed-mcp]\n",
            Name,
            [new("max-workspaces", "warn", "", RoslynProviderCheck.MaxWorkspaces, "", "4")]
        );
        File.WriteAllText(path, update.Text);

        var env = ConfigurationLoader.LoadFiles("", path).Value.Providers[Name].Env;

        env.Should()
            .Contain(RoslynProviderCheck.MaxWorkspaces, "4")
            .And.Contain(RoslynProviderCheck.SanctionedRoots, "{root}");
    }

    [Fact]
    public void ObservationsKeepLoadsSlowCallsAndLimitFailuresOnly()
    {
        var now = DateTimeOffset.UtcNow;
        ProviderObservations.Worth(new(now, "workspace_load", 10, true), load: true).Should().BeTrue();
        ProviderObservations.Worth(new(now, "find_references", 10, true), load: false).Should().BeFalse();
        ProviderObservations.Worth(new(now, "find_references", 6000, true), load: false).Should().BeTrue();
        ProviderObservations
            .Worth(new(now, "find_references", 10, false, false, "\"category\": \"NotFound\""), load: false)
            .Should()
            .BeFalse("a symbol not found says nothing about a limit");
        ProviderObservations
            .Worth(new(now, "callers_callees", 10, false, false, "Rate limit exceeded"), load: false)
            .Should()
            .BeTrue();
        ProviderObservations.Worth(new(now, "callers_callees", 10, false, true), load: false).Should().BeTrue();
    }

    [Fact]
    public void ObservationsAreKeptPerProviderAndRepositoryNewestLast()
    {
        using var directory = new TemporaryDirectory();
        var store = new ProviderObservations(directory.Path);
        var at = new DateTimeOffset(2026, 12, 14, 20, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < ProviderObservations.Kept + 5; i++)
        {
            store.Record(
                Name,
                Root,
                new(at.AddSeconds(i), "workspace_load", i, i % 2 is 0, i is 3, i is 1 ? "boom" : "")
            );
        }

        var calls = store.Read(Name, Root);

        calls.Should().HaveCount(ProviderObservations.Kept);
        calls[0].Ms.Should().Be(5);
        calls[^1].Should().Be(new ProviderObservedCall(at.AddSeconds(54), "workspace_load", 54, true));
        store
            .Read(Name, Root.ToUpperInvariant())
            .Should()
            .HaveCount(OperatingSystem.IsWindows() ? ProviderObservations.Kept : 0);
        store.Read("other", Root).Should().BeEmpty();
        var odd = new ProviderObservations(directory.Path);
        odd.Record("x", Root, new(at, "t", 1, false, true, "boom"));
        odd.Read("x", Root).Should().Equal(new ProviderObservedCall(at, "t", 1, false, true, "boom"));
        ProviderObservations
            .DirectoryFor(Path.Combine(directory.Path, "config.toml"))
            .Should()
            .Be(Path.Combine(directory.Path, "providers", "observed"));
    }
}
