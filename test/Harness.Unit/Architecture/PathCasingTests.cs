using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// A solution or a ProjectReference that names a project in another casing than its file (TASK-0263): where the file
/// system ignores case (Windows, macOS on its default volumes) it is the same project, under the file's own spelling; where case matters it names
/// nothing and is still reported.
/// </summary>
public sealed class PathCasingTests
{
    private static Dictionary<string, string> Files() =>
        new()
        {
            ["App.slnx"] = "<Solution><Project Path=\"app/app.csproj\"/><Project Path=\"Lib/Lib.csproj\"/></Solution>",
            ["App/App.csproj"] =
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><ProjectReference Include=\"..\\lib\\LIB.csproj\" /></ItemGroup></Project>",
            ["Lib/Lib.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>",
        };

    private static (ProjectBuild Build, ProjectArchitecture Architecture, bool IgnoresCase) Read()
    {
        using var tree = new ReaderTree(Files());
        var repository = tree.Repository();
        var build = new BuildReader(repository, new(repository)).Dotnet();
        return (build, ArchitectureAnalyzer.Analyze(build), repository.IgnoresCase);
    }

    [Fact]
    public void WhereCaseIsIgnoredASolutionEntryAndAReferenceInAnotherCasingNameTheFileUnderItsOwnSpelling()
    {
        var (build, architecture, ignoresCase) = Read();
        Assert.SkipUnless(ignoresCase, "the file system decides: this one minds case");

        build.Solutions.Should().ContainSingle().Which.Projects.Should().Equal("App/App.csproj", "Lib/Lib.csproj");
        build.Solutions[0].Missing.Should().BeNull();
        build
            .Projects.Select(unit => unit.Path)
            .Should()
            .Equal(["App/App.csproj", "Lib/Lib.csproj"], "one project, one spelling");
        var app = build.Projects.Single(unit => unit.Path == "App/App.csproj");
        app.Solutions.Should().Equal("App.slnx");
        app.References.Should().Equal("Lib/Lib.csproj");
        app.ReferenceLocations!.Keys.Should().Equal("Lib/Lib.csproj");
        app.UnresolvedReferences.Should().BeNull();

        architecture
            .Findings.Should()
            .NotContain(finding =>
                finding.Kind == "no-solution"
                || finding.Kind == "missing-project"
                || finding.Kind == "unresolved-reference"
            );
        architecture
            .Projects.Single(project => project.Path == "App/App.csproj")
            .References.Should()
            .Equal("Lib/Lib.csproj");
    }

    [Fact]
    public void WhereCaseMattersAnEntryInAnotherCasingNamesNoFileAndIsStillReported()
    {
        var (build, architecture, ignoresCase) = Read();
        Assert.SkipWhen(ignoresCase, "the file system decides: this one ignores case");

        build.Solutions.Should().ContainSingle().Which.Missing.Should().Equal("app/app.csproj");
        build.Projects.Single(unit => unit.Path == "App/App.csproj").Solutions.Should().BeEmpty();
        architecture
            .Findings.Should()
            .Contain(finding => finding.Kind == "no-solution" && finding.Project == "App/App.csproj");
        architecture
            .Findings.Should()
            .Contain(finding => finding.Kind == "missing-project" && finding.Evidence!.Contains("App.slnx"));
        architecture
            .Findings.Should()
            .Contain(finding => finding.Kind == "missing-project" && finding.Project == "App/App.csproj");
    }
}
