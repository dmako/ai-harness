using AwesomeAssertions;
using Harness.Infrastructure.Projects;
using Xunit;

namespace Harness.Unit.Projects;

public sealed class SharedResultsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequestsThatComeTogetherMakeItOnceAndALaterOneFindsIt()
    {
        var results = new SharedResults<string>(4, 100, _ => 1);
        var gate = new TaskCompletionSource();
        var made = 0;
        async Task<string> Make(CancellationToken stop)
        {
            Interlocked.Increment(ref made);
            await gate.Task.WaitAsync(stop);
            return "a";
        }

        Task<string>[] together = [.. Enumerable.Range(0, 8).Select(_ => results.GetAsync("n", "k", Make, Token))];
        gate.SetResult();

        (await Task.WhenAll(together)).Should().OnlyContain(one => one == "a");
        await results.GetAsync("n", "k", Make, Token);
        made.Should().Be(1);
        await results.GetAsync("n", "other", Make, Token);
        made.Should().Be(2, "it was made from another state");
        results.Count.Should().Be(1);
    }

    [Fact]
    public async Task TheWorkEndsOnlyWhenNobodyWaitsForItAnyMore()
    {
        var results = new SharedResults<string>(4, 100, _ => 1);
        var stopped = new TaskCompletionSource();
        async Task<string> Make(CancellationToken stop)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, stop);
            }
            finally
            {
                stopped.SetResult();
            }

            return "never";
        }

        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var one = results.GetAsync("n", "k", Make, first.Token);
        var two = results.GetAsync("n", "k", Make, second.Token);

        await first.CancelAsync();
        await FluentActions.Awaiting(() => one).Should().ThrowAsync<OperationCanceledException>();
        stopped.Task.IsCompleted.Should().BeFalse("the other request still waits");
        await second.CancelAsync();
        await FluentActions.Awaiting(() => two).Should().ThrowAsync<OperationCanceledException>();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        results.Count.Should().Be(0);
        (await results.GetAsync("n", "k", _ => Task.FromResult("fresh"), Token)).Should().Be("fresh");
    }

    [Fact]
    public async Task AFailureIsNotKept()
    {
        var results = new SharedResults<string>(4, 100, _ => 1);
        await FluentActions
            .Awaiting(() => results.GetAsync("n", "k", _ => throw new ArgumentException("no"), Token))
            .Should()
            .ThrowAsync<ArgumentException>();
        (await results.GetAsync("n", "k", _ => Task.FromResult("good"), Token)).Should().Be("good");
    }

    [Fact]
    public async Task ItIsBoundedByNumberAndByWhatTheyTake()
    {
        var results = new SharedResults<string>(3, 100, text => text.Length);
        foreach (var name in new[] { "a", "b", "c", "d" })
        {
            await results.GetAsync(name, "k", _ => Task.FromResult(name), Token);
        }

        results.Count.Should().Be(3);
        var made = false;
        await results.GetAsync(
            "d",
            "k",
            _ =>
            {
                made = true;
                return Task.FromResult("");
            },
            Token
        );
        made.Should().BeFalse("the oldest one went");
        await results.GetAsync("large", "k", _ => Task.FromResult(new string('x', 500)), Token);
        results.Count.Should().Be(1, "one that is too large alone still answers its next request");
    }
}
