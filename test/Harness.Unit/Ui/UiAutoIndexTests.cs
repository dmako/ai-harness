using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Providers;
using Harness.Infrastructure.Projects;
using Harness.Unit.Updates;
using Xunit;

namespace Harness.Unit.Ui;

/// <summary>codebase-memory's auto_index in harness ui: one read per command, shared by the projects (TASK-0294).</summary>
public sealed class UiAutoIndexTests
{
    private static readonly ProviderConfiguration Provider = new() { Type = "mcp", Command = "memory" };
    private static readonly ProviderConfiguration Other = new() { Type = "mcp", Command = "other-memory" };
    private readonly FakeTime _time = new(new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero));
    private readonly List<(string Command, TaskCompletionSource<AutoIndexState> Answer)> _reads = [];
    private readonly UiAutoIndex _settings;

    public UiAutoIndexTests() =>
        _settings = new(
            (provider, _) =>
            {
                TaskCompletionSource<AutoIndexState> answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (_reads)
                {
                    _reads.Add((provider.Command, answer));
                }

                return answer.Task;
            },
            _time
        );

    [Fact]
    public async Task ProjectsShareOneReadPerCommandAndAreToldWhenItWarns()
    {
        _settings.Known(Provider, "a").Should().Be(AutoIndexState.Unknown);
        _settings.Known(Provider, "b").Should().Be(AutoIndexState.Unknown);
        _settings.Known(Other, "c").Should().Be(AutoIndexState.Unknown);
        await ReadsAsync(2);
        _reads.Select(r => r.Command).Should().BeEquivalentTo("memory", "other-memory");

        await AnswerAsync("memory", AutoIndexState.Off, Provider);
        await AnswerAsync("other-memory", AutoIndexState.On, Other);

        _settings.Known(Provider, "a").Should().Be(AutoIndexState.Off);
        _settings.Known(Other, "c").Should().Be(AutoIndexState.On);
        _settings.Version.Should().Be(1);
        _settings.Drain().Should().BeEquivalentTo("a", "b");
        _settings.Drain().Should().BeEmpty();
        _reads.Should().HaveCount(2);
    }

    [Fact]
    public async Task ASettingIsReadAgainBehindTheAnswerOnceItIsOldAndToldOnlyWhenItChanged()
    {
        _settings.Known(Provider, "a");
        await ReadsAsync(1);
        await AnswerAsync("memory", AutoIndexState.Off, Provider);
        _settings.Drain().Should().Equal("a");

        _time.Now += UiAutoIndex.Lifetime;
        _settings.Known(Provider, "a").Should().Be(AutoIndexState.Off, "the last answer stands meanwhile");
        await ReadsAsync(2);
        await AnswerAsync("memory", AutoIndexState.Off, Provider);
        _settings.Drain().Should().BeEmpty("nothing changed: a page that reloads would start another round");

        _time.Now += UiAutoIndex.Lifetime;
        _settings.Known(Provider, "a");
        await ReadsAsync(3);
        await AnswerAsync("memory", AutoIndexState.On, Provider);
        _settings.Drain().Should().Equal("a");
        _settings.Known(Provider, "a").Should().Be(AutoIndexState.On);
    }

    [Fact]
    public async Task ACallerThatStopsWaitingLeavesTheReadToTheNext()
    {
        using var closed = new CancellationTokenSource();
        var first = _settings.ReadAsync(Provider, closed.Token);
        await ReadsAsync(1);
        await closed.CancelAsync();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();

        await AnswerAsync("memory", AutoIndexState.On, Provider);

        _reads.Should().ContainSingle();
        _settings.Known(Provider, "a").Should().Be(AutoIndexState.On);
    }

    [Fact]
    public async Task AReadStartedBeforeTheFixDoesNotCountAfterIt()
    {
        var before = _settings.ReadAsync(Provider, Token);
        await ReadsAsync(1);

        _settings.Forget();
        var after = _settings.ReadAsync(Provider, Token);
        await ReadsAsync(2);
        _reads[1].Answer.SetResult(AutoIndexState.On);
        (await after).Should().Be(AutoIndexState.On);
        _reads[0].Answer.SetResult(AutoIndexState.Off);
        (await before).Should().Be(AutoIndexState.Off);

        _settings.Known(Provider, "a").Should().Be(AutoIndexState.On);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private Task ReadsAsync(int count) =>
        UiProjectCatalogTests.UntilAsync(() =>
        {
            lock (_reads)
            {
                return Task.FromResult(_reads.Count == count);
            }
        });

    /// <summary>Answers the command's last read and waits until it is taken: a caller joins it.</summary>
    private async Task AnswerAsync(string command, AutoIndexState state, ProviderConfiguration provider)
    {
        var taken = _settings.ReadAsync(provider, Token);
        _reads.Last(r => r.Command == command).Answer.SetResult(state);
        (await taken).Should().Be(state);
    }
}
