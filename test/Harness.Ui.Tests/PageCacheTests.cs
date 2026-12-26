using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Pages and views shown a moment ago are kept built for a quick return (TASK-0018): going back shows the same controls
/// instead of building them again, only a few are kept, and a hidden page holds its live reloads until it is shown.
/// </summary>
public sealed class PageCacheTests
{
    private const string Board = $"#/p/{Fixtures.ProjectId}/board";
    private const string Health = $"#/p/{Fixtures.ProjectId}/health";

    [Fact]
    public Task GoingBackToAViewShowsTheSameControls() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: Board);
            await Ui.UntilAsync(() => model.Board is { Loading: false });
            Ui.Settle();
            var boardModel = model.Board!;
            var boardView = window.GetVisualDescendants().OfType<BoardView>().Single();
            var body = Body(window);
            var builds = body.Builds;

            model.Navigate(Health);
            await Ui.UntilAsync(() => model.Page is ProjectPage { Body: HealthViewModel });
            Ui.Settle();
            boardView.IsEffectivelyVisible.Should().BeFalse("kept, hidden");

            model.Navigate(Board);
            Ui.Settle();
            model.Board.Should().BeSameAs(boardModel);
            window
                .GetVisualDescendants()
                .OfType<BoardView>()
                .Should()
                .ContainSingle()
                .Which.Should()
                .BeSameAs(boardView);
            boardView.IsEffectivelyVisible.Should().BeTrue();
            body.Builds.Should().Be(builds + 1, "only Health was built");
            window.Close();
        });

    [Fact]
    public Task GoingBackToAPageShowsTheSameControls() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: Board);
            await Ui.UntilAsync(() => model.Board is { Loading: false });
            Ui.Settle();
            var project = model.Page;
            var boardView = window.GetVisualDescendants().OfType<BoardView>().Single();

            model.Navigate("#/machine");
            await Ui.UntilAsync(() => model.Page is MachinePage);
            Ui.Settle();
            model.Navigate(Board);
            Ui.Settle();
            model.Page.Should().BeSameAs(project);
            window.GetVisualDescendants().OfType<BoardView>().Single().Should().BeSameAs(boardView);
            window.Close();
        });

    [Fact]
    public Task OnlyAFewPagesAreKeptAndTheOldestIsDisposed() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine");
            Ui.Settle();
            var machine = (MachinePage)model.Page!;
            foreach (var address in new[] { "#/search", "#/knowledge", "#/docs/guide", "#/" })
            {
                model.Navigate(address);
                Ui.Settle();
            }

            model.KeptPages.Should().HaveCount(MainViewModel.KeptPageCount).And.NotContain(machine);
            window.GetVisualDescendants().OfType<MachineView>().Should().BeEmpty("its controls went with it");
            Page(window).Children.Should().HaveCount(MainViewModel.KeptPageCount);

            model.Navigate("#/machine");
            Ui.Settle();
            model.Page.Should().NotBeSameAs(machine, "built anew");
            window.Close();
        });

    [Fact]
    public Task AHiddenViewHoldsLiveReloadsAndCatchesUpOnceShown() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await Ui.OpenMainAsync(1280, 800, address: Board, fastLive: true);
            await Ui.UntilAsync(() => model.Board is { Loading: false });
            Ui.Settle();
            var board = model.Board!;
            model.Navigate(Health);
            await Ui.UntilAsync(() => model.Page is ProjectPage { Body: HealthViewModel });
            Ui.Settle();
            board.Held.Should().BeTrue();

            var path = $"/api/projects/{Fixtures.ProjectId}/board";
            var loads = api.Gets.Count(g => g == path);
            var reloads = model.LiveReloads;
            api.Change(
                $$$"""{"projects":["{{{Fixtures.ProjectId}}}"],"kinds":{"{{{Fixtures.ProjectId}}}":["tasks"]}}"""
            );
            await Ui.UntilAsync(() => model.LiveReloads > reloads);
            await Task.Delay(100);
            api.Gets.Count(g => g == path).Should().Be(loads, "a hidden Board does not reload");

            model.Navigate(Board);
            await Ui.UntilAsync(() => api.Gets.Count(g => g == path) == loads + 1);
            board.Held.Should().BeFalse();

            // nothing missed: shown again without a reload
            model.Navigate(Health);
            Ui.Settle();
            model.Navigate(Board);
            await Task.Delay(200);
            Ui.Settle();
            api.Gets.Count(g => g == path).Should().Be(loads + 1);
            window.Close();
        });

    [Fact]
    public Task WhatPausesWhileHiddenResumesWhenShownAgain() =>
        Ui.RunAsync(async () =>
        {
            var first = new Pausing();
            var kept = new System.Collections.ObjectModel.ObservableCollection<object> { first, "other" };
            var host = new KeptContent { Kept = kept, Content = first };
            var window = Ui.Show(host, 400, 200);
            host.Content = "other";
            Ui.Settle();
            first.IsVisible.Should().BeFalse();
            first.Resumed.Should().Be(0);

            host.Content = first;
            await Ui.UntilAsync(() => first.Resumed == 1);
            first.IsVisible.Should().BeTrue();

            // no longer kept: dropped once hidden
            kept.Remove(first);
            host.Content = "other";
            Ui.Settle();
            host.Children.Should().ContainSingle().Which.Should().BeOfType<TextBlock>();
            window.Close();
        });

    private sealed class Pausing : Border, IPausedWhileHidden
    {
        public int Resumed { get; private set; }

        public void Resume() => Resumed++;
    }

    private static KeptContent Page(Window window) =>
        window.GetVisualDescendants().OfType<MainView>().Single().FindControl<KeptContent>("Page")!;

    private static KeptContent Body(Window window) =>
        window
            .GetVisualDescendants()
            .OfType<ProjectPageView>()
            .Single(v => v.IsEffectivelyVisible)
            .FindControl<KeptContent>("Body")!;
}
