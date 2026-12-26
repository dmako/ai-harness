using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;

namespace Harness.Ui.Controls;

/// <summary>
/// A headline number that counts up from zero when its page has just opened (app.js countUp: tiles, rings' values,
/// totals; 700 ms, ease-out cubic): "12", "72%", "1,240 calls in 3 sessions". Only the first number a TextBlock shows
/// within <see cref="Fresh"/> of being shown counts up, so live reloads, which keep their controls, never do; nor does
/// anything when the user asked for reduced motion. The bound text is never replaced: the counting is a current value
/// over it, and the binding's own value is shown at the end.
/// </summary>
public static partial class CountUp
{
    public static readonly AttachedProperty<bool> EnabledProperty = AvaloniaProperty.RegisterAttached<TextBlock, bool>(
        "Enabled",
        typeof(CountUp)
    );

    /// <summary>How long the count takes (app.js: 700 ms).</summary>
    public static TimeSpan Duration { get; } = TimeSpan.FromMilliseconds(700);

    /// <summary>How soon after a number is shown its first value still counts up (app.js freshUntil: 4 s).</summary>
    public static TimeSpan Fresh { get; } = TimeSpan.FromSeconds(4);

    private static readonly AttachedProperty<State?> StateProperty = AvaloniaProperty.RegisterAttached<
        TextBlock,
        State?
    >("CountUpState", typeof(CountUp));

    static CountUp()
    {
        EnabledProperty.Changed.AddClassHandler<TextBlock>(
            (text, change) =>
            {
                if (change.GetNewValue<bool>())
                {
                    text.AttachedToVisualTree += Shown;
                    text.PropertyChanged += TextChanged;
                }
                else
                {
                    text.AttachedToVisualTree -= Shown;
                    text.PropertyChanged -= TextChanged;
                }
            }
        );
    }

    public static bool GetEnabled(TextBlock text) => text.GetValue(EnabledProperty);

    public static void SetEnabled(TextBlock text, bool value) => text.SetValue(EnabledProperty, value);

    /// <summary>Whether <paramref name="text"/> is counting up now (for tests).</summary>
    public static bool IsCounting(TextBlock text) => text.GetValue(StateProperty) is { Running: true };

    /// <summary>The value shown at <paramref name="progress"/> (0..1) of the count to <paramref name="target"/>.</summary>
    public static long At(long target, double progress)
    {
        var p = Math.Clamp(progress, 0, 1);
        return (long)Math.Round(target * (1 - Math.Pow(1 - p, 3)), MidpointRounding.AwayFromZero);
    }

    private static void Shown(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is TextBlock text && text.GetValue(StateProperty) is null)
        {
            text.SetValue(StateProperty, new State(DateTime.UtcNow));
            Start(text);
        }
    }

    private static void TextChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (
            e.Property != TextBlock.TextProperty
            || sender is not TextBlock text
            || text.GetValue(StateProperty) is not { } state
        )
        {
            return;
        }
        if (!state.Running)
        {
            Start(text);
        }
        else if (!state.Setting)
        {
            // the binding brought a newer value while counting: it wins, the count stops
            state.Running = false;
        }
    }

    private static void Start(TextBlock text)
    {
        var state = text.GetValue(StateProperty)!;
        if (state.Done || text.Text is not { Length: > 0 } shown)
        {
            return;
        }
        state.Done = true;
        if (
            DateTime.UtcNow - state.Since > Fresh
            || !Motion.IsOn(text)
            || Number().Match(shown.Trim()) is not { Success: true } match
        )
        {
            return;
        }
        var target = long.Parse(
            match.Groups[1].Value.Replace(",", "", StringComparison.Ordinal),
            CultureInfo.InvariantCulture
        );
        if (target is 0 || TopLevel.GetTopLevel(text) is not { } top)
        {
            return;
        }
        var suffix = match.Groups[2].Value + match.Groups[3].Value;
        var started = TimeSpan.Zero;
        state.Running = true;
        void Show(string value)
        {
            state.Setting = true;
            text.SetCurrentValue(TextBlock.TextProperty, value);
            state.Setting = false;
        }
        void Frame(TimeSpan now)
        {
            if (!state.Running)
            {
                return;
            }
            if (started == TimeSpan.Zero)
            {
                started = now;
            }
            var progress = (now - started) / Duration;
            if (progress >= 1 || TopLevel.GetTopLevel(text) is null)
            {
                state.Running = false;
                Show(shown);
                return;
            }
            Show(At(target, progress).ToString("N0", CultureInfo.InvariantCulture) + suffix);
            top.RequestAnimationFrame(Frame);
        }
        Show("0" + suffix);
        top.RequestAnimationFrame(Frame);
    }

    [GeneratedRegex(@"^(\d[\d,]*)(%?)(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex Number();

    private sealed class State(DateTime since)
    {
        public DateTime Since { get; } = since;
        public bool Done { get; set; }
        public bool Running { get; set; }
        public bool Setting { get; set; }
    }
}
