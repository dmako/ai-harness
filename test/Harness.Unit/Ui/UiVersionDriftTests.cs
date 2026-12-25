using System.Diagnostics;
using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Workspaces;
using Harness.Unit.Architecture;
using Xunit;

namespace Harness.Unit.Ui;

public sealed class UiVersionDriftTests
{
    private static string Project(string references, string props = "") =>
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
        + props
        + "</PropertyGroup><ItemGroup>\n"
        + references
        + "</ItemGroup></Project>";

    private static string Package(string name, string version) =>
        $"<PackageReference Include=\"{name}\" Version=\"{version}\" />\n";

    [Fact]
    public async Task OnlyPackagesAtSeveralVersionsAcrossSeveralProjectsDriftAndToolingStaysANote()
    {
        using var alpha = new ReaderTree(
            new()
            {
                ["A/A.csproj"] = Project(
                    Package("Major", "2.0.0")
                        + Package("Minor", "1.1.0")
                        + Package("xunit", "1.0.0")
                        + Package("Checks", "1.0.0")
                        + Package("Same", "1.0.0")
                        + Package("Property", "$(PropertyVersion)")
                ),
                // Two versions in one project only do not drift between projects.
                ["B/B.csproj"] = Project(Package("Local", "1.0.0")),
                ["C/C.csproj"] = Project(Package("Local", "2.0.0")),
                ["web/package.json"] = """{"dependencies":{"intl":"^1.0.0"}}""",
                ["mobile/pubspec.yaml"] = "name: a\ndependencies:\n  dio: ^5.4.0\n",
                ["web/node_modules/dep/package.json"] = """{"dependencies":{"Major":"9.0.0"}}""",
                ["IntegrationSuite/Suite.csproj"] = Project(
                    Package("Fixtures", "1.0.0"),
                    "<IsTestProject>true</IsTestProject>"
                ),
            }
        );
        using var beta = new ReaderTree(
            new()
            {
                ["A/A.csproj"] = Project(
                    Package("Major", "1.0.0")
                        + Package("Minor", "1.2.0")
                        + Package("xunit", "2.0.0")
                        + Package("Same", "1.0.0")
                        + Package("Property", "3.0.0")
                ),
                ["test/Checks.csproj"] = Project(Package("Checks", "2.0.0")),
                // pub's intl is not npm's
                ["pubspec.yaml"] = "name: b\ndependencies:\n  dio: ^4.0.0\n  intl: ^0.20.2\n",
                ["Other/Suite.csproj"] = Project(Package("Fixtures", "2.0.0"), "<IsTestProject>true</IsTestProject>"),
            }
        );
        foreach (var root in new[] { alpha.Root, beta.Root })
        {
            using var git = Process.Start("git", ["-C", root, "init", "-q"]);
            await git.WaitForExitAsync(TestContext.Current.CancellationToken);
        }
        WorkspaceMember[] members =
        [
            new("alpha", "a", alpha.Root, ""),
            new("gone", "g", Path.Combine(alpha.Root, "missing"), ""),
            new("beta", "b", beta.Root, ""),
        ];
        var issues = await UiReadService.VersionDriftAsync(
            members,
            new WorkspaceEvidenceReader(members),
            TestContext.Current.CancellationToken
        );

        issues
            .Select(issue => (issue["subject"]!.ToString(), issue["level"]!.ToString(), issue["summary"]!.ToString()))
            .Should()
            .Equal(
                ("Checks", "warn", "2 versions across 2 projects · different majors"),
                ("Fixtures", "info", "2 versions across 2 projects · different majors"),
                ("Major", "warn", "2 versions across 2 projects · different majors"),
                ("Minor", "info", "2 versions across 2 projects"),
                ("dio", "warn", "2 versions across 2 projects · different majors"),
                ("xunit", "info", "2 versions across 2 projects · different majors")
            );
        var major = issues[2];
        major["title"]!.ToString().Should().Be("Major at 2 versions: 1.0.0 (1), 2.0.0 (1)");
        major["why"]!.ToString().Should().StartWith("The projects use different major versions");
        issues[3]["why"]!.ToString().Should().StartWith("The projects build against different versions");
        issues[5]["why"]!.ToString().Should().StartWith("Build and test tooling");
        major["projects"]!.ToJsonString().Should().Be("""["alpha","beta"]""");
        major["evidence"]!
            .ToJsonString()
            .Should()
            .Be(
                """[{"project":"beta","path":"A/A.csproj","line":2,"note":"1.0.0"},{"project":"alpha","path":"A/A.csproj","line":2,"note":"2.0.0"}]"""
            );
    }
}
