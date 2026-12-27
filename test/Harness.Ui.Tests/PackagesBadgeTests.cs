using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Architecture › Packages' vulnerability badges (TASK-0328): pressing one with a link copies that advisory's link and
/// says how it ended; one without a link is only the pill.
/// </summary>
public sealed class PackagesBadgeTests
{
    private const string Marks = "/api/projects/prj_fixture/packages";
    private const string High = "https://github.com/advisories/GHSA-high-1111-aaaa";
    private const string Low = "https://github.com/advisories/GHSA-mild-2222-bbbb";

    private const string Long =
        "https://security.example-corporation.test/advisories/GHSA-long-3333-cccc-with-an-identifier-far-wider-than-the-column";

    private const string Answer = $$$$"""
        {"packages":{"newtonsoft.json@13.0.1":{"version":"13.0.1","latest":"13.0.3","vulnerabilities":[
          {"severity":"high","url":"{{{{High}}}}","versions":"< 13.0.2","fixed":"13.0.2"},
          {"severity":"low","url":"{{{{Low}}}}","versions":"< 13.0.2"},
          {"severity":"moderate","url":"{{{{Long}}}}","versions":"< 13.0.2"},
          {"severity":"critical","versions":"< 13.0.2"}]}},"notes":[]}
        """;

    private static FixtureApi Api()
    {
        var api = new FixtureApi();
        api.Answers[Marks] = Answer;
        return api;
    }

    private static async Task<(Window Window, ToastService Toasts)> OpenAsync(
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var (window, _, model) = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            address: "#/p/prj_fixture/architecture/packages"
        );
        await Ui.UntilAsync(() =>
            model.Page is ProjectPage { Body: ArchitectureViewModel a }
            && a.Structure.Dependencies.Rows.Any(row => row.HasAdvisories)
        );
        Ui.Settle();
        return (window, model.Services.Toasts);
    }

    private static T[] Shown<T>(Window window, Func<T, bool> wanted)
        where T : Control =>
        [.. window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible && wanted(c))];

    private static Button[] Badges(Window window) => Shown<Button>(window, b => b.Classes.Contains("advisory-copy"));

    private static Button Badge(Window window, string link) =>
        Badges(window).Single(b => ((AdvisoryChip)b.DataContext!).Link == link);

    private static Border[] Pills(Window window) => Shown<Border>(window, b => b.Classes.Contains("advisory"));

    private static Border Unlinked(Window window) => Pills(window).Single(p => !((AdvisoryChip)p.DataContext!).HasLink);

    private static Point Center(Window window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Control control)
    {
        var at = Center(window, control);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Ui.Settle();
    }

    private static async Task<string?> ClipboardAsync(Window window) => await window.Clipboard!.TryGetTextAsync();

    private static async Task WithCopierAsync(Func<TopLevel?, string, Task<bool>> copier, Func<Task> run)
    {
        var previous = Links.Copier;
        Links.Copier = copier;
        try
        {
            await run();
        }
        finally
        {
            Links.Copier = previous;
        }
    }

    [Fact]
    public Task ClickingABadgeCopiesItsOwnLinkAndSaysSo() =>
        Ui.RunAsync(async () =>
        {
            var opened = new List<Uri>();
            var previous = Links.Opener;
            Links.Opener = (_, uri) =>
            {
                opened.Add(uri);
                return Task.CompletedTask;
            };
            try
            {
                var (window, toasts) = await OpenAsync(Api());
                Badges(window).Should().HaveCount(3);

                foreach (var link in new[] { Low, High, Long })
                {
                    toasts.Items.Clear();
                    Click(window, Badge(window, link));
                    await Ui.UntilAsync(() => toasts.Items.Count > 0);

                    (await ClipboardAsync(window)).Should().Be(link);
                    var toast = toasts.Items.Should().ContainSingle().Subject;
                    toast.Bad.Should().BeFalse();
                    toast.Text.Should().Be("Link copied: " + link.Split('/')[^1]);
                }
                opened.Should().BeEmpty("a link from a package source is only copied");
                window.Close();
            }
            finally
            {
                Links.Opener = previous;
            }
        });

    [Theory]
    [InlineData(Key.Enter, PhysicalKey.Enter)]
    [InlineData(Key.Space, PhysicalKey.Space)]
    public Task EnterAndSpaceOnAFocusedBadgeCopyToo(Key key, PhysicalKey physical) =>
        Ui.RunAsync(async () =>
        {
            var (window, toasts) = await OpenAsync(Api());
            var badge = Badge(window, Low);

            badge.Focus(NavigationMethod.Tab).Should().BeTrue();
            window.KeyPress(key, RawInputModifiers.None, physical, null);
            window.KeyRelease(key, RawInputModifiers.None, physical, null);
            await Ui.UntilAsync(() => toasts.Items.Count > 0);

            (await ClipboardAsync(window)).Should().Be(Low);
            toasts.Items.Should().ContainSingle().Which.Text.Should().Be("Link copied: GHSA-mild-2222-bbbb");
            window.Close();
        });

    [Fact]
    public Task ABadgesTooltipAndNameSayThatItCopiesTheLink() =>
        Ui.RunAsync(async () =>
        {
            var (window, _) = await OpenAsync(Api());
            var expected =
                $"Known high vulnerability: {High} (affects < 13.0.2); fixed in 13.0.2. Click to copy the link";

            ToolTip.GetTip(Badge(window, High)).Should().Be(expected);
            AutomationProperties.GetName(Badge(window, High)).Should().Be(expected);
            window.Close();
        });

    [Fact]
    public Task ABadgeWithoutALinkIsOnlyThePillAndCopiesNothing() =>
        Ui.RunAsync(async () =>
        {
            var (window, toasts) = await OpenAsync(Api());
            await window.Clipboard!.SetTextAsync("before");
            var pill = Unlinked(window);
            var holder = pill.FindAncestorOfType<ContentControl>()!;
            var detail = "Known critical vulnerability: advisory (affects < 13.0.2)";

            pill.FindAncestorOfType<Button>().Should().BeNull();
            holder.Focusable.Should().BeFalse();
            ToolTip.GetTip(holder).Should().Be(detail);
            AutomationProperties.GetName(holder).Should().Be(detail);
            Click(window, pill);

            (await ClipboardAsync(window)).Should().Be("before");
            toasts.Items.Should().BeEmpty();
            window.Close();
        });

    [Fact]
    public Task SuccessIsSaidOnlyOnceTheClipboardTookTheLink() =>
        Ui.RunAsync(async () =>
        {
            var (window, toasts) = await OpenAsync(Api());
            var taken = new TaskCompletionSource<bool>();

            await WithCopierAsync(
                (_, _) => taken.Task,
                async () =>
                {
                    Click(window, Badge(window, High));
                    toasts.Items.Should().BeEmpty();

                    taken.SetResult(true);
                    await Ui.UntilAsync(() => toasts.Items.Count > 0);
                    toasts.Items.Should().ContainSingle().Which.Bad.Should().BeFalse();
                }
            );
            window.Close();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ALinkThatCouldNotBeCopiedIsSaidAndShown(bool throws) =>
        Ui.RunAsync(async () =>
        {
            var (window, toasts) = await OpenAsync(Api());

            await WithCopierAsync(
                (_, _) =>
                    throws ? Task.FromException<bool>(new InvalidOperationException("denied")) : Task.FromResult(false),
                async () =>
                {
                    Click(window, Badge(window, Low));
                    await Ui.UntilAsync(() => toasts.Items.Count > 0);
                }
            );

            var toast = toasts.Items.Should().ContainSingle().Subject;
            toast.Bad.Should().BeTrue();
            toast.Text.Should().Be("The link could not be copied");
            toast.Detail.Should().Be(Low);
            Ui.Settle();
            Shown<TextBlock>(window, t => t.Text == Low).Should().ContainSingle();
            window.Close();
        });

    [Fact]
    public Task WithoutAWindowsClipboardNothingIsCopied() =>
        Ui.RunAsync(async () =>
        {
            (await Links.CopyAsync(new Border(), "text")).Should().BeFalse();
            (await Links.TryCopyAsync(new Border(), "text")).Should().BeFalse();
        });

    /// <summary>A badge that is a button looks and is laid out as the pill alone does.</summary>
    [Theory]
    [InlineData(1280)]
    [InlineData(390)]
    public Task ABadgeWithALinkLooksAndSitsAsThePillAlone(int width) =>
        Ui.RunAsync(async () =>
        {
            var (window, _) = await OpenAsync(Api(), width);
            var pills = Pills(window);
            var items = window
                .GetVisualDescendants()
                .OfType<ItemsControl>()
                .Single(i => i.Name == "PkgAdvisories" && i.IsEffectivelyVisible);
            var badge = Badge(window, High);
            var pill = pills.Single(p => ((AdvisoryChip)p.DataContext!).Link == High);

            badge.Bounds.Height.Should().BeGreaterThanOrEqualTo(24);
            badge
                .Bounds.Height.Should()
                .BeApproximately(pill.Bounds.Height + 4, 0.5, "the pill and 2 px above and below");
            var lines = pills
                .Select(p => (Top: p.TranslatePoint(default, items)!.Value.Y, p.Bounds.Height))
                .GroupBy(p => Math.Round(p.Top, MidpointRounding.AwayFromZero))
                .OrderBy(line => line.Key)
                .Select(line => (Top: line.Min(p => p.Top), Bottom: line.Max(p => p.Top + p.Height)))
                .ToArray();
            lines[0].Top.Should().BeApproximately(0, 1);
            lines[^1].Bottom.Should().BeApproximately(items.Bounds.Height, 1);
            lines
                .Zip(lines.Skip(1), (above, below) => below.Top - above.Bottom)
                .Should()
                .AllSatisfy(gap => gap.Should().BeApproximately(4, 1));
            pill.TryFindResource("DangerEdge", window.ActualThemeVariant, out var edge).Should().BeTrue();
            pill.BorderBrush.Should().Be(edge);
            pill.GetVisualDescendants().OfType<TextBlock>().Single().FontWeight.Should().Be(FontWeight.SemiBold);
            if (width is 1280)
            {
                pill.Bounds.Height.Should().BeApproximately(Unlinked(window).Bounds.Height, 0.5);
            }
            var wrapped = pills.Single(p => ((AdvisoryChip)p.DataContext!).Link == Long);
            wrapped.Bounds.Height.Should().BeGreaterThan(pill.Bounds.Height * 1.5, "a long label wraps");
            window.Close();
        });

    [Theory]
    [InlineData("idle")]
    [InlineData("focused")]
    [InlineData("hovered")]
    [InlineData("copied")]
    [InlineData("failed")]
    public Task TheBadgesPassTheUiChecks(string state) =>
        Ui.RunAsync(async () =>
            await WithCopierAsync(
                (_, _) => Task.FromResult(state is not "failed"),
                () => UiChecks.AssertAsync((width, height) => InStateAsync(Api(), state, width, height))
            )
        );

    private static async Task<Window> InStateAsync(FixtureApi api, string state, int width, int height)
    {
        var (window, toasts) = await OpenAsync(api, width, height);
        var badge = Badge(window, Long);
        switch (state)
        {
            case "focused":
                badge.Focus(NavigationMethod.Tab);
                break;
            case "hovered":
                badge.BringIntoView();
                Ui.Settle();
                window.MouseMove(Center(window, badge));
                break;
            case "copied":
            case "failed":
                badge.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                await Ui.UntilAsync(() => toasts.Items.Count > 0);
                break;
            default:
                break;
        }
        Ui.Settle();
        return window;
    }
}
