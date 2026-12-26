using System.Collections.Specialized;
using System.Text.Json;
using Avalonia.Threading;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A large Board is built progressively (TASK-0020): each column's first cards at once, the rest in batches between
/// frames, with every column's count right from the start; a reload while batches are still coming plans the rest anew.
/// </summary>
public sealed class BoardBatchTests
{
    [Fact]
    public Task TheFirstCardsComeAtOnceAndTheRestInBatches() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            using var board = new BoardViewModel(services, Fixtures.ProjectId, id => id);
            var answer = JsonSerializer.Deserialize(Fixtures.Board(moreDone: 40), UiJsonContext.Default.BoardResponse)!;
            board.Apply(answer);
            var done = board.Columns.Single(c => c.Status == "done");
            var steps = new List<int>();
            ((INotifyCollectionChanged)done.Tasks).CollectionChanged += (_, e) => steps.Add(e.NewItems?.Count ?? 0);

            done.Tasks.Should().HaveCount(BoardViewModel.FirstCards, "only the first cards are built at once");
            done.Count.Should()
                .Be(
                    answer.Columns.Single(c => c.Status == "done").Tasks.Count,
                    "the column's count, not what is built so far"
                );
            board
                .Columns.Where(c => c.Status != "done")
                .Should()
                .OnlyContain(c => c.Tasks.Count == Math.Min(c.Count, BoardViewModel.FirstCards));
            board.Pending.Should().Be(done.Count - BoardViewModel.FirstCards);

            // the dispatcher runs between batches: a frame's work is not held up until the Board is done
            var pendingWhenRun = -1;
            Dispatcher.UIThread.Post(() => pendingWhenRun = board.Pending, DispatcherPriority.Input);
            await Ui.UntilAsync(() => pendingWhenRun >= 0);
            pendingWhenRun.Should().BeGreaterThan(0);

            await Ui.UntilAsync(() => board.Pending == 0);
            done.Tasks.Should().HaveCount(done.Count);
            done.Tasks.Select(t => t.Order).Should().BeInAscendingOrder();
            steps
                .Where(n => n > 0)
                .Should()
                .HaveCountGreaterThan(1)
                .And.OnlyContain(n => n <= BoardViewModel.BatchCards);
        });

    [Fact]
    public Task AReloadWhileBatchesAreComingPlansTheRestAnew() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[$"/api/projects/{Fixtures.ProjectId}/board"] = Fixtures.Board(moreDone: 300);
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http);
            using var board = new BoardViewModel(services, Fixtures.ProjectId, id => id);
            await board.LoadAsync();
            board.Pending.Should().BeGreaterThan(0);
            var done = board.Columns.Single(c => c.Status == "done");
            var kept = done.Tasks[0];
            var before = done.Count;

            api.Answers[$"/api/projects/{Fixtures.ProjectId}/board"] = Fixtures.Board(
                title: "Renamed while building",
                moreDone: 30
            );
            await board.RefreshAsync(force: false);
            done.Count.Should().Be(before - 270, "counted from the new answer at once");
            await Ui.UntilAsync(() => board.Pending == 0);

            done.Tasks.Should().HaveCount(done.Count).And.OnlyHaveUniqueItems(t => t.Key);
            done.Tasks.Should().NotContain(t => t.Id == "TASK-1035", "gone in the new answer");
            done.Tasks.Select(t => t.Order).Should().BeInAscendingOrder();
            done.Tasks[0].Should().BeSameAs(kept, "a card already built keeps its controls");
            board
                .Columns.SelectMany(c => c.Tasks)
                .Single(t => t.Id == "TASK-0002")
                .Title.Should()
                .Be("Renamed while building");
        });

    [Fact]
    public Task ASmallBoardIsBuiltAtOnce() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1600, 900);
            model.Board!.Pending.Should().Be(0);
            model.Board.Columns.Should().OnlyContain(c => c.Tasks.Count == c.Count);
            window.Close();
        });
}
