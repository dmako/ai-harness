using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// What a section shows while it loads and when it changes (TASK-0009, app.js mount/put/countUp): the shimmering
/// skeleton, the dim that waits 150 ms, the glow of a reload that changed something, and numbers counting up on a page
/// just opened.
/// </summary>
public sealed class SectionFeedbackTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AFirstLoadShowsTheShapeOfWhatIsComing(bool motion) =>
        Ui.RunAsync(async () =>
        {
            var section = new GatedSection();
            var view = new SectionView
            {
                DataContext = section,
                Body = new TextBlock { Text = "Loaded" },
            };
            var host = new Border { Child = view };
            Motion.Apply(host, motion);
            var window = Ui.Show(host, 600, 300);
            var load = section.LoadAsync();
            Ui.Settle();

            var loading = view.FindControl<StackPanel>("Loading")!;
            loading.IsVisible.Should().BeTrue();
            loading.Classes.Should().Contain("skel");
            loading.Children.OfType<Border>().Should().HaveCount(3, "three lines to come, as .skel had");
            view.GetVisualDescendants().OfType<ProgressBar>().Should().BeEmpty("no spinner any more");
            // still, with or without motion: a pulse repainting the section while it loads slowed a large Board down
            var bar = loading.Children.OfType<Border>().First();
            await Task.Delay(300);
            Ui.Settle();
            bar.Opacity.Should()
                .BeGreaterThan(0.999, motion ? "the skeleton does not pulse" : "reduced motion keeps it still");

            section.Open();
            await load;
            Ui.Settle();
            loading.IsVisible.Should().BeFalse();
            window.Close();
        });

    [Fact]
    public Task AReloadDimsTheContentOnlyOnceItIsSlow() =>
        Ui.RunAsync(async () =>
        {
            var section = new GatedSection();
            section.Open();
            await section.LoadAsync();

            section.Close();
            var started = DateTime.UtcNow;
            var reload = section.RefreshAsync(force: false);
            section.Refreshing.Should().BeTrue();
            section.Dimmed.Should().BeFalse("a quick reload must not flicker");
            await Ui.UntilAsync(() => section.Dimmed);
            (DateTime.UtcNow - started)
                .Should()
                .BeGreaterThanOrEqualTo(SectionViewModel.DimDelay - TimeSpan.FromMilliseconds(20));

            section.Open();
            await reload;
            section.Dimmed.Should().BeFalse();

            // a reload done within the delay never dims
            var quick = section.RefreshAsync(force: false);
            await quick;
            await Task.Delay(SectionViewModel.DimDelay * 2);
            Ui.Settle();
            section.Dimmed.Should().BeFalse();
        });

    [Fact]
    public Task AReloadThatChangedTheSectionGlowsOnceAndAnUnchangedOneDoesNot() =>
        Ui.RunAsync(async () =>
        {
            var text = new TextBlock { Text = "3 open" };
            var section = new GatedSection();
            section.Open();
            var view = new SectionView { DataContext = section, Body = text };
            var host = new Border { Child = view };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 600, 300);
            await section.LoadAsync();
            Ui.Settle();

            section.Loaded = () => text.Text = "3 open";
            await section.RefreshAsync(force: false);
            await Task.Delay(50);
            Ui.Settle();
            view.Flashes.Should().Be(0, "nothing changed");

            section.Loaded = () => text.Text = "4 open";
            await section.RefreshAsync(force: false);
            await Ui.UntilAsync(() => view.Flashes == 1);
            await Ui.UntilAsync(() => view.Classes.Contains("flash"));
            window.Close();
        });

    [Fact]
    public Task AListSectionDoesNotGlowWhenAReloadChangedIt() =>
        Ui.RunAsync(async () =>
        {
            // a Board or a task list: any reload changes some text (an age at least), so only summaries opt in
            var text = new TextBlock { Text = "3 open" };
            var section = new GatedSection { Glows = false };
            section.Open();
            var view = new SectionView { DataContext = section, Body = text };
            var host = new Border { Child = view };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 600, 300);
            await section.LoadAsync();
            section.Loaded = () => text.Text = "4 open";
            await section.RefreshAsync(force: false);
            await Task.Delay(50);
            Ui.Settle();
            view.Flashes.Should().Be(0);
            window.Close();
        });

    [Fact]
    public Task WithoutMotionAChangedSectionDoesNotGlow() =>
        Ui.RunAsync(async () =>
        {
            var text = new TextBlock { Text = "3 open" };
            var section = new GatedSection();
            section.Open();
            var view = new SectionView { DataContext = section, Body = text };
            var window = Ui.Show(new Border { Child = view }, 600, 300);
            await section.LoadAsync();
            section.Loaded = () => text.Text = "4 open";
            await section.RefreshAsync(force: false);
            await Task.Delay(50);
            Ui.Settle();
            view.Flashes.Should().Be(0);
            window.Close();
        });

    [Fact]
    public Task AHeadlineNumberCountsUpOnceWhenShownAndKeepsItsBinding() =>
        Ui.RunAsync(async () =>
        {
            var number = new TextBlock { Text = "1,240 calls in 3 sessions" };
            CountUp.SetEnabled(number, true);
            var host = new Border { Child = number };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 600, 200);

            CountUp.IsCounting(number).Should().BeTrue("a page just opened counts its numbers up (countUp)");
            number.Text.Should().EndWith(" calls in 3 sessions", "the words after the number stay as they are");
            await Ui.UntilAsync(() => !CountUp.IsCounting(number));
            number.Text.Should().Be("1,240 calls in 3 sessions");

            // a later value (a live reload) is shown at once
            number.Text = "1,300 calls in 3 sessions";
            Ui.Settle();
            CountUp.IsCounting(number).Should().BeFalse();
            number.Text.Should().Be("1,300 calls in 3 sessions");
            window.Close();
        });

    [Fact]
    public Task WithoutMotionNumbersDoNotCount() =>
        Ui.RunAsync(() =>
        {
            var number = new TextBlock { Text = "72%" };
            CountUp.SetEnabled(number, true);
            var window = Ui.Show(new Border { Child = number }, 600, 200);
            CountUp.IsCounting(number).Should().BeFalse();
            number.Text.Should().Be("72%");
            window.Close();
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(0.5, 875)]
    [InlineData(1.0, 1000)]
    [InlineData(2.0, 1000)]
    public void TheCountEasesOutLikeCountUp(double progress, long shown) =>
        CountUp.At(1000, progress).Should().Be(shown);

    /// <summary>A section whose load waits until <see cref="Open"/> and then runs <see cref="Loaded"/>.</summary>
    private sealed class GatedSection() : SectionViewModel("Gated")
    {
        /// <summary>Whether this test section is one of the small summaries that glow when a reload changed them.</summary>
        public bool Glows { get; init; } = true;

        public override bool GlowsOnChange => Glows;

        private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action? Loaded { get; set; }

        public void Open() => _gate.TrySetResult();

        public void Close() => _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task LoadCoreAsync(CancellationToken token)
        {
            await _gate.Task;
            Loaded?.Invoke();
        }
    }
}
