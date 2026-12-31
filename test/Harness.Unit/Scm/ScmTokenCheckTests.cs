using System.Globalization;
using AwesomeAssertions;
using Harness.Scm;
using Xunit;

namespace Harness.Unit.Scm;

public sealed class ScmTokenCheckTests
{
    private static readonly DateTimeOffset Now = At("2027-01-10T15:00:00Z");

    private static DateTimeOffset At(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2027-03-01", "2027-03-01", "expires 2027-03-01 (50 days left)", false)]
    [InlineData("2027-01-25", "2027-01-25", "expires 2027-01-25 (15 days left)", false)]
    [InlineData("2027-01-24", "2027-01-24", "expires 2027-01-24 (14 days left)", true)]
    [InlineData("2027-01-11", "2027-01-11", "expires 2027-01-11 (1 day left)", true)]
    [InlineData("2027-01-10", "2027-01-10", "expired 2027-01-10", true)]
    [InlineData("2027-01-10T16:30:00+01:00", "2027-01-10T15:30:00Z", "expires 2027-01-10 (1 day left)", true)]
    [InlineData("never", "never", "no expiry date", false)]
    public void AnExpiryIsStoredAndDescribedWithItsDaysLeft(string text, string stored, string described, bool warns)
    {
        var expiry = ScmTokenExpiry.Parse(text)!;

        expiry.ToString().Should().Be(stored);
        ScmTokenExpiry.Parse(stored).Should().Be(expiry);
        ScmTokenExpiry.Describe(expiry, Now).Should().Be(described);
        expiry.Warns(Now).Should().Be(warns);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("soon")]
    public void AnUnreadableExpiryIsUnknownNotNever(string? text)
    {
        ScmTokenExpiry.Parse(text).Should().BeNull();
        ScmTokenExpiry.Describe(null, Now).Should().Be("expiry date unknown");
    }

    [Fact]
    public void TheSummaryNamesTheLevelAndWhatIsMissing()
    {
        var full = new ScmTokenAccess(ScmVerdict.Yes, ScmVerdict.Yes, [], []);
        (full.Level, full.Summary)
            .Should()
            .Be(("read_write", "Read and write: works for reading, commenting and creating merge requests."));
        var read = new ScmTokenAccess(ScmVerdict.Yes, ScmVerdict.No, [], ["api"]);
        (read.Level, read.Summary)
            .Should()
            .Be(
                (
                    "read_only",
                    "Read only: works for reading. Cannot comment or create merge requests: `api` is missing."
                )
            );
        var none = new ScmTokenAccess(ScmVerdict.No, ScmVerdict.No, ["read:user", "read:issue"], ["write:issue"]);
        none.Level.Should().Be("none");
        none.Summary.Should()
            .StartWith("Cannot read all that agents need: `read:user` and `read:issue` are missing.")
            .And.EndWith("also needs `write:issue`.");
        var unknown = new ScmTokenAccess(ScmVerdict.Yes, ScmVerdict.NotVerified, [], [], "why");
        (unknown.Level, unknown.Summary).Should().Be((null, "Works for reading. Writing is not verified: why."));
        ScmTokenAccess.NotVerified("why").Summary.Should().Be("Reading and writing are not verified: why.");
    }
}
