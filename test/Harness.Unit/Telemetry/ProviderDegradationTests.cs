using AwesomeAssertions;
using Harness.Core.Telemetry;
using Xunit;

namespace Harness.Unit.Telemetry;

/// <summary>When a provider's recent calls make it degraded, and when it is ready again (TASK-0267).</summary>
public sealed class ProviderDegradationTests
{
    // newest first; "" is a success, "timeout" a timed out call
    private static ProviderDegradation? Assess(params string[] outcomes) =>
        ProviderDegradation.Assess([
            .. outcomes.Select(
                (outcome, index) =>
                    new ProviderCallSample(
                        $"t{index}",
                        outcome is "" or "timeout" ? null : outcome,
                        outcome is "timeout"
                    )
            ),
        ]);

    [Fact]
    public void FewerThanFiveCallsAreNotJudged() => Assess("x", "x", "x", "x").Should().BeNull();

    [Fact]
    public void HalfOfTheCallsFailingIsNotDegraded() => Assess("x", "", "x", "", "x", "").Should().BeNull();

    [Fact]
    public void MoreThanHalfFailingIsDegradedWithTheMostFrequentErrorItsCountAndLastTime()
    {
        var degraded = Assess("a", "b", "a", "", "a", "b", "");

        degraded.Should().NotBeNull();
        degraded.Calls.Should().Be(7);
        degraded.Failures.Should().Be(5);
        degraded.Error.Should().Be("a");
        degraded.ErrorCount.Should().Be(3);
        degraded.LastAt.Should().Be("t0");
    }

    [Fact]
    public void ATimeoutCountsAsAFailureNamedTimedOut()
    {
        var degraded = Assess("timeout", "timeout", "", "timeout", "x", "");

        degraded!.Error.Should().Be(ProviderDegradation.TimeoutText);
        degraded.ErrorCount.Should().Be(3);
    }

    [Fact]
    public void ItIsReadyAgainWhenTheLatestCallsSucceededWhateverTheWindowHolds() =>
        Assess("", "", "", "x", "x", "x", "x", "x", "x").Should().BeNull();

    [Fact]
    public void TwoLatestSuccessesAreNotYetRecovery() =>
        Assess("", "", "x", "x", "x", "x", "x", "x").Should().NotBeNull();
}
