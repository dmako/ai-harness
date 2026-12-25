using AwesomeAssertions;
using Harness.Core.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Versions and constraints as Dart's pub_semver reads them (TASK-0313).</summary>
public sealed class PubSemverTests
{
    [Fact]
    public void VersionsOrderPreReleasesBelowAndBuildsAboveTheirRelease()
    {
        string[] ordered =
        [
            "0.9.9",
            "1.0.0-0",
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-beta.11+1",
            "1.0.0",
            "1.0.0+1",
            "1.0.0+2",
            "1.0.0+10",
            "1.0.0+a",
            "1.0.0+a.1",
            "1.0.1",
            "1.2.0",
            "10.0.0",
        ];

        var versions = ordered.Select(text => PubVersion.Parse(text)!).ToArray();

        versions.Reverse().Order().Select(version => version.Text).Should().Equal(ordered);
        for (var index = 1; index < versions.Length; index++)
        {
            (versions[index - 1] < versions[index]).Should().BeTrue($"{ordered[index - 1]} is below {ordered[index]}");
        }
    }

    [Fact]
    public void VersionsKeepTheirBuildAndCompareNumbersAsNumbers()
    {
        var version = PubVersion.Parse(" 5.4.3+1 ")!;

        (version.Text, version.Major, version.Minor, version.Patch, version.IsPrerelease)
            .Should()
            .Be(("5.4.3+1", 5, 4, 3, false));
        PubVersion.Parse("1.0.0+01").Should().Be(PubVersion.Parse("1.0.0+1")!);
        PubVersion.Parse("1.0.0+01")!.GetHashCode().Should().Be(PubVersion.Parse("1.0.0+1")!.GetHashCode());
        PubVersion.Parse("1.0.0+1").Should().NotBe(PubVersion.Parse("1.0.0")!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("^1.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.x")]
    public void WhatIsNoSingleVersionIsNone(string? text) => PubVersion.Parse(text).Should().BeNull();

    [Theory]
    [InlineData("^1.2.3", "1.2.3", true)]
    [InlineData("^1.2.3", "1.2.2", false)]
    [InlineData("^1.2.3", "1.9.9+4", true)]
    [InlineData("^1.2.3", "2.0.0", false)]
    [InlineData("^1.2.3", "2.0.0-dev", false)]
    [InlineData("^1.2.3", "1.2.3-dev", false)]
    [InlineData("^0.1.2", "0.1.9", true)]
    [InlineData("^0.1.2", "0.2.0", false)]
    [InlineData("^0.0.3", "0.0.9", true)]
    [InlineData("^0.0.3", "0.1.0", false)]
    [InlineData("^1.0.0-dev", "1.0.0", true)]
    [InlineData("^1.0.0+2", "1.0.0+1", false)]
    [InlineData("any", "0.0.1-dev", true)]
    [InlineData("", "99.0.0", true)]
    [InlineData(">=1.0.0 <2.0.0", "1.0.0", true)]
    [InlineData(">=1.0.0 <2.0.0", "2.0.0-dev", false)]
    [InlineData(">= 1.0.0 < 2.0.0", "1.5.0", true)]
    [InlineData(">=1.0.0<2.0.0", "1.5.0", true)]
    [InlineData(">=2.0.0-dev <2.0.0", "2.0.0-dev.3", true)]
    [InlineData("<2.0.0-beta", "2.0.0-alpha", true)]
    [InlineData("<1.0.0+2", "1.0.0+1", true)]
    [InlineData(">1.0.0", "1.0.0", false)]
    [InlineData(">1.0.0", "1.0.0+1", true)]
    [InlineData("<=1.0.0", "1.0.0", true)]
    [InlineData("<=1.0.0", "1.0.0+1", false)]
    [InlineData("1.2.3", "1.2.3", true)]
    [InlineData("1.2.3", "1.2.3+1", false)]
    [InlineData(">1.0.0 <1.0.0", "1.0.0", false)]
    [InlineData(">=2.0.0 <1.0.0", "1.5.0", false)]
    [InlineData(">=1.0.0 >=1.2.0 <3.0.0 <2.0.0", "1.1.0", false)]
    [InlineData(">=1.0.0 >=1.2.0 <3.0.0 <2.0.0", "2.5.0", false)]
    public void ConstraintsAllowWhatPubAllows(string constraint, string version, bool allowed) =>
        PubConstraint.Parse(constraint)!.Contains(PubVersion.Parse(version)!).Should().Be(allowed);

    [Theory]
    [InlineData("^1.2")]
    [InlineData("~1.2.3")]
    [InlineData(">=1.0")]
    [InlineData(">=1.0.0 || <0.5.0")]
    [InlineData("latest")]
    [InlineData("1.0.0, 2.0.0")]
    public void WhatIsNoConstraintIsNone(string text) => PubConstraint.Parse(text).Should().BeNull();

    [Fact]
    public void PubIsItsOwnEcosystemWithItsOwnKeys()
    {
        var pub = PackageEcosystem.Pub;

        PackageEcosystem.Find("PUB").Should().BeSameAs(pub);
        PackageEcosystem.All.Should().Equal(PackageEcosystem.NuGet, PackageEcosystem.Npm, pub);
        pub.Key("Foo", "1.0.0+1").Should().Be("pub:Foo@1.0.0+1");
        pub.Names.Equals("Foo", "foo").Should().BeFalse();
        pub.InUse("1.2.3+4")!.Text.Should().Be("1.2.3+4");
        pub.InUse("^1.2.3").Should().BeNull();
        pub.InUse("1.2.3", unresolved: true).Should().BeNull();
        pub.AdvisoryRange("").Should().BeNull();
        pub.AdvisoryRange("<2.0.0")!.ExclusiveMax!.Text.Should().Be("2.0.0");
        PackageCheck
            .NewerStable(pub.Parse("1.0.0")!, ["1.0.0", "1.0.0+1", "1.1.0-dev", "0.9.0"])!
            .Text.Should()
            .Be("1.0.0+1");
    }
}
