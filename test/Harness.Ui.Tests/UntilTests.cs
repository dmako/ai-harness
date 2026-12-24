using AwesomeAssertions;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>The tests' own wait: the tests share one UI thread, so another one can hold it past the time limit.</summary>
public sealed class UntilTests
{
    [Fact]
    public Task AStallPastTheLimitStillLeavesTheViewItsTurns() =>
        Ui.RunAsync(async () =>
        {
            var checks = 0;
            await Ui.UntilAsync(() => ++checks is 3, TimeSpan.Zero);
            checks.Should().Be(3);
        });

    [Fact]
    public Task WhatNeverComesIsGivenUp() =>
        Ui.RunAsync(async () =>
        {
            var wait = () => Ui.UntilAsync(() => false, TimeSpan.Zero);
            await wait.Should().ThrowAsync<TimeoutException>();
        });
}
