using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The UI's motion (TASK-0006): Styles/Motion.axaml is on the main view unless the user asked for reduced motion,
/// state changes fade with the shared durations, and a tile that leads somewhere lifts when pointed at.
/// </summary>
public sealed class MotionTests
{
    [Fact]
    public Task TheMotionStylesAreOnUnlessReducedMotionWasAskedFor() => Ui.RunAsync(async () =>
    {
        var (window, _, _) = await Ui.OpenMainAsync(1280, 800, reducedMotion: false);
        var main = window.GetVisualDescendants().OfType<MainView>().Single();
        Motion.IsApplied(main).Should().BeTrue("motion is allowed when the host does not know the user's preference");
        FirstButtonPresenter(main).Transitions!.OfType<BrushTransition>().Should().Contain(b => b.Property == ContentPresenter.BackgroundProperty);
        window.Close();

        var (reduced, _, _) = await Ui.OpenMainAsync(1280, 800, reducedMotion: true);
        var still = reduced.GetVisualDescendants().OfType<MainView>().Single();
        Motion.IsApplied(still).Should().BeFalse("reduced motion leaves every transition out");
        (FirstButtonPresenter(still).Transitions ?? []).Should().BeEmpty();
        reduced.Close();
    });

    [Fact]
    public Task StateChangesFadeWithTheSharedDurations() => Ui.RunAsync(() =>
    {
        var host = new Border { Child = new Button { Content = "Fade" } };
        Motion.Apply(host, true);
        var window = Ui.Show(host, 400, 200);
        var presenter = FirstButtonPresenter(host);
        var background = presenter.Transitions!.OfType<BrushTransition>().Single(t => t.Property == ContentPresenter.BackgroundProperty);
        background.Duration.Should().Be(
            (TimeSpan)Application.Current!.FindResource("MotionQuick")!,
            "the fill fades in the shared quick duration (style.css: 0.12 s)"
        );
        presenter.Transitions!.OfType<BrushTransition>().Single(t => t.Property == ContentPresenter.BorderBrushProperty)
            .Duration.Should().Be(TimeSpan.FromSeconds(0.15));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task ATileThatLeadsSomewhereLiftsWhenPointedAt() => Ui.RunAsync(async () =>
    {
        var tile = new Button { Classes = { "tilelink" }, Content = "3 waiting", Width = 160, Height = 80 };
        var host = new Border { Padding = new Thickness(40), Child = tile };
        Motion.Apply(host, true);
        var window = Ui.Show(host, 400, 200);
        tile.RenderTransform?.Value.M32.Should().Be(0);

        window.MouseMove(new Point(120, 80), RawInputModifiers.None);
        await Ui.UntilAsync(() => tile.RenderTransform?.Value.M32 is <= -0.99);
        // the raised shadow comes with the lift, fading in
        await Ui.UntilAsync(() => FirstButtonPresenter(host).BoxShadow.Count > 0);

        window.MouseMove(new Point(390, 190), RawInputModifiers.None);
        await Ui.UntilAsync(() => tile.RenderTransform?.Value.M32 is null or >= -0.01);
        window.Close();
    });

    [Fact]
    public Task WithoutMotionTheTileStillLifts() => Ui.RunAsync(async () =>
    {
        // the lift is a state (Overview.axaml), not motion: reduced motion keeps it, only without the rise
        var tile = new Button { Classes = { "tilelink" }, Content = "3 waiting", Width = 160, Height = 80 };
        var host = new Border { Padding = new Thickness(40), Child = tile };
        var window = Ui.Show(host, 400, 200);
        Motion.IsOn(tile).Should().BeFalse();
        window.MouseMove(new Point(120, 80), RawInputModifiers.None);
        await Ui.UntilAsync(() => tile.RenderTransform?.Value.M32 is <= -0.99);
        FirstButtonPresenter(host).BoxShadow.Count.Should().BeGreaterThan(0);
        window.Close();
    });

    [Fact]
    public Task FoldChevronsTurnInsteadOfJumping() => Ui.RunAsync(() =>
    {
        var fold = new Expander { Header = "Details", Content = new TextBlock { Text = "Inside" } };
        var twist = new Icon { Kind = "chevron", Classes = { "twist", "closed" } };
        var host = new StackPanel { Children = { fold, twist } };
        Motion.Apply(host, true);
        var window = Ui.Show(host, 400, 300);

        // Fluent's Expander chevron (style.css summary::after's 0.15 s turn) and the sidebar's workspace twist
        var chevron = fold.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "ExpandCollapseChevron");
        chevron.Transitions.Should().ContainSingle(t => t is TransformOperationsTransition);
        twist.Transitions.Should().ContainSingle(t => t is TransformOperationsTransition);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task ActionsShownOnlyWhenPointedAtFadeIn() => Ui.RunAsync(() =>
    {
        var remove = new Button { Classes = { "icon", "hover-remove" }, Content = "x" };
        var actions = new WrapPanel { Classes = { "memacts" }, Children = { new Button { Content = "History" } } };
        var host = new StackPanel { Children = { remove, actions } };
        Motion.Apply(host, true);
        var window = Ui.Show(host, 400, 200);

        // style.css .rowdel, .mcdel and .memacts: 0.12 s opacity
        foreach (var faded in new Control[] { remove, actions })
        {
            faded.Transitions!.OfType<DoubleTransition>().Should().ContainSingle(t => t.Property == Visual.OpacityProperty)
                .Which.Duration.Should().Be(TimeSpan.FromSeconds(0.12));
        }
        window.Close();
        return Task.CompletedTask;
    });

    private static ContentPresenter FirstButtonPresenter(Visual root) =>
        root.GetVisualDescendants().OfType<Button>().First()
            .GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
}
