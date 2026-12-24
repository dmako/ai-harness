using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Hosting;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The desktop app's start screen (TASK-0296): the web page's splash (index.html, main.css, main.js) over the shell
/// until the first view has loaded. The minimum and the fade run on a clock the tests move, so none waits for them.
/// </summary>
public sealed class StartupViewTests
{
    [Fact]
    public void TheTimingsAreTheWebPages()
    {
        // main.css's animations and main.js's splashMinimum and splashFade
        Times(SplashTimeline.Halo).Should().Be((200, 800));
        Times(SplashTimeline.Name).Should().Be((550, 600));
        Times(SplashTimeline.Cap).Should().Be((0, 800));
        Times(SplashTimeline.GlowIn).Should().Be((500, 900));
        Times(SplashTimeline.Breathe).Should().Be((1400, 1600));
        Enumerable
            .Range(0, 7)
            .Select(ray => Times(SplashTimeline.Ray(ray)))
            .Should()
            .Equal((150, 450), (230, 450), (310, 450), (390, 450), (470, 450), (550, 450), (630, 450));
        SplashTimeline.Minimum.Should().Be(TimeSpan.FromMilliseconds(1100));
        SplashTimeline.Fade.Should().Be(TimeSpan.FromMilliseconds(350));

        static (double, double) Times(SplashStep step) =>
            (step.Delay.TotalMilliseconds, step.Duration.TotalMilliseconds);
    }

    [Fact]
    public Task TheSplashCoversTheShellWhileItLoadsThenFadesAfterTheMinimum() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            var shown = App.ShowAsync(start.Startup, start.Host);
            var splash = start.Splash!;
            splash.IsMoving.Should().BeTrue("the rays light up while it connects");
            start.Main.Should().BeNull("nothing to show before harness ui answers");

            start.Connected.SetResult();
            await Ui.UntilAsync(() => start.Main is { DataContext: MainViewModel { SidebarLoading: false } });

            // loaded, but the light has not come up yet: the shell is drawn underneath and stays covered
            var panel = (Panel)start.Host.Content!;
            panel.Children.Should().Equal(start.Main, splash);
            splash.Bounds.Size.Should().Be(panel.Bounds.Size);
            start.Main.Bounds.Width.Should().BeGreaterThan(0, "the view is laid out under the splash");
            start.Clock.Advance(SplashTimeline.Minimum - TimeSpan.FromMilliseconds(1));
            Ui.Settle();
            splash.IsLeaving.Should().BeFalse();
            start.Startup.Host.Shown.IsCompleted.Should().BeFalse("what moves waits until it can be seen");

            start.Clock.Advance(TimeSpan.FromMilliseconds(1));
            await Ui.UntilAsync(() => splash.IsLeaving);
            start.Startup.Host.Shown.IsCompleted.Should().BeTrue();
            splash.IsHitTestVisible.Should().BeFalse("the view takes the pointer while the splash fades");
            start.Splash.Should().BeSameAs(splash, "it is fading");
            shown.IsCompleted.Should().BeFalse();

            start.Clock.Advance(SplashTimeline.Removal);
            await Ui.UntilAsync(() => shown.IsCompleted);
            await shown;
            start.Splash.Should().BeNull();
            start.Main.Should().NotBeNull();
            splash.IsMoving.Should().BeFalse("no animation is left running");
            TopLevel.GetTopLevel(splash).Should().BeNull("it has left the window");
            start.Reached.Should().ContainInOrder("server", "shell", "ui");
        });

    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell",
        "S1215:\"GC.Collect\" should not be called",
        Justification = "The test is whether the splash can be collected once it has gone."
    )]
    public Task TheSplashIsReleasedOnceItHasGone() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            start.Connected.SetResult();
            var (shown, gone) = Begin(start);
            start.Clock.Advance(SplashTimeline.Minimum);
            await Ui.UntilAsync(() => start.Splash is { IsLeaving: true });
            start.Clock.Advance(SplashTimeline.Removal);
            await Ui.UntilAsync(() => shown.IsCompleted);

            await Ui.UntilAsync(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                return !gone.TryGetTarget(out _);
            });
            gone.TryGetTarget(out _).Should().BeFalse("nothing holds the splash or its animations");

            // apart, so that no local of the test keeps the view alive
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            static (Task, WeakReference<StartupView>) Begin(Start start)
            {
                var shown = App.ShowAsync(start.Startup, start.Host);
                return (shown, new WeakReference<StartupView>(start.Splash!));
            }
        });

    [Fact]
    public Task TheSplashStaysUntilTheFirstViewsSectionsHaveLoaded() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            start.Api.Delays["/api/activity"] = TimeSpan.FromMilliseconds(400);
            start.Connected.SetResult();
            var shown = App.ShowAsync(start.Startup, start.Host);
            var splash = start.Splash!;
            start.Clock.Advance(SplashTimeline.Minimum);

            await Ui.UntilAsync(() => splash.IsLeaving);
            ((HomePage)((MainViewModel)start.Main!.DataContext!).Page!).Activity!.Loading.Should().BeFalse();
            start.Clock.Advance(SplashTimeline.Removal);
            await Ui.UntilAsync(() => shown.IsCompleted);
        });

    [Fact]
    public Task ASlowSectionHoldsTheSplashNoLongerThanTheBrowsersCap() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            start.Api.Delays["/api/activity"] = UiStartup.ReadyCap + TimeSpan.FromSeconds(30);
            start.Connected.SetResult();
            var shown = App.ShowAsync(start.Startup, start.Host);
            var splash = start.Splash!;
            start.Clock.Advance(SplashTimeline.Minimum);

            await Ui.UntilAsync(() => splash.IsLeaving);
            ((HomePage)((MainViewModel)start.Main!.DataContext!).Page!)
                .Activity!.Loading.Should()
                .BeTrue("it shows its own loading line");
            start.Clock.Advance(SplashTimeline.Removal);
            await Ui.UntilAsync(() => shown.IsCompleted);
        });

    [Fact]
    public Task AFirstLoadThatFailedLeavesTheShellWithItsReasonAndRetry() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            start.Api.Failures["/api/projects"] = System.Net.HttpStatusCode.InternalServerError;
            start.Connected.SetResult();
            var shown = App.ShowAsync(start.Startup, start.Host);
            var splash = start.Splash!;
            start.Clock.Advance(SplashTimeline.Minimum);

            await Ui.UntilAsync(() => splash.IsLeaving);
            start.Clock.Advance(SplashTimeline.Removal);
            await Ui.UntilAsync(() => shown.IsCompleted);
            start.Splash.Should().BeNull();
            ((MainViewModel)start.Main!.DataContext!).Error.Should().Contain("fixture failure 500");
        });

    [Fact]
    public Task AFailedConnectionStopsTheLightAndSaysWhyInSelectableText() =>
        Ui.RunAsync(async () =>
        {
            using var start = new Start();
            var shown = App.ShowAsync(start.Startup, start.Host);
            var splash = start.Splash!;

            start.Connected.SetException(
                new UiServerException(
                    "harness ui exited with code 3.\nCommand: harness ui --no-open\nLast output:\nport in use"
                )
            );
            await shown;
            Ui.Settle();

            splash.IsMoving.Should().BeFalse();
            start.Splash.Should().BeSameAs(splash, "the reason stays on screen");
            var error = splash
                .GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Single(t => t.Name == "StartupError");
            error.IsEffectivelyVisible.Should().BeTrue();
            error
                .Text.Should()
                .Contain("code 3")
                .And.Contain("Command: harness ui --no-open")
                .And.Contain("port in use");
            splash.Status.Should().Be("Could not reach harness ui.");
            AssertFinishedLogo(start.Window, splash);
            UiChecks.Check(start.Window).Should().BeEmpty();
        });

    [Theory]
    [InlineData("light", "#ffffff")]
    [InlineData("dark", "#141413")]
    public Task WithReducedMotionTheFinishedLogoIsStill(string theme, string background) =>
        Ui.RunAsync(async () =>
        {
            try
            {
                using var start = new Start(reducedMotion: true, theme: theme);
                var shown = App.ShowAsync(start.Startup, start.Host);
                var splash = start.Splash!;
                Ui.Settle();

                splash.IsMoving.Should().BeFalse();
                AssertFinishedLogo(start.Window, splash);
                using (var frame = start.Window.CaptureRenderedFrame()!)
                {
                    Ui.Pixel(frame, 4, 4)
                        .Should()
                        .Be(Color.Parse(background), "the chosen theme's page, from the first frame");
                }

                // no fade either: it goes as soon as the minimum is over
                start.Connected.SetResult();
                await Ui.UntilAsync(() => start.Main is { DataContext: MainViewModel { SidebarLoading: false } });
                start.Clock.Advance(SplashTimeline.Minimum);
                await Ui.UntilAsync(() => shown.IsCompleted);
                start.Splash.Should().BeNull();
            }
            finally
            {
                Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            }
        });

    [Fact]
    public Task TheStatusLineIsUnderTheNameWhichIsUnderTheMark() =>
        Ui.RunAsync(() =>
        {
            var view = new StartupView();
            var window = Ui.Show(view, 1280, 800);
            view.Report("Connecting to harness ui at http://127.0.0.1:17477…");
            Ui.Settle();

            var mark = view.GetVisualDescendants().OfType<SplashMark>().Single();
            var name = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StartupName");
            var status = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StartupStatus");
            mark.Bounds.Size.Should().Be(new Size(256, 256));
            Top(name).Should().Be(Top(mark) + 256 + 24);
            Top(status).Should().BeGreaterThan(Top(name) + name.Bounds.Height);
            name.Text.Should().Be("harness");
            name.FontSize.Should().Be(48);
            name.FontWeight.Should().Be(FontWeight.Bold);

            // a narrow window: 60 % of its width, as min(256px, 60vw)
            window.Width = 300;
            Ui.Settle();
            mark.Bounds.Width.Should().BeApproximately(180, 1);
            window.Close();
            return Task.CompletedTask;

            double Top(Visual visual) => visual.TranslatePoint(default, window)!.Value.Y;
        });

    /// <summary>The logo's parts where the SVG has them (512 units): every ray lit, the capstone at full brightness.</summary>
    private static void AssertFinishedLogo(Window window, StartupView splash)
    {
        var mark = splash.GetVisualDescendants().OfType<SplashMark>().Single();
        using var frame = window.CaptureRenderedFrame()!;
        At(60, 256).Should().Be(Color.Parse("#1c1c1b"), "the tile");
        At(160, 372).Should().Be(Color.Parse("#006b6c"), "the lowest step");
        At(196, 248).Should().Be(Color.Parse("#006b6c"), "the highest step, in front of the glow");
        At(232, 186).Should().Be(Color.Parse("#e2a33b"), "the capstone");
        At(195, 190).Should().Be(Color.Parse("#e2a33b"), "the first ray");
        At(256, 133).Should().Be(Color.Parse("#e2a33b"), "the middle ray");
        At(317, 190).Should().Be(Color.Parse("#e2a33b"), "the last ray");

        Color At(double x, double y)
        {
            var point = mark.TranslatePoint(
                new Point(x * mark.Bounds.Width / 512, y * mark.Bounds.Height / 512),
                window
            )!.Value;
            return Ui.Pixel(frame, (int)point.X, (int)point.Y);
        }
    }

    /// <summary>The desktop's start: a Connect the test ends, a clock it moves, and the window's host.</summary>
    private sealed class Start : IDisposable
    {
        private readonly HttpClient _http;

        public Start(bool reducedMotion = false, string theme = "system")
        {
            var preferences = new Harness.Ui.Services.InMemoryPreferences();
            preferences.Set("theme", theme);
            _http = new HttpClient(Api) { BaseAddress = Ui.Server };
            Startup = new UiStartup
            {
                Api = new Harness.Ui.Api.HarnessApi(_http),
                Host = new UiHostContext
                {
                    Server = Ui.Server,
                    Covered = true,
                    Preferences = preferences,
                    ReducedMotion = () => reducedMotion,
                },
                Connect = (_, _) => Connected.Task,
                Reached = Reached.Add,
                Time = Clock,
            };
            Window = Ui.Show(Host, 1280, 800);
        }

        public FixtureApi Api { get; } = new();
        public ManualClock Clock { get; } = new();
        public TaskCompletionSource Connected { get; } = new();
        public List<string> Reached { get; } = [];
        public UiStartup Startup { get; }
        public ContentControl Host { get; } = new();
        public Window Window { get; }

        public StartupView? Splash => (Host.Content as Panel)?.Children.OfType<StartupView>().SingleOrDefault();
        public MainView? Main => (Host.Content as Panel)?.Children.OfType<MainView>().SingleOrDefault();

        public void Dispose()
        {
            (Main?.DataContext as MainViewModel)?.Dispose();
            Window.Close();
            _http.Dispose();
        }
    }

    /// <summary>A clock that stands still until the test advances it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private TimeSpan _now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state, _now + dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.Where(t => t.Due <= _now).ToList())
            {
                _timers.Remove(timer);
                timer.Fire();
            }
        }

        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state, TimeSpan due) : ITimer
        {
            public TimeSpan Due { get; } = due;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose() => clock._timers.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
