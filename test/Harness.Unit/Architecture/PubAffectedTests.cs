using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>OSV advisories of pub packages: ranges and listed versions in pub's version order (TASK-0314).</summary>
public sealed class PubAffectedTests
{
    private static IReadOnlyList<PackageAdvisory> Advisories(string json)
    {
        using var document = JsonDocument.Parse(json);
        return PubRegistry.ParseAdvisories(document.RootElement, "kit");
    }

    private static string One(string affected, string rest = "") =>
        """{"advisories":[{"id":"GHSA-1","affected":[{"package":{"ecosystem":"Pub","name":"kit"},"""
        + affected
        + "}]"
        + rest
        + "}]}";

    private static string Range(string events) => "\"ranges\":[{\"type\":\"ECOSYSTEM\",\"events\":[" + events + "]}]";

    [Theory]
    // introduced 0 is the start; the fix is outside, its pre-releases are not
    [InlineData(
        """{"introduced":"0"},{"fixed":"2.0.0"}""",
        "<2.0.0",
        "0.0.1 1.9.9+3 2.0.0-dev.1",
        "2.0.0 2.0.0+1 3.0.0"
    )]
    // last_affected is inside; a later build of it is not
    [InlineData(
        """{"introduced":"1.0.0","fixed":null},{"introduced":null,"last_affected":"1.4.0"}""",
        ">=1.0.0 <=1.4.0",
        "1.0.0 1.4.0",
        "0.9.0 1.0.0-rc.1 1.4.0+1 1.4.1"
    )]
    // several intervals, out of order
    [InlineData(
        """{"fixed":"3.1.0"},{"introduced":"3.0.0"},{"fixed":"1.2.0"},{"introduced":"1.0.0"}""",
        ">=1.0.0 <1.2.0 || >=3.0.0 <3.1.0",
        "1.1.0 3.0.5",
        "1.2.0 2.0.0 3.1.0"
    )]
    [InlineData("""{"introduced":"1.0.0"}""", ">=1.0.0", "1.0.0 9.0.0", "0.9.0")]
    [InlineData("""{"introduced":"0"}""", "any", "0.0.1-a 9.0.0", "")]
    [InlineData("""{"introduced":"0"},{"limit":"1.0.0"}""", "<1.0.0", "0.9.0", "1.0.0")]
    public void ARangeHoldsWhatItsEventsSay(string events, string text, string inside, string outside)
    {
        var range = PackageEcosystem.Pub.AdvisoryRange(Advisories(One(Range(events))).Single().Versions)!;

        range.Text.Should().Be(text);
        foreach (var version in inside.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            range.Contains(PubVersion.Parse(version)!).Should().BeTrue(version);
        }

        foreach (var version in outside.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            range.Contains(PubVersion.Parse(version)!).Should().BeFalse(version);
        }

        range.Contains(PackageEcosystem.Npm.Parse("1.1.0")!).Should().BeFalse("it is another ecosystem's version");
    }

    [Fact]
    public void ListedVersionsCountBesideTheRangesAndAloneWhenARangeCannotBeRead()
    {
        Advisories(One(Range("""{"introduced":"0"},{"fixed":"1.0.0"}""") + ",\"versions\":[\"0.9.0\",\"1.5.0\",\"x\"]"))
            .Single()
            .Versions.Should()
            .Be("<1.0.0 || 1.5.0");
        Advisories(One(Range("""{"introduced":"0"},{"fixed":"abc"}""") + ",\"versions\":[\"1.5.0\",\"1.2.0\"]"))
            .Single()
            .Versions.Should()
            .Be("1.2.0 || 1.5.0");
        Advisories(One("\"ranges\":[{\"type\":\"GIT\",\"events\":[{\"introduced\":\"0\"}]}]"))
            .Should()
            .BeEmpty("a git range names no version");
    }

    [Fact]
    public void WithdrawnAdvisoriesAndOtherPackagesAreIgnored()
    {
        var range = Range("""{"introduced":"0"}""");
        Advisories(One(range, ",\"withdrawn\":\"2026-01-01T00:00:00Z\"")).Should().BeEmpty();
        Advisories(One(range, ",\"withdrawn\":null")).Should().ContainSingle();
        Advisories(One(range).Replace("\"kit\"", "\"other\"", StringComparison.Ordinal)).Should().BeEmpty();
        Advisories(One(range).Replace("\"Pub\"", "\"npm\"", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("HIGH", "https://github.com/advisories/GHSA-1", "high", "https://github.com/advisories/GHSA-1")]
    [InlineData("MODERATE", "javascript:alert(1)", "moderate", "https://osv.dev/vulnerability/GHSA-1")]
    [InlineData("", "", "unknown", "https://osv.dev/vulnerability/GHSA-1")]
    public void SeverityAndLinkComeFromTheDatabase(string severity, string shown, string name, string link)
    {
        var advisory = Advisories(
                One(
                    Range("""{"introduced":"0"}"""),
                    $$""","database_specific":{"severity":"{{severity}}","pub_display_url":"{{shown}}"}"""
                )
            )
            .Single();

        (advisory.SeverityName, advisory.Link).Should().Be((name, link));
    }

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData(">=1.0.0 >=2.0.0")]
    [InlineData("<2.0.0 >=1.0.0")]
    [InlineData("<1.0.0 ||")]
    public void AnotherTextIsNoRange(string text) => PackageEcosystem.Pub.AdvisoryRange(text).Should().BeNull();
}
