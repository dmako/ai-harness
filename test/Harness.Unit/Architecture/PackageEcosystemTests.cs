using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Findings;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Package checks, findings and update tasks per ecosystem, NuGet's unchanged (TASK-0285).</summary>
public sealed class PackageEcosystemTests
{
    [Theory]
    [InlineData("nuget", "NuGet")]
    [InlineData("NuGet", "NuGet")]
    [InlineData(" npm ", "npm")]
    public void AnEcosystemIsFoundByItsName(string name, string display) =>
        PackageEcosystem.Find(name)!.DisplayName.Should().Be(display);

    [Theory]
    [InlineData("pypi")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownEcosystemIsNone(string? name) => PackageEcosystem.Find(name).Should().BeNull();

    [Fact]
    public void EachEcosystemReadsItsOwnVersionsAndRanges()
    {
        PackageEcosystem.NuGet.Parse("1.0").Should().BeOfType<NuGetVersion>();
        PackageEcosystem.Npm.Parse("1.0").Should().BeNull("npm versions have three parts");
        PackageEcosystem.Npm.Parse("1.0.0").Should().BeOfType<NpmVersion>();
        PackageEcosystem.NuGet.AdvisoryRange("[1.0, 2.0)")!.Contains(NuGetVersion.Parse("1.5")!).Should().BeTrue();
        PackageEcosystem.NuGet.AdvisoryRange("<2.0.0").Should().BeNull();
        PackageEcosystem.Npm.AdvisoryRange("<2.0.0")!.Contains(NpmVersion.Parse("2.0.0-rc.1")!).Should().BeTrue();
        PackageEcosystem.Npm.AdvisoryRange("<2.0.0")!.Contains(NuGetVersion.Parse("1.0.0")!).Should().BeFalse();
    }

    [Theory]
    [InlineData("1.2.3", "1.2.3")]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("^1.2.3", null)]
    [InlineData("~1.2", null)]
    [InlineData("latest", null)]
    [InlineData("file:../lib", null)]
    public void AnNpmVersionInUseIsOneExactVersion(string declared, string? expected)
    {
        PackageEcosystem.Npm.InUse(declared)?.Text.Should().Be(expected);
        PackageEcosystem.Npm.InUse(declared, unresolved: true).Should().BeNull();
    }

    [Fact]
    public void NuGetKeysStayAsTheyWereAndNpmKeysAreApart()
    {
        PackageCheck.Key("Acme.Json", "1.2.0-RC").Should().Be("acme.json@1.2.0-rc");
        PackageEcosystem.NuGet.Key("Acme.Json", "1.2.0-RC").Should().Be("acme.json@1.2.0-rc");
        PackageEcosystem.Npm.Key("@acme/json", "1.2.0-RC").Should().Be("npm:@acme/json@1.2.0-RC");
        new PackageStatus("React", "18.2.0", null, []).Key.Should().Be("react@18.2.0");
        new PackageStatus("react", "18.2.0", null, []) { Ecosystem = PackageEcosystem.Npm }
            .Key.Should()
            .Be("npm:react@18.2.0");
    }

    [Fact]
    public void TheSameNameInNuGetAndNpmHasTwoStatusesAndFindings()
    {
        var nuget = new PackageStatus("react", "18.2.0", "19.0.0", []);
        var npm = new PackageStatus(
            "react",
            "18.2.0",
            null,
            [new("high", "https://github.com/advisories/GHSA-react", "<18.3.0", "18.3.0")]
        )
        {
            Ecosystem = PackageEcosystem.Npm,
        };
        var statuses = new[] { nuget, npm }.ToDictionary(status => status.Key, StringComparer.Ordinal);
        var project = Unit("src/App/App.csproj", new BuildPackage("react", "18.2.0"));
        var manifest = Unit("src/App/ClientApp/package.json", new BuildPackage("react", "18.2.0"));

        statuses.Should().HaveCount(2);
        PackageCheck
            .Findings(project, statuses, outdated: true)
            .Select(finding => finding.Key)
            .Should()
            .Equal("outdated-package:src/App/App.csproj|react");
        var npmFinding = PackageCheck.Findings(manifest, statuses, outdated: true, PackageEcosystem.Npm).Single();
        npmFinding.Key.Should().Be("vulnerable-package:src/App/ClientApp/package.json|react");
        npmFinding.Level.Should().Be("problem");
        npmFinding.Fix.Should().Contain("18.3.0");
    }

    [Fact]
    public void NpmFindingsSkipRangesWithoutAVersionInUse()
    {
        var manifest = Unit("package.json", new BuildPackage("left-pad", "^1.3.0"));
        var statuses = new Dictionary<string, PackageStatus>(StringComparer.Ordinal)
        {
            ["npm:left-pad@^1.3.0"] = new("left-pad", "^1.3.0", "1.3.0", []) { Ecosystem = PackageEcosystem.Npm },
        };

        PackageCheck.Findings(manifest, statuses, outdated: true, PackageEcosystem.Npm).Should().BeEmpty();
    }

    [Fact]
    public void AnUpdateOfNpmPackagesNamesTheirEcosystem()
    {
        var manifest = Unit(
            "web/package.json",
            new BuildPackage("lodash", "4.17.20"),
            new BuildPackage("Lodash", "1.0.0")
        );
        var statuses = new Dictionary<string, PackageStatus>(StringComparer.Ordinal)
        {
            ["npm:lodash@4.17.20"] = new(
                "lodash",
                "4.17.20",
                "4.17.21",
                [new("high", "https://github.com/advisories/GHSA-lodash", "<4.17.21", "4.17.21")]
            )
            {
                Ecosystem = PackageEcosystem.Npm,
            },
            ["lodash@4.17.20"] = new("lodash", "4.17.20", "9.0.0", []),
        };

        var due = PackageUpdates.Due(
            [manifest],
            statuses,
            new HashSet<string>(["lodash", "Lodash"], StringComparer.OrdinalIgnoreCase),
            PackageEcosystem.Npm
        );

        due.Should().ContainSingle("npm names are case-sensitive, and Lodash 1.0.0 has no status");
        due[0]
            .Should()
            .Match<PackageUpdate>(update =>
                update.Name == "lodash" && update.Target == "4.17.21" && update.Ecosystem == PackageEcosystem.Npm
            );
        var task = PackageUpdates.Definition("ARCH-0001", due);
        task.Goal.Should().StartWith("Update the npm package lodash");
        task.Priority.Should().Be("high");
    }

    [Fact]
    public void ANuGetUpdateReadsAsBefore()
    {
        var project = Unit("src/App/App.csproj", new BuildPackage("Acme.Json", "1.2.0"));
        var statuses = new Dictionary<string, PackageStatus>(StringComparer.Ordinal)
        {
            ["acme.json@1.2.0"] = new("Acme.Json", "1.2.0", "2.0.0", []),
            ["npm:Acme.Json@1.2.0"] = new("Acme.Json", "1.2.0", "3.0.0", []) { Ecosystem = PackageEcosystem.Npm },
        };

        var due = PackageUpdates.Due(
            [project],
            statuses,
            new HashSet<string>(["acme.json"], StringComparer.OrdinalIgnoreCase)
        );

        due.Single().Target.Should().Be("2.0.0");
        due.Single().Ecosystem.Should().BeSameAs(PackageEcosystem.NuGet);
        PackageUpdates.Definition("ARCH-0001", due).Goal.Should().StartWith("Update the NuGet package Acme.Json");
        // a .csproj manifest keeps its unit's keys; an npm manifest's equal name stays apart by its id
        var inventory = new PackageInventory([
            new("src/App/App.csproj", "App", "nuget", [new("Acme.Json", "1.2.0", "1.2.0")]),
            new("src/App/ClientApp/package.json", "client", "npm", [new("Acme.Json", "^1.2.0", "1.2.0")]),
        ]);
        PackageUpdates
            .Keys(inventory)
            .Select(key => (key.Id, key.Key))
            .Should()
            .Equal(
                ("Acme.Json", "vulnerable-package:src/App/App.csproj|Acme.Json"),
                ("Acme.Json", "outdated-package:src/App/App.csproj|Acme.Json"),
                ("npm:Acme.Json", "vulnerable-package:src/App/ClientApp/package.json|Acme.Json"),
                ("npm:Acme.Json", "outdated-package:src/App/ClientApp/package.json|Acme.Json")
            );
        PackageUpdates.Parse("npm:@scope/ui").Should().Be((PackageEcosystem.Npm, "@scope/ui"));
        PackageUpdates.Parse("Acme.Json").Should().Be((PackageEcosystem.NuGet, "Acme.Json"));
    }

    [Fact]
    public void AnUpdateAcrossEcosystemsNamesBoth()
    {
        PackageUpdate[] updates =
        [
            new("Acme.Json", ["1.2.0"], "2.0.0", [], ["src/App/App.csproj"]),
            new("react", ["18.2.0"], "19.0.0", [], ["src/App/ClientApp/package.json"])
            {
                Ecosystem = PackageEcosystem.Npm,
            },
        ];

        PackageUpdates.Definition("ARCH-0001", updates).Goal.Should().StartWith("Update 2 NuGet and npm packages");
    }

    private static BuildUnit Unit(string path, params BuildPackage[] packages)
    {
        var unit = new BuildUnit { Name = Path.GetFileName(Path.GetDirectoryName(path)) ?? path, Path = path };
        unit.Packages.AddRange(packages);
        return unit;
    }
}
