using AwesomeAssertions;
using Harness.Core.Architecture;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// npm versions and ranges with node-semver's meaning (TASK-0285); the cases follow node-semver's own fixtures
/// (comparison, range-parse, range-include, range-exclude).
/// </summary>
public sealed class NpmSemverTests
{
    private static NpmVersion V(string text, bool loose = false) => NpmVersion.Parse(text, loose)!;

    [Theory]
    [InlineData("0.0.0", "0.0.0-foo")]
    [InlineData("0.0.1", "0.0.0")]
    [InlineData("1.0.0", "0.9.9")]
    [InlineData("0.10.0", "0.9.0")]
    [InlineData("0.99.0", "0.10.0")]
    [InlineData("2.0.0", "1.2.3")]
    [InlineData("1.2.3", "1.2.3-asdf")]
    [InlineData("1.2.3", "1.2.3-4")]
    [InlineData("1.2.3", "1.2.3-4-foo")]
    [InlineData("1.2.3-5-foo", "1.2.3-5")]
    [InlineData("1.2.3-5", "1.2.3-4")]
    [InlineData("1.2.3-5-foo", "1.2.3-5-Foo")]
    [InlineData("3.0.0", "2.7.2+asdf")]
    [InlineData("1.2.3-a.10", "1.2.3-a.5")]
    [InlineData("1.2.3-a.b", "1.2.3-a.5")]
    [InlineData("1.2.3-a.b", "1.2.3-a")]
    [InlineData("1.2.3-a.b.c.10.d.5", "1.2.3-a.b.c.5.d.100")]
    [InlineData("1.2.3-r2", "1.2.3-r100")]
    [InlineData("1.2.3-r100", "1.2.3-R2")]
    [InlineData("1.0.0-beta.11", "1.0.0-beta.2")]
    [InlineData("1.0.0-rc.1", "1.0.0-beta.11")]
    [InlineData("1.0.0-alpha.beta", "1.0.0-alpha.1")]
    [InlineData("1.0.0-alpha.1", "1.0.0-alpha")]
    [InlineData("1.0.0-1", "1.0.0-0")]
    [InlineData("1.0.0-123456789012345678901", "1.0.0-99999999999999999999")]
    public void VersionsCompareAsNodeSemverDoes(string higher, string lower)
    {
        V(higher).Should().BeGreaterThan(V(lower));
        V(lower).Should().BeLessThan(V(higher));
        (V(higher) > V(lower)).Should().BeTrue();
        ((PackageVersion)V(lower) < V(higher)).Should().BeTrue();
    }

    [Theory]
    [InlineData("1.2.3", "v1.2.3")]
    [InlineData("1.2.3-beta+build", "1.2.3-beta+otherbuild")]
    [InlineData("1.2.3+build", "1.2.3+otherbuild")]
    [InlineData("  1.2.3  ", "1.2.3")]
    public void PrefixBuildMetadataAndSpacesDoNotCount(string left, string right)
    {
        V(left).Should().Be(V(right));
        V(left).GetHashCode().Should().Be(V(right).GetHashCode());
        V(left).Text.Should().Be(V(right).Text);
    }

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("1.2.3-beta.1+sha.5114f85", "1.2.3-beta.1")]
    [InlineData("9007199254740991.0.0", "9007199254740991.0.0")]
    public void TheTextIsTheCanonicalVersion(string text, string expected) => V(text).Text.Should().Be(expected);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("1.2")]
    [InlineData("1")]
    [InlineData("1.2.3.4")]
    [InlineData("01.2.3")]
    [InlineData("1.02.3")]
    [InlineData("1.2.03")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3+")]
    [InlineData("1.2.3-beta..1")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.3beta")]
    [InlineData("=1.2.3")]
    [InlineData("a.b.c")]
    [InlineData(">1.2.3")]
    [InlineData("^1.2.3")]
    [InlineData("1.2.x")]
    [InlineData("latest")]
    [InlineData("npm:react@18.2.0")]
    [InlineData("9007199254740992.0.0")]
    [InlineData("1.2.3-beta_1")]
    public void WhatIsNoStrictVersionDoesNotParse(string text) => NpmVersion.Parse(text).Should().BeNull();

    [Fact]
    public void AVersionLongerThanNodeSemverAllowsDoesNotParse() =>
        NpmVersion.Parse("1.2.3-" + new string('a', 256)).Should().BeNull();

    [Theory]
    [InlineData("=1.2.3", "1.2.3")]
    [InlineData("v=  1.2.3", "1.2.3")]
    [InlineData("01.02.03", "1.2.3")]
    [InlineData("1.2.3beta", "1.2.3-beta")]
    [InlineData("1.2.3-01", "1.2.3-1")]
    public void LooseTextParses(string text, string expected) => V(text, loose: true).Text.Should().Be(expected);

    [Fact]
    public void PreReleaseIdentifiersAreCaseSensitive()
    {
        V("1.0.0-Beta").Should().NotBe(V("1.0.0-beta"));
        V("1.0.0-Beta").Should().BeLessThan(V("1.0.0-beta"));
        V("1.0.0-beta").IsPrerelease.Should().BeTrue();
        V("1.0.0").IsPrerelease.Should().BeFalse();
        V("1.0.0-beta.2").Prerelease.Should().Equal("beta", "2");
    }

    [Fact]
    public void VersionsOfDifferentEcosystemsDoNotCompare()
    {
        PackageVersion npm = V("1.0.0");
        PackageVersion nuget = NuGetVersion.Parse("1.0.0")!;
        npm.Equals(nuget).Should().BeFalse();
        var compare = () => npm.CompareTo(nuget);
        compare.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("1.0.0 - 2.0.0", ">=1.0.0 <=2.0.0")]
    [InlineData("1 - 2", ">=1.0.0 <3.0.0-0")]
    [InlineData("1.0 - 2.0", ">=1.0.0 <2.1.0-0")]
    [InlineData("1.2 - 3.4.5", ">=1.2.0 <=3.4.5")]
    [InlineData("1.2.3 - 3.4", ">=1.2.3 <3.5.0-0")]
    [InlineData("1.2 - 3.4", ">=1.2.0 <3.5.0-0")]
    [InlineData("x - 1.0.0", "<=1.0.0")]
    [InlineData("1.0.0 - x", ">=1.0.0")]
    [InlineData("1.2.3-pre+asdf - 2.4.3-pre+asdf", ">=1.2.3-pre <=2.4.3-pre")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("=1.0.0", "1.0.0")]
    [InlineData("v1.0.0", "1.0.0")]
    [InlineData(">=*", "*")]
    [InlineData("", "*")]
    [InlineData("*", "*")]
    [InlineData("x", "*")]
    [InlineData("X", "*")]
    [InlineData("||", "*")]
    [InlineData(">=1.0.0", ">=1.0.0")]
    [InlineData(">1.0.0", ">1.0.0")]
    [InlineData("<=2.0.0", "<=2.0.0")]
    [InlineData("<2.0.0", "<2.0.0")]
    [InlineData(">= 1.0.0", ">=1.0.0")]
    [InlineData(">=  1.0.0", ">=1.0.0")]
    [InlineData("> 1.0.0", ">1.0.0")]
    [InlineData("<=   2.0.0", "<=2.0.0")]
    [InlineData("0.1.20 || 1.2.4", "0.1.20||1.2.4")]
    [InlineData(">=0.2.3 || <0.0.1", ">=0.2.3||<0.0.1")]
    [InlineData("2.x.x", ">=2.0.0 <3.0.0-0")]
    [InlineData("1.2.x", ">=1.2.0 <1.3.0-0")]
    [InlineData("1.2.x || 2.x", ">=1.2.0 <1.3.0-0||>=2.0.0 <3.0.0-0")]
    [InlineData("2.*.*", ">=2.0.0 <3.0.0-0")]
    [InlineData("1.2.*", ">=1.2.0 <1.3.0-0")]
    [InlineData("2", ">=2.0.0 <3.0.0-0")]
    [InlineData("2.3", ">=2.3.0 <2.4.0-0")]
    [InlineData("=0.7.x", ">=0.7.0 <0.8.0-0")]
    [InlineData("<=0.7.x", "<0.8.0-0")]
    [InlineData(">=0.7.x", ">=0.7.0")]
    [InlineData("<1", "<1.0.0-0")]
    [InlineData("< 1", "<1.0.0-0")]
    [InlineData(">=1", ">=1.0.0")]
    [InlineData(">= 1", ">=1.0.0")]
    [InlineData("<1.2", "<1.2.0-0")]
    [InlineData("< 1.2", "<1.2.0-0")]
    [InlineData(">1", ">=2.0.0")]
    [InlineData(">1.2", ">=1.3.0")]
    [InlineData("<=1", "<2.0.0-0")]
    [InlineData(">X", "<0.0.0-0")]
    [InlineData("<X", "<0.0.0-0")]
    [InlineData("<x <* || >* 2.x", "<0.0.0-0")]
    [InlineData(">x 2.x || * || <x", "*")]
    [InlineData("~2.4", ">=2.4.0 <2.5.0-0")]
    [InlineData("~>3.2.1", ">=3.2.1 <3.3.0-0")]
    [InlineData("~1", ">=1.0.0 <2.0.0-0")]
    [InlineData("~>1", ">=1.0.0 <2.0.0-0")]
    [InlineData("~> 1", ">=1.0.0 <2.0.0-0")]
    [InlineData("~1.0", ">=1.0.0 <1.1.0-0")]
    [InlineData("~ 1.0", ">=1.0.0 <1.1.0-0")]
    [InlineData("~1.2.3-beta.2", ">=1.2.3-beta.2 <1.3.0-0")]
    [InlineData("~x", "*")]
    [InlineData("^0", "<1.0.0-0")]
    [InlineData("^ 1", ">=1.0.0 <2.0.0-0")]
    [InlineData("^0.1", ">=0.1.0 <0.2.0-0")]
    [InlineData("^1.0", ">=1.0.0 <2.0.0-0")]
    [InlineData("^1.2", ">=1.2.0 <2.0.0-0")]
    [InlineData("^0.0.1", ">=0.0.1 <0.0.2-0")]
    [InlineData("^0.0.1-beta", ">=0.0.1-beta <0.0.2-0")]
    [InlineData("^0.1.2", ">=0.1.2 <0.2.0-0")]
    [InlineData("^0.1.2-beta", ">=0.1.2-beta <0.2.0-0")]
    [InlineData("^0.0.x", "<0.1.0-0")]
    [InlineData("^0.x", "<1.0.0-0")]
    [InlineData("^1.2.3", ">=1.2.3 <2.0.0-0")]
    [InlineData("^1.2.3-beta.4", ">=1.2.3-beta.4 <2.0.0-0")]
    [InlineData("^1.2.3+build", ">=1.2.3 <2.0.0-0")]
    [InlineData("^x", "*")]
    [InlineData("^ 1.2 ^ 1", ">=1.2.0 <2.0.0-0 >=1.0.0")]
    [InlineData(">=1.0.0 <1.1.0", ">=1.0.0 <1.1.0")]
    public void RangesReadAsNodeSemverDoes(string range, string expected) =>
        NpmRange.Parse(range)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData("1.0.0 - 2.0.0", ">=1.0.0-0 <2.0.1-0")]
    [InlineData("1 - 2", ">=1.0.0-0 <3.0.0-0")]
    [InlineData("1.0 - 2.0", ">=1.0.0-0 <2.1.0-0")]
    [InlineData("^0.0.1", ">=0.0.1-0 <0.0.2-0")]
    [InlineData("^0.1.2", ">=0.1.2-0 <0.2.0-0")]
    [InlineData("^1.2.3", ">=1.2.3 <2.0.0-0")]
    [InlineData("^1.2", ">=1.2.0-0 <2.0.0-0")]
    [InlineData("1.2.x", ">=1.2.0-0 <1.3.0-0")]
    [InlineData(">=1.2", ">=1.2.0-0")]
    [InlineData("*", "*")]
    public void IncludingPreReleasesLowersTheFloors(string range, string expected) =>
        NpmRange.Parse(range, includePrerelease: true)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData(">01.02.03", ">1.2.3")]
    [InlineData("~1.2.3beta", ">=1.2.3-beta <1.3.0-0")]
    [InlineData(">=09090", ">=9090.0.0")]
    [InlineData("== 1.0.0 || foo", "1.0.0")]
    [InlineData(">=1.0.0 foo <2", ">=1.0.0 <2.0.0-0")]
    public void LooseRangesKeepTheComparatorsTheyCanRead(string range, string expected) =>
        NpmRange.Parse(range, loose: true)!.ToString().Should().Be(expected);

    [Theory]
    [InlineData(">01.02.03")]
    [InlineData("~1.2.3beta")]
    [InlineData(">=09090")]
    [InlineData("latest")]
    [InlineData("next")]
    [InlineData("file:../shared")]
    [InlineData("git+https://github.com/org/repo.git")]
    [InlineData("https://example.org/pkg.tgz")]
    [InlineData("npm:react@^18")]
    [InlineData("workspace:*")]
    [InlineData(">=1.0.0 foo")]
    [InlineData("1.2.3.4")]
    [InlineData("^1.2.3-")]
    [InlineData("1.2.3 -")]
    [InlineData(">=")]
    [InlineData("^")]
    [InlineData("1.2.3 || latest")]
    [InlineData(">=1.0.0 <")]
    public void WhatIsNoStrictRangeDoesNotParse(string range) => NpmRange.Parse(range).Should().BeNull();

    [Theory]
    [InlineData("latest")]
    [InlineData("foo || bar")]
    [InlineData(null)]
    public void WhatHasNoComparatorIsNoRangeEvenLoose(string? range) =>
        NpmRange.Parse(range, loose: true).Should().BeNull();

    [Theory]
    [InlineData("1.0.0 - 2.0.0", "1.2.3")]
    [InlineData("^1.2.3+build", "1.2.3")]
    [InlineData("^1.2.3+build", "1.3.0")]
    [InlineData("1.2.3-pre+asdf - 2.4.3-pre+asdf", "1.2.3")]
    [InlineData("1.2.3-pre+asdf - 2.4.3-pre+asdf", "1.2.3-pre.2")]
    [InlineData("1.2.3-pre+asdf - 2.4.3-pre+asdf", "2.4.3-alpha")]
    [InlineData("1.2.3+asdf - 2.4.3+asdf", "1.2.3")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData(">=*", "0.2.4")]
    [InlineData("", "1.0.0")]
    [InlineData("*", "1.2.3")]
    [InlineData(">=1.0.0", "1.0.0")]
    [InlineData(">=1.0.0", "1.0.1")]
    [InlineData(">=1.0.0", "1.1.0")]
    [InlineData(">1.0.0", "1.0.1")]
    [InlineData(">1.0.0", "1.1.0")]
    [InlineData("<=2.0.0", "2.0.0")]
    [InlineData("<=2.0.0", "1.9999.9999")]
    [InlineData("<=2.0.0", "0.2.9")]
    [InlineData("<2.0.0", "1.9999.9999")]
    [InlineData("<2.0.0", "0.2.9")]
    [InlineData(">= 1.0.0", "1.0.0")]
    [InlineData("<=  2.0.0", "2.0.0")]
    [InlineData("0.1.20 || 1.2.4", "1.2.4")]
    [InlineData(">=0.2.3 || <0.0.1", "0.0.0")]
    [InlineData(">=0.2.3 || <0.0.1", "0.2.3")]
    [InlineData(">=0.2.3 || <0.0.1", "0.2.4")]
    [InlineData("||", "1.3.4")]
    [InlineData("2.x.x", "2.1.3")]
    [InlineData("1.2.x", "1.2.3")]
    [InlineData("1.2.x || 2.x", "2.1.3")]
    [InlineData("1.2.x || 2.x", "1.2.3")]
    [InlineData("x", "1.2.3")]
    [InlineData("2.*.*", "2.1.3")]
    [InlineData("1.2.*", "1.2.3")]
    [InlineData("1.2.* || 2.*", "2.1.3")]
    [InlineData("2", "2.1.2")]
    [InlineData("2.3", "2.3.1")]
    [InlineData("~0.0.1", "0.0.1")]
    [InlineData("~0.0.1", "0.0.2")]
    [InlineData("~x", "0.0.9")]
    [InlineData("~2", "2.0.9")]
    [InlineData("~2.4", "2.4.0")]
    [InlineData("~2.4", "2.4.5")]
    [InlineData("~>3.2.1", "3.2.2")]
    [InlineData("~1", "1.2.3")]
    [InlineData("~>1", "1.2.3")]
    [InlineData("~> 1", "1.2.3")]
    [InlineData("~1.0", "1.0.2")]
    [InlineData("~ 1.0", "1.0.2")]
    [InlineData("~ 1.0.3", "1.0.12")]
    [InlineData(">=1", "1.0.0")]
    [InlineData(">= 1", "1.0.0")]
    [InlineData("<1.2", "1.1.1")]
    [InlineData("< 1.2", "1.1.1")]
    [InlineData("~v0.5.4-pre", "0.5.5")]
    [InlineData("~v0.5.4-pre", "0.5.4")]
    [InlineData("=0.7.x", "0.7.2")]
    [InlineData("<=0.7.x", "0.7.2")]
    [InlineData(">=0.7.x", "0.7.2")]
    [InlineData("<=0.7.x", "0.6.2")]
    [InlineData("~1.2.1 >=1.2.3", "1.2.3")]
    [InlineData("~1.2.1 =1.2.3", "1.2.3")]
    [InlineData("~1.2.1 1.2.3", "1.2.3")]
    [InlineData("~1.2.1 >=1.2.3 1.2.3", "1.2.3")]
    [InlineData(">=1.2.1 1.2.3", "1.2.3")]
    [InlineData("1.2.3 >=1.2.1", "1.2.3")]
    [InlineData(">=1.2.3 >=1.2.1", "1.2.3")]
    [InlineData(">=1.2", "1.2.8")]
    [InlineData("^1.2.3", "1.8.1")]
    [InlineData("^0.1.2", "0.1.2")]
    [InlineData("^0.1", "0.1.2")]
    [InlineData("^0.0.1", "0.0.1")]
    [InlineData("^1.2", "1.4.2")]
    [InlineData("^1.2 ^1", "1.4.2")]
    [InlineData("^1.2.3-alpha", "1.2.3-pre")]
    [InlineData("^1.2.0-alpha", "1.2.0-pre")]
    [InlineData("^0.0.1-alpha", "0.0.1-beta")]
    [InlineData("^0.0.1-alpha", "0.0.1")]
    [InlineData("^0.1.1-alpha", "0.1.1-beta")]
    [InlineData("^0", "0.9.9")]
    [InlineData("^0.x", "0.0.1")]
    [InlineData("^x", "1.2.3")]
    [InlineData("x - 1.0.0", "0.9.7")]
    [InlineData("x - 1.x", "0.9.7")]
    [InlineData("1.0.0 - x", "1.9.7")]
    [InlineData("1.x - x", "1.9.7")]
    [InlineData("<=7.x", "7.9.9")]
    [InlineData(">=1.0.0-beta <1.0.0", "1.0.0-beta.2")]
    public void RangesHoldTheseVersions(string range, string version) =>
        NpmRange.Parse(range)!.Contains(V(version)).Should().BeTrue();

    [Theory]
    [InlineData("1.0.0 - 2.0.0", "2.2.3")]
    [InlineData("1.2.3+asdf - 2.4.3+asdf", "1.2.3-pre.2")]
    [InlineData("1.2.3+asdf - 2.4.3+asdf", "2.4.3-alpha")]
    [InlineData("^1.2.3+build", "2.0.0")]
    [InlineData("^1.2.3+build", "1.2.0")]
    [InlineData("^1.2.3", "1.2.3-pre")]
    [InlineData("^1.2", "1.2.0-pre")]
    [InlineData(">1.2", "1.3.0-beta")]
    [InlineData("<=1.2.3", "1.2.3-beta")]
    [InlineData("^1.2.3", "1.2.3-beta")]
    [InlineData("=0.7.x", "0.7.0-asdf")]
    [InlineData(">=0.7.x", "0.7.0-asdf")]
    [InlineData("<=0.7.x", "0.7.0-asdf")]
    [InlineData("1.0.0", "1.0.1")]
    [InlineData(">=1.0.0", "0.0.0")]
    [InlineData(">=1.0.0", "0.0.1")]
    [InlineData(">=1.0.0", "0.1.0")]
    [InlineData(">1.0.0", "0.0.1")]
    [InlineData(">1.0.0", "0.1.0")]
    [InlineData("<=2.0.0", "3.0.0")]
    [InlineData("<=2.0.0", "2.9999.9999")]
    [InlineData("<=2.0.0", "2.2.9")]
    [InlineData("<2.0.0", "2.9999.9999")]
    [InlineData("<2.0.0", "2.2.9")]
    [InlineData("0.1.20 || 1.2.4", "1.2.3")]
    [InlineData(">=0.2.3 || <0.0.1", "0.0.3")]
    [InlineData(">=0.2.3 || <0.0.1", "0.2.2")]
    [InlineData("2.x.x", "1.1.3")]
    [InlineData("2.x.x", "3.1.3")]
    [InlineData("1.2.x", "1.3.3")]
    [InlineData("1.2.x || 2.x", "3.1.3")]
    [InlineData("1.2.x || 2.x", "1.1.3")]
    [InlineData("2.*.*", "1.1.3")]
    [InlineData("2.*.*", "3.1.3")]
    [InlineData("1.2.*", "1.3.3")]
    [InlineData("1.2.* || 2.*", "3.1.3")]
    [InlineData("1.2.* || 2.*", "1.1.3")]
    [InlineData("2", "1.1.2")]
    [InlineData("2.3", "2.4.1")]
    [InlineData("~0.0.1", "0.1.0-alpha")]
    [InlineData("~0.0.1", "0.1.0")]
    [InlineData("~2.4", "2.5.0")]
    [InlineData("~2.4", "2.3.9")]
    [InlineData("~>3.2.1", "3.3.2")]
    [InlineData("~>3.2.1", "3.2.0")]
    [InlineData("~1", "0.2.3")]
    [InlineData("~>1", "2.2.3")]
    [InlineData("~1.0", "1.1.0")]
    [InlineData("<1", "1.0.0")]
    [InlineData(">=1.2", "1.1.1")]
    [InlineData("~v0.5.4-beta", "0.5.4-alpha")]
    [InlineData("=0.7.x", "0.8.2")]
    [InlineData(">=0.7.x", "0.6.2")]
    [InlineData("<0.7.x", "0.7.2")]
    [InlineData("<1.2.3", "1.2.3-beta")]
    [InlineData("=1.2.3", "1.2.3-beta")]
    [InlineData(">1.2", "1.2.8")]
    [InlineData("^0.0.1", "0.0.2-alpha")]
    [InlineData("^0.0.1", "0.0.2")]
    [InlineData("^1.2.3", "2.0.0-alpha")]
    [InlineData("^1.2.3", "1.2.2")]
    [InlineData("^1.2", "1.1.9")]
    [InlineData("^0", "1.0.0")]
    [InlineData("^0.1", "0.2.0")]
    [InlineData("^0.0.x", "0.1.0")]
    [InlineData("*", "1.2.3-foo")]
    [InlineData("^1.0.0-0", "1.0.1-rc1")]
    [InlineData("1 - 2", "2.0.0-pre")]
    [InlineData("1.0 - 2", "1.0.0-pre")]
    [InlineData("1.1.x", "1.0.0-a")]
    [InlineData("1.1.x", "1.1.0-a")]
    [InlineData("1.1.x", "1.2.0-a")]
    [InlineData("1.x", "1.0.0-a")]
    [InlineData("1.x", "1.1.0-a")]
    [InlineData("1.x", "1.2.0-a")]
    [InlineData(">=1.0.0 <1.1.0", "1.1.0")]
    [InlineData(">=1.0.0 <1.1.0", "1.1.0-pre")]
    [InlineData(">=1.0.0 <1.1.0-pre", "1.1.0-pre")]
    [InlineData(">X", "1.0.0")]
    [InlineData("<X", "0.0.0")]
    public void RangesDoNotHoldTheseVersions(string range, string version) =>
        NpmRange.Parse(range)!.Contains(V(version)).Should().BeFalse();

    [Theory]
    [InlineData("2.x", "2.0.0-pre.0")]
    [InlineData("2.x", "2.1.0-pre.0")]
    [InlineData("1.1.x", "1.1.0-a")]
    [InlineData("1.1.x", "1.1.1-a")]
    [InlineData("*", "1.0.0-rc1")]
    [InlineData("^1.0.0-0", "1.0.1-rc1")]
    [InlineData("^1.0.0-rc2", "1.0.1-rc1")]
    [InlineData("^1.0.0", "1.0.1-rc1")]
    [InlineData("^1.0.0", "1.1.0-rc1")]
    [InlineData("1 - 2", "2.0.0-pre")]
    [InlineData("1 - 2", "1.0.0-pre")]
    [InlineData("1.0 - 2", "1.0.0-pre")]
    [InlineData("=0.7.x", "0.7.0-asdf")]
    [InlineData(">=0.7.x", "0.7.0-asdf")]
    [InlineData("<=0.7.x", "0.7.0-asdf")]
    [InlineData(">=1.0.0 <=1.1.0", "1.1.0-pre")]
    public void IncludingPreReleasesHoldsThem(string range, string version) =>
        NpmRange.Parse(range, includePrerelease: true)!.Contains(V(version)).Should().BeTrue();

    [Theory]
    [InlineData("^1.0.0", "2.0.0-rc1")]
    [InlineData("^1.2.3-rc2", "2.0.0")]
    [InlineData("1 - 2", "3.0.0-pre")]
    [InlineData("1.1.x", "1.2.0-a")]
    [InlineData("1.1.x", "1.0.0-a")]
    [InlineData("1.x", "0.0.0-a")]
    [InlineData("1.x", "2.0.0-a")]
    [InlineData("<1.2.3", "1.2.3")]
    public void IncludingPreReleasesStillKeepsTheBounds(string range, string version) =>
        NpmRange.Parse(range, includePrerelease: true)!.Contains(V(version)).Should().BeFalse();

    [Fact]
    public void AVersionOfAnotherEcosystemIsInNoNpmRange() =>
        NpmRange.Parse("*")!.Contains(NuGetVersion.Parse("1.0.0")!).Should().BeFalse();

    [Fact]
    public void TheHighestVersionInARangeIsFound()
    {
        var published = new[] { "1.2.3", "1.4.0", "1.5.0-beta", "2.0.0" }.Select(text => V(text));

        NpmRange.Parse("^1.2.0")!.MaxSatisfying(published)!.Text.Should().Be("1.4.0");
        NpmRange.Parse("^3")!.MaxSatisfying(published).Should().BeNull();
    }

    [Theory]
    [InlineData("<1.2.3", "1.2.3")]
    [InlineData(">=1.0.0 <1.4.2", "1.4.2")]
    [InlineData("^1.2.3", "2.0.0")]
    [InlineData("~1.2.3", "1.3.0")]
    [InlineData("<2.0.0-beta.1", "2.0.0-beta.1")]
    [InlineData("<=1.2.3", null)]
    [InlineData(">=1.0.0", null)]
    [InlineData("<1.0.0 || >=2.0.0 <2.1.0", null)]
    [InlineData("*", null)]
    public void TheExclusiveUpperBoundIsTheFirstVersionAboveTheRange(string range, string? expected) =>
        NpmRange.Advisory(range)!.ExclusiveMax?.Text.Should().Be(expected);

    [Theory]
    [InlineData("<1.2.3", "1.2.3-beta")]
    [InlineData(">=1.0.0 <1.4.2", "1.4.2-rc.1")]
    [InlineData(">= 1.0.0 < 1.4.2", "1.4.2-rc.1")]
    [InlineData("<=1.4.2", "1.4.2-rc.1")]
    [InlineData("*", "3.0.0-next.1")]
    [InlineData(">=1.0.0-beta.1 <1.0.0", "1.0.0-rc.1")]
    [InlineData("<01.4.2", "1.4.1")]
    public void AnAdvisoryRangeHoldsPreReleases(string range, string version)
    {
        NpmRange.Advisory(range)!.Contains(V(version)).Should().BeTrue();
        PackageEcosystem.Npm.AdvisoryRange(range)!.Contains(V(version)).Should().BeTrue();
    }

    [Fact]
    public void AnAdvisoryDoesNotHoldAPreReleaseOutsideItsBounds() =>
        NpmRange.Advisory("<1.2.3")!.Contains(V("1.2.4-beta")).Should().BeFalse();

    [Fact]
    public void TheFixedVersionIsTheLowestStablePublishedVersionOutsideTheRange()
    {
        var found = PackageCheck.Vulnerable(
            V("1.4.0"),
            [new(2, "https://github.com/advisories/GHSA-aaaa", ">=1.0.0 <1.4.2")],
            ["1.3.0", "1.4.0", "1.4.1", "1.4.2-rc.1", "1.4.2", "1.5.0", "2.0.0"]
        );

        found.Should().ContainSingle();
        found[0]
            .Should()
            .Be(new PackageVulnerability("high", "https://github.com/advisories/GHSA-aaaa", ">=1.0.0 <1.4.2", "1.4.2"));
    }

    [Fact]
    public void APreReleaseInUseMayBeFixedByALaterPreRelease()
    {
        var found = PackageCheck.Vulnerable(
            V("1.4.2-beta.1"),
            [new(1, "https://github.com/advisories/GHSA-bbbb", "<=1.4.2-beta.3")],
            ["1.4.2-beta.1", "1.4.2-beta.2", "1.4.2-beta.4", "1.4.2"]
        );

        found.Single().Fixed.Should().Be("1.4.2-beta.4");
        found.Single().Severity.Should().Be("moderate");
    }

    [Fact]
    public void APreReleaseInUseFallsIntoAnAdvisoryOfItsRelease() =>
        PackageCheck
            .Vulnerable(V("1.4.2-rc.1"), [new(3, "https://github.com/advisories/GHSA-cccc", "<1.4.2")], ["1.4.2"])
            .Single()
            .Fixed.Should()
            .Be("1.4.2");

    [Fact]
    public void WithoutAPublishedFixTheUpperBoundIsTheFixedVersionOrNone()
    {
        var advisories = new PackageAdvisory[]
        {
            new(2, "https://github.com/advisories/GHSA-dddd", "<2.0.0"),
            new(3, "https://github.com/advisories/GHSA-eeee", ">=0.0.0"),
            new(0, "https://github.com/advisories/GHSA-ffff", "<1.0.0 || >=1.0.5 <1.1.0"),
        };

        var found = PackageCheck.Vulnerable(V("1.0.7"), advisories, ["1.0.7", "1.0.8"]);

        found.Select(v => (v.Link[^4..], v.Fixed)).Should().Equal(("eeee", null), ("dddd", "2.0.0"), ("ffff", null));
    }

    [Fact]
    public void ASecondSetOfTheRangeMayHoldTheNextVersionToo()
    {
        var found = PackageCheck.Vulnerable(
            V("2.0.5"),
            [new(2, "https://github.com/advisories/GHSA-gggg", "<=1.2.3 || >=2.0.0 <2.1.4")],
            ["1.2.4", "2.0.5", "2.0.9", "2.1.4", "2.2.0"]
        );

        found.Single().Fixed.Should().Be("2.1.4");
    }

    [Fact]
    public void AVersionOutsideEveryAdvisoryIsNotVulnerable() =>
        PackageCheck
            .Vulnerable(V("1.4.2"), [new(2, "https://github.com/advisories/GHSA-aaaa", "<1.4.2")], ["1.4.2"])
            .Should()
            .BeEmpty();

    [Fact]
    public void AnUnreadableAdvisoryRangeIsSkipped() =>
        PackageCheck
            .Vulnerable(V("1.0.0"), [new(2, "https://github.com/advisories/GHSA-aaaa", "latest")], ["1.0.0"])
            .Should()
            .BeEmpty();

    [Fact]
    public void ANewerStableNpmVersionIgnoresPreReleasesAndOtherText()
    {
        string[] published = ["1.0.0", "1.1.0", "2.0.0-beta.1", "not-a-version", "1.10.0"];

        PackageCheck.NewerStable(V("1.0.0"), published)!.Text.Should().Be("1.10.0");
        PackageCheck.NewerStable(V("1.10.0"), published).Should().BeNull();
        PackageCheck.NewerStable(V("2.0.0-beta.1"), [.. published, "2.0.0"])!.Text.Should().Be("2.0.0");
    }
}
