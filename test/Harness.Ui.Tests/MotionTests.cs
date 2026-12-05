using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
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

    [Fact]
    public Task AnOpenedPagesSectionsRiseInOnceAndNotOnLiveReloads() => Ui.RunAsync(async () =>
    {
        var (window, api, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine", fastLive: true, reducedMotion: false);
        var sections = window.GetVisualDescendants().OfType<SectionView>().Where(s => s.IsEffectivelyVisible).ToList();
        sections.Should().NotBeEmpty();
        // the rise (main.enter > *): its animator gives each new section the translate it moves it by, and the section
        // settles in place, opaque. Checked by that transform, not by catching a frame mid-rise, which a busy machine
        // can step over.
        model.Navigate("#/search");
        await Ui.UntilAsync(() => model.Page is SearchPage);
        model.Navigate("#/machine");
        Ui.Settle();
        var rising = window.GetVisualDescendants().OfType<SectionView>().First(s => s.IsEffectivelyVisible);
        await Ui.UntilAsync(() => Rise(rising) is not null);
        await Ui.UntilAsync(() => rising.Opacity > 0.999 && Rise(rising)!.Y > -0.01 && Rise(rising)!.Y < 0.01);
        await Ui.UntilAsync(() => window.GetVisualDescendants().OfType<SectionView>().All(s => s.Opacity > 0.999));

        // a live change reloads the page's sections in place: they keep their controls and do not rise again
        var kept = window.GetVisualDescendants().OfType<SectionView>().ToList();
        api.Change("""{"kind":"scm"}""");
        await Task.Delay(400);
        Ui.Settle();
        window.GetVisualDescendants().OfType<SectionView>().Should().Equal(kept);
        kept.Should().OnlyContain(s => s.Opacity > 0.999);
        window.Close();
    });

    [Fact]
    public Task WithReducedMotionNothingRisesIn() => Ui.RunAsync(async () =>
    {
        var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/search");
        model.Navigate("#/machine");
        Ui.Settle();
        window.GetVisualDescendants().OfType<SectionView>().Should().NotBeEmpty()
            .And.OnlyContain(s => s.Opacity > 0.999 && Rise(s) == null, "no entrance without motion");
        var open = model.Services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
        Ui.Settle();
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("dialog")).Opacity.Should().Be(1);
        model.Services.Dialogs.Current!.Cancel();
        await open;
        window.Close();
    });

    [Fact]
    public Task ADialogPopsIn() => Ui.RunAsync(async () =>
    {
        var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/search", reducedMotion: false);
        var open = model.Services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
        Ui.Settle();
        var dialog = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("dialog"));
        dialog.Opacity.Should().BeLessThan(1, "it comes up from below, faded (.dlg[open])");
        await Ui.UntilAsync(() => dialog.Opacity > 0.999);
        model.Services.Dialogs.Current!.Cancel();
        await open;
        window.Close();
    });

    [Fact]
    public Task AToastFadesOutBeforeItGoes() => Ui.RunAsync(async () =>
    {
        var toasts = new ToastService(good: TimeSpan.FromMilliseconds(100));
        var layer = new ToastLayer { DataContext = toasts };
        var host = new Panel { Children = { layer } };
        Motion.Apply(host, true);
        var window = Ui.Show(host, 600, 300);
        toasts.Show("Saved");
        Ui.Settle();
        var toast = toasts.Items.Single();
        var pill = layer.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toast"));
        pill.Opacity.Should().BeLessThan(1, "it slides in (toastin)");

        await Ui.UntilAsync(() => toast.Leaving);
        toasts.Items.Should().Contain(toast, "it is still there while it fades out");
        await Ui.UntilAsync(() => pill.Opacity < 0.5);
        await Ui.UntilAsync(() => toasts.Items.Count == 0);
        window.Close();
    });

    /// <summary>The translate a section's rise animated, if one ran.</summary>
    private static Avalonia.Media.TranslateTransform? Rise(Visual section) =>
        section.RenderTransform switch
        {
            Avalonia.Media.TranslateTransform translate => translate,
            Avalonia.Media.TransformGroup group => group.Children.OfType<Avalonia.Media.TranslateTransform>().FirstOrDefault(),
            _ => null,
        };

    private static ContentPresenter FirstButtonPresenter(Visual root) =>
        root.GetVisualDescendants().OfType<Button>().First()
            .GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_ContentPresenter");
}
