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
    public Task TheMotionStylesAreOnUnlessReducedMotionWasAskedFor() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await Ui.OpenMainAsync(1280, 800, reducedMotion: false);
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            Motion
                .IsApplied(main)
                .Should()
                .BeTrue("motion is allowed when the host does not know the user's preference");
            (FirstButtonPresenter(main).Transitions ?? [])
                .Should()
                .BeEmpty("hover itself is instant, as in the JavaScript UI");
            window.Close();

            var (reduced, _, _) = await Ui.OpenMainAsync(1280, 800, reducedMotion: true);
            var still = reduced.GetVisualDescendants().OfType<MainView>().Single();
            Motion.IsApplied(still).Should().BeFalse("reduced motion leaves every transition out");
            (FirstButtonPresenter(still).Transitions ?? []).Should().BeEmpty();
            reduced.Close();
        });

    [Fact]
    public Task HoverIsInstantAndOnlyATilesShadowFades() =>
        Ui.RunAsync(() =>
        {
            var button = new Button { Content = "Plain" };
            var tile = new Button { Classes = { "tilelink" }, Content = "3 waiting" };
            var host = new StackPanel { Children = { button, tile } };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 400, 200);

            // a quick pass along a list must not trail highlights: fills, outlines and words change at once
            (FirstButtonPresenter(button).Transitions ?? []).Should().BeEmpty();
            // the tile's raised shadow comes with its lift, in the shared fast duration (style.css: 0.15 s)
            FirstButtonPresenter(tile)
                .Transitions!.OfType<BoxShadowsTransition>()
                .Should()
                .ContainSingle()
                .Which.Duration.Should()
                .Be((TimeSpan)Application.Current!.FindResource("MotionFast")!);
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task ATileThatLeadsSomewhereLiftsWhenPointedAt() =>
        Ui.RunAsync(async () =>
        {
            var tile = new Button
            {
                Classes = { "tilelink" },
                Content = "3 waiting",
                Width = 160,
                Height = 80,
            };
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
    public Task WithoutMotionTheTileStillLifts() =>
        Ui.RunAsync(async () =>
        {
            // the lift is a state (Overview.axaml), not motion: reduced motion keeps it, only without the rise
            var tile = new Button
            {
                Classes = { "tilelink" },
                Content = "3 waiting",
                Width = 160,
                Height = 80,
            };
            var host = new Border { Padding = new Thickness(40), Child = tile };
            var window = Ui.Show(host, 400, 200);
            Motion.IsOn(tile).Should().BeFalse();
            window.MouseMove(new Point(120, 80), RawInputModifiers.None);
            await Ui.UntilAsync(() => tile.RenderTransform?.Value.M32 is <= -0.99);
            FirstButtonPresenter(host).BoxShadow.Count.Should().BeGreaterThan(0);
            window.Close();
        });

    [Fact]
    public Task FoldChevronsTurnInsteadOfJumping() =>
        Ui.RunAsync(() =>
        {
            var fold = new Expander
            {
                Header = "Details",
                Content = new TextBlock { Text = "Inside" },
            };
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
    public Task ActionsShownOnlyWhenPointedAtFadeIn() =>
        Ui.RunAsync(() =>
        {
            var remove = new Button { Classes = { "icon", "hover-remove" }, Content = "x" };
            var actions = new WrapPanel { Classes = { "memacts" }, Children = { new Button { Content = "History" } } };
            var host = new StackPanel { Children = { remove, actions } };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 400, 200);

            // style.css .rowdel, .mcdel and .memacts: 0.12 s opacity
            foreach (var faded in new Control[] { remove, actions })
            {
                faded
                    .Transitions!.OfType<DoubleTransition>()
                    .Should()
                    .ContainSingle(t => t.Property == Visual.OpacityProperty)
                    .Which.Duration.Should()
                    .Be(TimeSpan.FromSeconds(0.12));
            }
            window.Close();
            return Task.CompletedTask;
        });

    [Fact]
    public Task AnOpenedPageShowsItsSectionsAtOnceAndLiveReloadsKeepThem() =>
        Ui.RunAsync(async () =>
        {
            // no rise: animating a whole section repaints it every frame on the thread still building it (TASK-0009)
            var (window, api, model) = await Ui.OpenMainAsync(
                1280,
                800,
                address: "#/search",
                fastLive: true,
                reducedMotion: false
            );
            model.Navigate("#/machine");
            await Ui.UntilAsync(() => model.Page is MachinePage);
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<SectionView>()
                .Should()
                .NotBeEmpty()
                .And.OnlyContain(s => s.Opacity > 0.999 && Rise(s) == null);

            // a live change reloads the page's sections in place: they keep their controls
            var kept = window.GetVisualDescendants().OfType<SectionView>().ToList();
            api.Change("""{"kind":"scm"}""");
            await Task.Delay(400);
            Ui.Settle();
            window.GetVisualDescendants().OfType<SectionView>().Should().Equal(kept);
            window.Close();
        });

    [Fact]
    public Task WithReducedMotionNothingRisesIn() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/search");
            model.Navigate("#/machine");
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<SectionView>()
                .Should()
                .NotBeEmpty()
                .And.OnlyContain(s => s.Opacity > 0.999 && Rise(s) == null, "no entrance without motion");
            var open = model.Services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Classes.Contains("dialog"))
                .Opacity.Should()
                .Be(1);
            model.Services.Dialogs.Current!.Cancel();
            await open;
            window.Close();
        });

    [Fact]
    public Task ADialogPopsIn() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/search", reducedMotion: false);
            using var faded = RecordFades("dialog", out var seen);
            var open = model.Services.Dialogs.ConfirmAsync(new ConfirmDialog { Title = "Approve?" });
            Ui.Settle();
            var dialog = window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("dialog"));
            await Ui.UntilAsync(() => seen.Count > 0 && dialog.Opacity > 0.999);
            seen.Should().Contain(o => o < 0.5, "it comes up from below, faded (.dlg[open])");
            model.Services.Dialogs.Current!.Cancel();
            await open;
            window.Close();
        });

    [Fact]
    public Task AToastFadesOutBeforeItGoes() =>
        Ui.RunAsync(async () =>
        {
            // it stays 2 s after its 0.35 s fade, so a slow runner still sees it faded before it goes
            var toasts = new ToastService(good: TimeSpan.FromMilliseconds(100), exit: TimeSpan.FromSeconds(2));
            var layer = new ToastLayer { DataContext = toasts };
            var host = new Panel { Children = { layer } };
            Motion.Apply(host, true);
            var window = Ui.Show(host, 600, 300);
            using var faded = RecordFades("toast", out var seen);
            toasts.Show("Saved");
            Ui.Settle();
            var toast = toasts.Items.Single();
            var pill = layer.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("toast"));
            seen.Should().Contain(o => o < 0.5, "it slides in (toastin)");

            await Ui.UntilAsync(() => toast.Leaving);
            toasts.Items.Should().Contain(toast, "it is still there while it fades out");
            await Ui.UntilAsync(() => pill.Opacity < 0.5);
            await Ui.UntilAsync(() => toasts.Items.Count == 0);
            window.Close();
        });

    /// <summary>
    /// Records every opacity a border of <paramref name="style"/> takes, until disposed. An entrance lasts a fraction of
    /// a second: a slow runner can be past it before a test looks once, but it cannot miss a recorded change.
    /// </summary>
    private static IDisposable RecordFades(string style, out List<double> seen)
    {
        var opacities = seen = [];
        return Visual.OpacityProperty.Changed.AddClassHandler<Border>(
            (border, change) =>
            {
                if (border.Classes.Contains(style))
                {
                    opacities.Add(change.GetNewValue<double>());
                }
            }
        );
    }

    /// <summary>The translate a section's rise animated, if one ran.</summary>
    private static Avalonia.Media.TranslateTransform? Rise(Visual section) =>
        section.RenderTransform switch
        {
            Avalonia.Media.TranslateTransform translate => translate,
            Avalonia.Media.TransformGroup group => group
                .Children.OfType<Avalonia.Media.TranslateTransform>()
                .FirstOrDefault(),
            _ => null,
        };

    private static ContentPresenter FirstButtonPresenter(Visual root) =>
        (root as Button ?? root.GetVisualDescendants().OfType<Button>().First())
            .GetVisualDescendants()
            .OfType<ContentPresenter>()
            .First(p => p.Name == "PART_ContentPresenter");
}
