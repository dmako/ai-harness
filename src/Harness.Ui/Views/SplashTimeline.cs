using Avalonia.Animation.Easings;

namespace Harness.Ui.Views;

/// <summary>One part's movement: when it begins, how long it takes, and the curve it follows.</summary>
internal sealed record SplashStep(TimeSpan Delay, TimeSpan Duration, Easing Easing);

/// <summary>
/// The start screen's timings, the web page's (Harness.Ui.Browser/wwwroot: main.css's animations and main.js's minimum
/// and fade): keep them in step.
/// </summary>
internal static class SplashTimeline
{
    /// <summary>How long the splash shows at least: long enough to see the light come up.</summary>
    public static TimeSpan Minimum { get; } = TimeSpan.FromMilliseconds(1100);

    /// <summary>How long it takes to fade away.</summary>
    public static TimeSpan Fade { get; } = TimeSpan.FromMilliseconds(350);

    /// <summary>When the faded splash is taken away (main.js: the fade and 50 ms).</summary>
    public static TimeSpan Removal { get; } = Fade + TimeSpan.FromMilliseconds(50);

    public static SplashStep Halo { get; } = Out(200, 800);
    public static SplashStep Name { get; } = Out(550, 600);
    public static SplashStep Cap { get; } = Out(0, 800);
    public static SplashStep GlowIn { get; } = Out(500, 900);

    /// <summary>Back and forth for as long as the splash shows, once the glow is in (CSS ease-in-out).</summary>
    public static SplashStep Breathe { get; } =
        new(TimeSpan.FromMilliseconds(1400), TimeSpan.FromMilliseconds(1600), new SplineEasing(0.42, 0, 0.58, 1));

    /// <summary>The fade's curve (CSS ease).</summary>
    public static Easing Ease { get; } = new SplineEasing(0.25, 0.1, 0.25, 1);

    /// <summary>Ray <paramref name="index"/> of the seven, lit one by one from the capstone's left.</summary>
    public static SplashStep Ray(int index) => Out(150 + (80 * index), 450);

    // CSS ease-out
    private static SplashStep Out(int delay, int duration) =>
        new(TimeSpan.FromMilliseconds(delay), TimeSpan.FromMilliseconds(duration), new SplineEasing(0, 0, 0.58, 1));
}
