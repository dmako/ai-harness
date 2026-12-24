using AwesomeAssertions;
using Harness.Core.Projects;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Xunit;

namespace Harness.Unit.Projects;

public sealed class ProjectInspectionTests
{
    private static readonly string Missing = Path.Combine(
        Path.GetTempPath(),
        "harness-" + Guid.NewGuid().ToString("N")
    );

    private static ProjectLocation Location(string database) =>
        new("root", "state", database, null, ConfigurationLoader.LoadFiles(Missing, Missing));

    [Fact]
    public void FailuresNameTheirFixAndAnUninitializedProjectWarns()
    {
        var inspection = new ProjectInspection(Location(Missing), null, "no git", "bad key");

        inspection
            .Checks("1.0")
            .Should()
            .Equal(
                new HealthCheck("binary", "ok", "1.0"),
                new HealthCheck("config", "fail", "bad key", "correct the file and key named above"),
                new HealthCheck("git", "fail", "no git", "run harness inside a Git working tree"),
                new HealthCheck("project", "warn", "not initialized", "run 'harness init'"),
                new HealthCheck("database", "ok", $"{Missing} (will be created by 'harness init')")
            );
        (inspection with { DatabaseError = "broken" })
            .Checks("1.0")
            .Should()
            .Contain(
                new HealthCheck(
                    "database",
                    "fail",
                    "broken",
                    "run 'harness init' with a compatible binary; restore a backup if the ledger is invalid"
                )
            );
    }

    [Fact]
    public void OptionalChecksFollowTheCoreOnesInOrder()
    {
        var database = Path.GetTempFileName();
        try
        {
            static HealthCheck Check(string name) => new(name, "ok", name);
            var inspection = new ProjectInspection(
                Location(database),
                new GitHead("main", "0123456789abcdef", false, false),
                null,
                null
            )
            {
                Project = new ProjectIdentity("prj_1", "root", database, "", ""),
                SchemaVersion = HarnessDatabase.LatestSchemaVersion - 1,
                AutoIndex = Check("auto-index"),
                Runtime = Check("runtime"),
                Roslyn = Check("roslyn"),
                Search = Check("search"),
                Knowledge = Check("knowledge"),
                Metrics = Check("metrics"),
                Workspaces = [Check("workspace")],
                Degraded = [Check("degraded")],
            };

            var checks = inspection.Checks("1.0");

            checks
                .Select(check => check.Name)
                .Should()
                .Equal(
                    "binary",
                    "config",
                    "git",
                    "project",
                    "database",
                    "metrics",
                    "knowledge",
                    "search",
                    "roslyn",
                    "runtime",
                    "auto-index",
                    "workspace",
                    "degraded"
                );
            checks[1].Should().Be(new HealthCheck("config", "ok", "configuration loaded"));
            checks[2].Should().Be(new HealthCheck("git", "ok", "root — main at 0123456789ab"));
            checks[3].Should().Be(new HealthCheck("project", "ok", "prj_1, 0 worktree(s)"));
            checks[4]
                .Should()
                .Be(
                    new HealthCheck(
                        "database",
                        "warn",
                        $"{database}, schema {HarnessDatabase.LatestSchemaVersion - 1}/{HarnessDatabase.LatestSchemaVersion}",
                        "run 'harness init' with a compatible binary; restore a backup if the ledger is invalid"
                    )
                );
        }
        finally
        {
            File.Delete(database);
        }
    }
}
