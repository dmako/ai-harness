using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering;
using Avalonia.Styling;

namespace Harness.Ui.Controls;

/// <summary>
/// A rate shown as a ring: its colour token, how far it has come (null: nothing to show yet) and what hovering it says
/// (app.js: the ring's title, "label: text").
/// </summary>
public sealed record RingValue(string Brush, double? Value, string? Tip = null);

/// <summary>
/// A day of the activity strip: its agents' calls, the failed ones among them, and what hovering its bar says (app.js:
/// the bar's title; none: its counts).
/// </summary>
public sealed record DayBar(int Calls, int Failed, string? Tip = null);

/// <summary>What the charts share: a colour token by name, in the current theme; decorative to screen readers.</summary>
public abstract class Chart : Control
{
    static Chart()
    {
        AutomationProperties.AccessibilityViewProperty.OverrideDefaultValue<Chart>(AccessibilityView.Raw);
        FocusableProperty.OverrideDefaultValue<Chart>(false);
    }

    /// <summary>The token's brush; no token (a binding not set yet) draws nothing.</summary>
    protected IBrush Brush(string? key)
    {
        if (key is not { Length: > 0 })
        {
            return Brushes.Transparent;
        }
        return this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : Brushes.Gray;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ThemeVariantScope.ActualThemeVariantProperty)
        {
            InvalidateVisual();
        }
    }
}

/// <summary>The ring under the pointer (its index, or -1 when the pointer left the rings).</summary>
public sealed class RingHoverEventArgs(int ring) : EventArgs
{
    public int Ring { get; } = ring;
}

/// <summary>
/// Up to three rates as concentric rings, the outer first (app.js rings()): a track each, and an arc from the top,
/// clockwise, as far as the rate. The legend beside them says the same in words. A ring answers the pointer on its
/// band: its tooltip says "label: text" and <see cref="HoveredChanged"/> tells the view, which highlights the ring and
/// its legend row together (<see cref="Highlight"/>: the others step back to 30 %, in 0.15 s). With
/// <see cref="Animate"/> the arcs fill from nothing the first time they have values: 1 s each, eased, the inner ones
/// 0.12 s after the one outside them (style.css ringfill).
/// </summary>
public sealed class Rings : Chart, ICustomHitTest
{
    public static readonly StyledProperty<IReadOnlyList<RingValue>?> ValuesProperty = AvaloniaProperty.Register<
        Rings,
        IReadOnlyList<RingValue>?
    >(nameof(Values));

    /// <summary>The highlighted ring's index, or -1.</summary>
    public static readonly StyledProperty<int> HighlightProperty = AvaloniaProperty.Register<Rings, int>(
        nameof(Highlight),
        -1
    );

    /// <summary>Fill the arcs from nothing the first time there are values (the page decides once per project).</summary>
    public static readonly StyledProperty<bool> AnimateProperty = AvaloniaProperty.Register<Rings, bool>(
        nameof(Animate)
    );

    /// <summary>How far the fill has come, in seconds of <see cref="FillTime"/> (animated; at its end when idle).</summary>
    public static readonly StyledProperty<double> FillProperty = AvaloniaProperty.Register<Rings, double>(
        nameof(Fill),
        FillTime
    );

    /// <summary>How far the others have stepped back: 0 none highlighted, 1 fully (animated over 0.15 s).</summary>
    public static readonly StyledProperty<double> DimProperty = AvaloniaProperty.Register<Rings, double>(nameof(Dim));

    /// <summary>A ring's fill time, in seconds.</summary>
    public const double RingFill = 1;

    /// <summary>How much later each inner ring starts filling, in seconds.</summary>
    public const double Stagger = 0.12;

    /// <summary>The whole fill: the innermost ring's start plus its own time.</summary>
    public const double FillTime = RingFill + 2 * Stagger;

    /// <summary>What the rings that are not highlighted step back to.</summary>
    public const double Faded = 0.3;

    /// <summary>The rings' stroke.</summary>
    public const double Stroke = 11;

    /// <summary>The rings' radii, outer first.</summary>
    private static readonly double[] Radii = [52, 38, 24];

    private static readonly SplineEasing Ease = new(0.2, 0.8, 0.2, 1);
    private bool _filled;
    private int _hovered = -1;
    private int _shown = -1;

    static Rings() => AffectsRender<Rings>(ValuesProperty, HighlightProperty, FillProperty, DimProperty);

    public Rings()
    {
        Transitions = [new DoubleTransition { Property = DimProperty, Duration = TimeSpan.FromSeconds(0.15) }];
    }

    public IReadOnlyList<RingValue>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public int Highlight
    {
        get => GetValue(HighlightProperty);
        set => SetValue(HighlightProperty, value);
    }

    public bool Animate
    {
        get => GetValue(AnimateProperty);
        set => SetValue(AnimateProperty, value);
    }

    public double Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double Dim
    {
        get => GetValue(DimProperty);
        set => SetValue(DimProperty, value);
    }

    /// <summary>The ring under the pointer changed (its index, or -1 when it left them).</summary>
    public event EventHandler<RingHoverEventArgs>? HoveredChanged;

    /// <summary>The centre of ring <paramref name="index"/>'s band straight above the middle (the control's coordinates).</summary>
    public static Point Top(int index) => new(64, 64 - Radii[index]);

    /// <summary>The ring whose band holds <paramref name="point"/> (the control's coordinates), or -1.</summary>
    public int RingAt(Point point)
    {
        var count = Math.Min(3, Values?.Count ?? 0);
        var distance = Math.Sqrt(Math.Pow(point.X - 64, 2) + Math.Pow(point.Y - 64, 2));
        for (var i = 0; i < count; i++)
        {
            if (Math.Abs(distance - Radii[i]) <= Stroke / 2 + 1)
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>How far ring <paramref name="index"/> is drawn at fill time <paramref name="fill"/>: 0 to 1, eased.</summary>
    public static double FillOf(int index, double fill) =>
        Ease.Ease(Math.Clamp((fill - index * Stagger) / RingFill, 0, 1));

    // only the rings' bands answer the pointer: the middle and the corners belong to the card
    bool ICustomHitTest.HitTest(Point point) => RingAt(point) >= 0;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValuesProperty)
        {
            // a tip from the start, so the tooltip service opens one; the ring under the pointer replaces it
            ToolTip.SetTip(this, Values is { Count: > 0 } values ? values[Math.Max(0, _hovered)].Tip : null);
        }
        if (change.Property == HighlightProperty)
        {
            if (Highlight >= 0)
            {
                _shown = Highlight;
            }
            Dim = Highlight >= 0 ? 1 : 0;
        }
        if (change.Property == ValuesProperty || change.Property == AnimateProperty)
        {
            StartFill();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        StartFill();
    }

    /// <summary>Fills the arcs from nothing, once, the first time there are values to show and <see cref="Animate"/> asks.</summary>
    private void StartFill()
    {
        if (_filled || Values is not { Count: > 0 } || !Animate || VisualRoot is null)
        {
            return;
        }
        _filled = true;
        var fill = new Animation
        {
            Duration = TimeSpan.FromSeconds(FillTime),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(FillProperty, 0d) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(FillProperty, FillTime) } },
            },
        };
        _ = fill.RunAsync(this);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Hover(RingAt(e.GetPosition(this)));
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        Hover(-1);
    }

    private void Hover(int ring)
    {
        if (ring >= 0 && Values is { } values && ring < values.Count)
        {
            ToolTip.SetTip(this, values[ring].Tip);
        }
        if (ring == _hovered)
        {
            return;
        }
        _hovered = ring;
        HoveredChanged?.Invoke(this, new RingHoverEventArgs(ring));
    }

    protected override Size MeasureOverride(Size availableSize) => new(128, 128);

    public override void Render(DrawingContext context)
    {
        var track = Brush("Grid");
        foreach (var (ring, i) in (Values ?? []).Take(3).Select((r, i) => (r, i)))
        {
            // the highlighted ring stays, the others step back (the last one highlighted while they come back)
            using (context.PushOpacity(i == _shown ? 1 : 1 - (1 - Faded) * Dim))
            {
                DrawRing(context, track, ring, i);
            }
        }
    }

    private void DrawRing(DrawingContext context, IBrush track, RingValue ring, int i)
    {
        var radius = Radii[i];
        context.DrawEllipse(null, new Pen(track, Stroke), new Point(64, 64), radius, radius);
        var value = Math.Clamp(ring.Value ?? 0, 0, 1) * FillOf(i, Fill);
        if (value <= 0)
        {
            return;
        }
        var pen = new Pen(Brush(ring.Brush), Stroke, lineCap: PenLineCap.Round);
        if (value >= 0.999)
        {
            context.DrawEllipse(null, pen, new Point(64, 64), radius, radius);
            return;
        }
        var end = (value * 360 - 90) * Math.PI / 180;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(new Point(64, 64 - radius), false);
            g.ArcTo(
                new Point(64 + radius * Math.Cos(end), 64 + radius * Math.Sin(end)),
                new Size(radius, radius),
                0,
                value > 0.5,
                SweepDirection.Clockwise
            );
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
    }
}

/// <summary>
/// The window's days in a small picture: bars for counts, or a line joining the available rates with a dot on the
/// last value. Days without a rate are omitted from the line.
/// </summary>
public sealed class Sparkline : Chart
{
    public static readonly StyledProperty<IReadOnlyList<double>?> BarsProperty = AvaloniaProperty.Register<
        Sparkline,
        IReadOnlyList<double>?
    >(nameof(Bars));

    public static readonly StyledProperty<IReadOnlyList<double?>?> LineProperty = AvaloniaProperty.Register<
        Sparkline,
        IReadOnlyList<double?>?
    >(nameof(Line));

    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Sparkline, string>(
        nameof(BrushKey),
        "Accent"
    );

    private const double W = 72;
    private const double H = 32;

    static Sparkline() => AffectsRender<Sparkline>(BarsProperty, LineProperty, BrushKeyProperty);

    public IReadOnlyList<double>? Bars
    {
        get => GetValue(BarsProperty);
        set => SetValue(BarsProperty, value);
    }

    public IReadOnlyList<double?>? Line
    {
        get => GetValue(LineProperty);
        set => SetValue(LineProperty, value);
    }

    /// <summary>The colour token it is drawn in.</summary>
    public string BrushKey
    {
        get => GetValue(BrushKeyProperty);
        set => SetValue(BrushKeyProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(W, H);

    public override void Render(DrawingContext context)
    {
        var brush = Brush(BrushKey);
        if (Bars is { Count: > 0 } bars)
        {
            var top = Math.Max(1, bars.Max());
            var width = W / bars.Count;
            var zero = Brush("Axis");
            for (var i = 0; i < bars.Count; i++)
            {
                var height = bars[i] > 0 ? Math.Max(2, bars[i] / top * H) : 1;
                context.FillRectangle(
                    bars[i] > 0 ? brush : zero,
                    new Rect(i * width + 0.5, H - height, Math.Max(width - 1, 1), height)
                );
            }
            return;
        }
        if (Line is not { Count: > 0 } line)
        {
            return;
        }
        var values = line.Where(value => value.HasValue).Select(value => value.GetValueOrDefault()).ToArray();
        if (values.Length is 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }
        var radius = Math.Min(2, Math.Min(Bounds.Width, Bounds.Height) / 2);
        var plotWidth = Math.Max(0, Bounds.Width - (2 * radius));
        var plotHeight = Math.Max(0, Bounds.Height - (2 * radius));
        var step = plotWidth / Math.Max(1, values.Length - 1);
        var pen = new Pen(brush, 1.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        Point? last = null;
        using (context.PushClip(new Rect(Bounds.Size)))
        {
            for (var i = 0; i < values.Length; i++)
            {
                var x = values.Length is 1 ? Bounds.Width / 2 : radius + (i * step);
                var point = new Point(x, radius + ((1 - Math.Clamp(values[i], 0, 1)) * plotHeight));
                if (last is { } from)
                {
                    context.DrawLine(pen, from, point);
                }
                last = point;
            }
            if (last is { } dot)
            {
                context.DrawEllipse(brush, null, dot, radius, radius);
            }
        }
    }
}

/// <summary>
/// The activity strip's bars (app.js activityStrip()): a column per day as high as its agents' calls against the
/// busiest day, the failed share on top in the critical colour; a day without calls is a short line. Hovering a column
/// shows its day's counts as a tooltip (app.js: a bar's title).
/// </summary>
public sealed class DayBars : Chart, ICustomHitTest
{
    public static readonly StyledProperty<IReadOnlyList<DayBar>?> DaysProperty = AvaloniaProperty.Register<
        DayBars,
        IReadOnlyList<DayBar>?
    >(nameof(Days));

    static DayBars() => AffectsRender<DayBars>(DaysProperty);

    public IReadOnlyList<DayBar>? Days
    {
        get => GetValue(DaysProperty);
        set => SetValue(DaysProperty, value);
    }

    /// <summary>A day in words: its own tip, else its counts ("12 calls, 2 failed"; a day without calls says so).</summary>
    public static string Describe(DayBar day) =>
        day.Tip
        ?? day.Calls switch
        {
            0 => "No calls",
            1 => $"1 call, {day.Failed} failed",
            var calls => $"{calls} calls, {day.Failed} failed",
        };

    /// <summary>The column under <paramref name="x"/> (in the chart's own coordinates), or -1.</summary>
    public int ColumnAt(double x) =>
        Days is { Count: > 0 } days && Bounds.Width > 0 && x >= 0 && x < Bounds.Width
            ? Math.Min(days.Count - 1, (int)(x / (Bounds.Width / days.Count)))
            : -1;

    // the whole strip answers the pointer, between the bars too, so a short or empty day still shows its tooltip
    bool ICustomHitTest.HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DaysProperty)
        {
            // a tip from the start, so the tooltip service opens one; the column under the pointer replaces it
            ToolTip.SetTip(this, Days is { Count: > 0 } days ? Total(days) : null);
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Days is { Count: > 0 } days && ColumnAt(e.GetPosition(this).X) is var column and >= 0)
        {
            ToolTip.SetTip(this, Describe(days[column]));
        }
    }

    private static string Total(IReadOnlyList<DayBar> days)
    {
        var calls = days.Sum(d => d.Calls);
        return (calls is 1 ? "1 call" : $"{calls} calls") + $" over {days.Count} days";
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 220 : availableSize.Width, 56);

    public override void Render(DrawingContext context)
    {
        if (Days is not { Count: > 0 } days)
        {
            return;
        }
        var most = Math.Max(1, days.Max(d => d.Calls));
        var column = Bounds.Width / days.Count;
        var width = Math.Min(22, column - 6);
        var height = Bounds.Height;
        var calls = Brush("Accent");
        var failed = Brush("Critical");
        var none = Brush("Axis");
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var x = i * column + (column - width) / 2;
            if (day.Calls is 0)
            {
                context.FillRectangle(none, new Rect(x, height - 2, width, 2));
                continue;
            }
            var bar = Math.Max(height * 0.06, day.Calls / (double)most * height);
            var bad = bar * day.Failed / day.Calls;
            context.FillRectangle(calls, new Rect(x, height - bar + bad, width, bar - bad), 2);
            if (bad > 0)
            {
                context.FillRectangle(failed, new Rect(x, height - bar, width, bad), 2);
            }
        }
    }
}

/// <summary>A part of a stacked day: its calls in a colour token, or what was skipped and so is no call.</summary>
public sealed record DaySegment(string Brush, int Calls, bool Skipped = false);

/// <summary>A day of a stacked strip: its parts from the bottom up, and what hovering its column says.</summary>
public sealed record StackedDay(IReadOnlyList<DaySegment> Segments, string Tip)
{
    /// <summary>The column's height: the calls and the skipped ones.</summary>
    public int Total => Segments.Sum(s => s.Calls);

    public int Calls => Segments.Where(s => !s.Skipped).Sum(s => s.Calls);
    public int Skipped => Total - Calls;
}

/// <summary>
/// A provider's calls per day stacked by result (TASK-0265): like <see cref="DayBars"/>, a column per day as high as its
/// calls against the busiest day, each result a band in its own colour; a day without calls is a short line. Hovering
/// a column shows its day's counts.
/// </summary>
public sealed class StackedDayBars : Chart, ICustomHitTest
{
    public static readonly StyledProperty<IReadOnlyList<StackedDay>?> DaysProperty = AvaloniaProperty.Register<
        StackedDayBars,
        IReadOnlyList<StackedDay>?
    >(nameof(Days));

    static StackedDayBars() => AffectsRender<StackedDayBars>(DaysProperty);

    public IReadOnlyList<StackedDay>? Days
    {
        get => GetValue(DaysProperty);
        set => SetValue(DaysProperty, value);
    }

    /// <summary>The column under <paramref name="x"/> (in the chart's own coordinates), or -1.</summary>
    public int ColumnAt(double x) =>
        Days is { Count: > 0 } days && Bounds.Width > 0 && x >= 0 && x < Bounds.Width
            ? Math.Min(days.Count - 1, (int)(x / (Bounds.Width / days.Count)))
            : -1;

    bool ICustomHitTest.HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DaysProperty)
        {
            ToolTip.SetTip(this, Days is { Count: > 0 } days ? Summary(days) : null);
        }
    }

    private static string Summary(IReadOnlyList<StackedDay> days)
    {
        var skipped = days.Sum(d => d.Skipped);
        return $"{days.Sum(d => d.Calls)} calls{(skipped > 0 ? $" and {skipped} skipped" : "")} over {days.Count} days";
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Days is { Count: > 0 } days && ColumnAt(e.GetPosition(this).X) is var column and >= 0)
        {
            ToolTip.SetTip(this, days[column].Tip);
        }
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 220 : availableSize.Width, 72);

    public override void Render(DrawingContext context)
    {
        if (Days is not { Count: > 0 } days)
        {
            return;
        }
        var most = Math.Max(1, days.Max(d => d.Total));
        var column = Bounds.Width / days.Count;
        var width = Math.Max(1, Math.Min(22, column - 2));
        var height = Bounds.Height;
        var none = Brush("Axis");
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var x = i * column + (column - width) / 2;
            var calls = day.Total;
            if (calls is 0)
            {
                context.FillRectangle(none, new Rect(x, height - 2, width, 2));
                continue;
            }
            var bar = Math.Max(height * 0.06, calls / (double)most * height);
            var bottom = height;
            foreach (var segment in day.Segments.Where(s => s.Calls > 0))
            {
                var part = bar * segment.Calls / calls;
                context.FillRectangle(Brush(segment.Brush), new Rect(x, bottom - part, width, part));
                bottom -= part;
            }
        }
    }
}

/// <summary>A small dot in a colour token (a ring's legend, the activity strip's key).</summary>
public sealed class Swatch : Chart
{
    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Swatch, string>(
        nameof(BrushKey),
        "Accent"
    );

    public static readonly StyledProperty<double> SizeProperty = AvaloniaProperty.Register<Swatch, double>(
        nameof(Size),
        10
    );

    static Swatch()
    {
        AffectsRender<Swatch>(BrushKeyProperty);
        AffectsMeasure<Swatch>(SizeProperty);
    }

    public string BrushKey
    {
        get => GetValue(BrushKeyProperty);
        set => SetValue(BrushKeyProperty, value);
    }

    public double Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    public override void Render(DrawingContext context) =>
        context.DrawEllipse(Brush(BrushKey), null, new Point(Size / 2, Size / 2), Size / 2, Size / 2);
}

/// <summary>A few dots in a colour token, one per thing that happened (the activity strip's changes, up to 4).</summary>
public sealed class Dots : Chart
{
    public static readonly StyledProperty<int> CountProperty = AvaloniaProperty.Register<Dots, int>(nameof(Count));

    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Dots, string>(
        nameof(BrushKey),
        "CDecision"
    );

    static Dots() => AffectsRender<Dots>(CountProperty, BrushKeyProperty);

    public int Count
    {
        get => GetValue(CountProperty);
        set => SetValue(CountProperty, value);
    }

    public string BrushKey
    {
        get => GetValue(BrushKeyProperty);
        set => SetValue(BrushKeyProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(4 * 7, 6);

    public override void Render(DrawingContext context)
    {
        var brush = Brush(BrushKey);
        var count = Math.Min(Count, 4);
        var start = (Bounds.Width - count * 7 + 1) / 2;
        for (var i = 0; i < count; i++)
        {
            context.DrawEllipse(brush, null, new Point(start + i * 7 + 3, 3), 3, 3);
        }
    }
}

/// <summary>A part of a stacked bar: its colour token and how much of the whole it is.</summary>
public sealed record BarSegment(string Brush, int Count);

/// <summary>
/// How a whole divides (app.js taskBar): one rounded bar, a segment per part as wide as its share, in order. The
/// legend beside it names the parts in words.
/// </summary>
public sealed class StackBar : Chart
{
    public static readonly StyledProperty<IReadOnlyList<BarSegment>?> SegmentsProperty = AvaloniaProperty.Register<
        StackBar,
        IReadOnlyList<BarSegment>?
    >(nameof(Segments));

    static StackBar() => AffectsRender<StackBar>(SegmentsProperty);

    public IReadOnlyList<BarSegment>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, 8);

    public override void Render(DrawingContext context)
    {
        var parts = (Segments ?? []).Where(s => s.Count > 0).ToArray();
        var total = parts.Sum(s => s.Count);
        var bounds = new Rect(Bounds.Size);
        using (context.PushClip(new RoundedRect(bounds, 4)))
        {
            context.FillRectangle(Brush("Grid"), bounds);
            var x = 0.0;
            foreach (var part in parts)
            {
                var width = Bounds.Width * part.Count / total;
                context.FillRectangle(Brush(part.Brush), new Rect(x, 0, width, Bounds.Height));
                x += width;
            }
        }
    }
}

/// <summary>A progress meter (app.js meter()): a track, filled as far as <see cref="Value"/> (0 to 1).</summary>
public sealed class Meter : Chart
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<Meter, double>(
        nameof(Value)
    );

    public static readonly StyledProperty<string> BrushKeyProperty = AvaloniaProperty.Register<Meter, string>(
        nameof(BrushKey),
        "Good"
    );

    static Meter() => AffectsRender<Meter>(ValueProperty, BrushKeyProperty);

    public string BrushKey
    {
        get => GetValue(BrushKeyProperty);
        set => SetValue(BrushKeyProperty, value);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(Math.Min(120, availableSize.Width), 6);

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(Brush("Grid"), bounds, 3);
        var value = Math.Clamp(Value, 0, 1);
        if (value > 0)
        {
            context.FillRectangle(Brush(BrushKey), new Rect(0, 0, Bounds.Width * value, Bounds.Height), 3);
        }
    }
}

/// <summary>A bin of the complexity chart: its range and how many functions fall in it.</summary>
public sealed record ComplexityBar(int From, int To, int Count);

/// <summary>A point of the hotspot chart: a file, how often it changed, its most complex function, and whether named.</summary>
public sealed record HotspotPoint(string Name, int Commits, int Complexity, bool Named);

/// <summary>What the complexity charts share: the level of a complexity against the thresholds, and drawn text.</summary>
public abstract class ThresholdChart : Chart
{
    public static readonly StyledProperty<int> NoteProperty = AvaloniaProperty.Register<ThresholdChart, int>(
        nameof(Note),
        11
    );
    public static readonly StyledProperty<int> WarnProperty = AvaloniaProperty.Register<ThresholdChart, int>(
        nameof(Warn),
        21
    );
    public static readonly StyledProperty<int> ProblemProperty = AvaloniaProperty.Register<ThresholdChart, int>(
        nameof(Problem),
        51
    );

    static ThresholdChart() => AffectsRender<ThresholdChart>(NoteProperty, WarnProperty, ProblemProperty);

    public int Note
    {
        get => GetValue(NoteProperty);
        set => SetValue(NoteProperty, value);
    }

    public int Warn
    {
        get => GetValue(WarnProperty);
        set => SetValue(WarnProperty, value);
    }

    public int Problem
    {
        get => GetValue(ProblemProperty);
        set => SetValue(ProblemProperty, value);
    }

    /// <summary>The colour token of a complexity: problem, warning, note, or below them.</summary>
    protected string Level(int complexity)
    {
        if (complexity >= Problem)
        {
            return "Critical";
        }
        if (complexity >= Warn)
        {
            return "Warning";
        }
        return complexity >= Note ? "Accent" : "Axis";
    }

    protected void Text(
        DrawingContext context,
        string text,
        Point at,
        string brush,
        bool right = false,
        bool center = false
    )
    {
        var formatted = new FormattedText(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            11,
            Brush(brush)
        );
        var x = at.X;
        if (right)
        {
            x -= formatted.Width;
        }
        else if (center)
        {
            x -= formatted.Width / 2;
        }
        context.DrawText(formatted, new Point(x, at.Y - formatted.Height));
    }
}

/// <summary>
/// How a language's functions spread over cyclomatic complexity (app.js complexityChart): a bar per bin on a
/// square-root scale with its count above it, and the note, warning and problem thresholds as lines. The table
/// beside it says the same in words.
/// </summary>
public sealed class ComplexityChart : ThresholdChart
{
    public static readonly StyledProperty<IReadOnlyList<ComplexityBar>?> BinsProperty = AvaloniaProperty.Register<
        ComplexityChart,
        IReadOnlyList<ComplexityBar>?
    >(nameof(Bins));

    public static readonly StyledProperty<int> BinWidthProperty = AvaloniaProperty.Register<ComplexityChart, int>(
        nameof(BinWidth),
        5
    );

    private const double Band = 30;
    private const double Plot = 120;
    private const double AxisHeight = 18;

    static ComplexityChart() => AffectsRender<ComplexityChart>(BinsProperty, BinWidthProperty);

    public IReadOnlyList<ComplexityBar>? Bins
    {
        get => GetValue(BinsProperty);
        set => SetValue(BinsProperty, value);
    }

    public int BinWidth
    {
        get => GetValue(BinWidthProperty);
        set => SetValue(BinWidthProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 720 : availableSize.Width, Band + Plot + AxisHeight);

    internal static IReadOnlyList<ComplexityBar> DisplayBins(
        IReadOnlyList<ComplexityBar> bins,
        int binWidth,
        int problem
    )
    {
        var width = Math.Max(1, binWidth);
        var target = (int)Math.Ceiling(Math.Max(0, problem) * 1.2 / width);
        if (bins.Count >= target)
        {
            return bins;
        }
        List<ComplexityBar> result = [.. bins];
        while (result.Count < target)
        {
            var from = result.Count is 0 ? 1 : result[^1].To + 1;
            result.Add(new ComplexityBar(from, from + width - 1, 0));
        }
        return result;
    }

    public override void Render(DrawingContext context)
    {
        if (Bins is null)
        {
            return;
        }
        var bins = DisplayBins(Bins, BinWidth, Problem);
        if (bins.Count is 0)
        {
            return;
        }
        var width = Bounds.Width;
        var bw = width / bins.Count;
        var top = Math.Max(1, bins.Max(b => b.Count));
        double Y(int count) =>
            Band + Plot - (count > 0 ? Math.Max(2, Math.Sqrt(count / (double)top) * (Plot - 14)) : 0);
        var every = Math.Max(1, (int)Math.Ceiling(bins.Count / 12.0));
        for (var i = 0; i < bins.Count; i++)
        {
            var bin = bins[i];
            var y = Y(bin.Count);
            context.FillRectangle(
                Brush(Level(bin.From)),
                new Rect((i * bw) + 1, y, Math.Max(bw - 2, 1), Band + Plot - y)
            );
            if (bin.Count > 0)
            {
                Text(
                    context,
                    bin.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    new Point((i * bw) + (bw / 2), y - 2),
                    "Ink2",
                    center: true
                );
            }
            if (i % every == 0)
            {
                Text(
                    context,
                    bin.From.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    new Point((i * bw) + 2, Band + Plot + AxisHeight),
                    "Muted"
                );
            }
        }
        var row = 0;
        var lastEnd = double.NegativeInfinity;
        foreach (
            var (value, name, brush) in new[]
            {
                (Note, "note", "Accent"),
                (Warn, "warning", "Warning"),
                (Problem, "problem", "Critical"),
            }
        )
        {
            if ((value - 1) / (double)BinWidth >= bins.Count)
            {
                continue;
            }
            var x = (value - 1) / (double)BinWidth * bw;
            context.DrawLine(
                new Pen(Brush(brush), 1.2, new DashStyle([4, 3], 0)),
                new Point(x, Band - 2),
                new Point(x, Band + Plot)
            );
            var label = $"{name} {value}";
            row = x < lastEnd ? row + 1 : 0;
            lastEnd = x + (label.Length * 6.2) + 6;
            Text(context, label, new Point(x + 3, Band - 4 - (row * 12)), "Ink2");
        }
        context.DrawLine(new Pen(Brush("Axis"), 1), new Point(0, Band + Plot), new Point(width, Band + Plot));
    }
}

/// <summary>
/// Changing files by how often they changed (across) and their most complex function (up) (app.js hotspotChart): top
/// right is complex code that keeps changing. The warning band is shaded and the worst few files are named.
/// </summary>
public sealed class HotspotChart : ThresholdChart
{
    internal const string WarningBandBrush = "Warning";
    internal const double WarningBandOpacity = 0.08;

    public static readonly StyledProperty<IReadOnlyList<HotspotPoint>?> PointsProperty = AvaloniaProperty.Register<
        HotspotChart,
        IReadOnlyList<HotspotPoint>?
    >(nameof(Points));

    private const double L = 34;
    private const double B = 26;
    private const double T = 10;
    private const double R = 10;

    static HotspotChart() => AffectsRender<HotspotChart>(PointsProperty);

    public IReadOnlyList<HotspotPoint>? Points
    {
        get => GetValue(PointsProperty);
        set => SetValue(PointsProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 640 : availableSize.Width, 220);

    public override void Render(DrawingContext context)
    {
        if (Points is not { Count: > 0 } points)
        {
            return;
        }
        var w = Bounds.Width;
        var h = Bounds.Height;
        var cmax = Math.Max(1, points.Max(p => p.Commits));
        var kmax = Math.Max(Problem + 5, points.Max(p => p.Complexity));
        double X(int c) => L + (c / (double)cmax * (w - L - R));
        double Y(int k) => h - B - (k / (double)kmax * (h - B - T));
        using (context.PushOpacity(WarningBandOpacity))
        {
            context.FillRectangle(Brush(WarningBandBrush), new Rect(L, T, w - L - R, Math.Max(0, Y(Warn) - T)));
        }
        context.DrawLine(
            new Pen(Brush("Warning"), 1, new DashStyle([4, 3], 0)),
            new Point(L, Y(Warn)),
            new Point(w - R, Y(Warn))
        );
        Text(context, $"warning {Warn}", new Point(w - R - 4, Y(Warn) - 3), "Muted", right: true);
        var axis = new Pen(Brush("Axis"), 1);
        context.DrawLine(axis, new Point(L, h - B), new Point(w - R, h - B));
        context.DrawLine(axis, new Point(L, T), new Point(L, h - B));
        Text(context, $"commits →  ({cmax} at most)", new Point(w - R, h - 4), "Muted", right: true);
        Text(context, "cx", new Point(4, T + 10), "Muted");
        foreach (var p in points)
        {
            var radius = p.Named ? 6 : 4.5;
            using (context.PushOpacity(0.75))
            {
                context.DrawEllipse(
                    Brush(Level(p.Complexity)),
                    new Pen(Brush("Surface"), 1.5),
                    new Point(X(p.Commits), Y(p.Complexity)),
                    radius,
                    radius
                );
            }
        }
        foreach (var p in points.Where(p => p.Named))
        {
            Text(context, p.Name, new Point(X(p.Commits) - 9, Y(p.Complexity) + 5), "Ink", right: true);
        }
    }
}
