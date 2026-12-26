using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Harness.Ui.Controls;

/// <summary>
/// A graph node's outline as style.css draws <c>.anode</c>: <c>border: 1px solid var(--border); border-left: 3px solid
/// &lt;role&gt;; border-radius: var(--radius-md)</c>. The 3 px left edge in its own colour is the node's edge itself,
/// following the rounded corners, and the other three sides are a 1 px line in <see cref="Edge"/>; <see cref="Ring"/>
/// is a 1 px line just outside (CSS <c>box-shadow: 0 0 0 1px</c>, the selected node or a hub). Like CSS, the
/// background runs under the border, so a translucent edge is drawn over it.
/// </summary>
public sealed class NodeFrame : Decorator
{
    /// <summary>The left edge's width (CSS border-left: 3px).</summary>
    public const double StripeWidth = 3;

    /// <summary>The other sides' width (CSS border: 1px).</summary>
    public const double EdgeWidth = 1;

    public static readonly StyledProperty<IBrush?> BackgroundProperty = AvaloniaProperty.Register<NodeFrame, IBrush?>(
        nameof(Background)
    );
    public static readonly StyledProperty<IBrush?> EdgeProperty = AvaloniaProperty.Register<NodeFrame, IBrush?>(
        nameof(Edge)
    );
    public static readonly StyledProperty<IBrush?> StripeProperty = AvaloniaProperty.Register<NodeFrame, IBrush?>(
        nameof(Stripe)
    );
    public static readonly StyledProperty<IBrush?> RingProperty = AvaloniaProperty.Register<NodeFrame, IBrush?>(
        nameof(Ring)
    );
    public static readonly StyledProperty<double> RadiusProperty = AvaloniaProperty.Register<NodeFrame, double>(
        nameof(Radius),
        8
    );

    static NodeFrame() =>
        AffectsRender<NodeFrame>(BackgroundProperty, EdgeProperty, StripeProperty, RingProperty, RadiusProperty);

    /// <summary>The fill under the content and the border (opaque: the inside is filled with it again over the edge).</summary>
    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    /// <summary>The top, right and bottom line.</summary>
    public IBrush? Edge
    {
        get => GetValue(EdgeProperty);
        set => SetValue(EdgeProperty, value);
    }

    /// <summary>The 3 px left edge: the node's role or kind.</summary>
    public IBrush? Stripe
    {
        get => GetValue(StripeProperty);
        set => SetValue(StripeProperty, value);
    }

    /// <summary>A 1 px line just outside the outline, or none.</summary>
    public IBrush? Ring
    {
        get => GetValue(RingProperty);
        set => SetValue(RingProperty, value);
    }

    /// <summary>The outer corner radius.</summary>
    public double Radius
    {
        get => GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    private static readonly Thickness Border = new(StripeWidth, EdgeWidth, EdgeWidth, EdgeWidth);

    protected override Size MeasureOverride(Size availableSize)
    {
        var inset = Border + Padding;
        if (Child is null)
        {
            return new Size(inset.Left + inset.Right, inset.Top + inset.Bottom);
        }
        Child.Measure(availableSize.Deflate(inset));
        return Child.DesiredSize.Inflate(inset);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Child?.Arrange(new Rect(finalSize).Deflate(Border + Padding));
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= StripeWidth + EdgeWidth || bounds.Height <= 2 * EdgeWidth)
        {
            return;
        }
        var radius = Radius;
        var outer = new RoundedRect(bounds, radius);
        using (context.PushClip(outer))
        {
            if (Background is { } background)
            {
                context.FillRectangle(background, bounds);
            }
            if (Edge is { } edge)
            {
                context.FillRectangle(edge, bounds);
            }
            if (Stripe is { } stripe)
            {
                context.FillRectangle(stripe, new Rect(0, 0, StripeWidth, bounds.Height));
            }
            // the inside again: CSS's padding box, its corners the outer ones less the border
            var inner = bounds.Deflate(Border);
            var left = new Vector(Math.Max(0, radius - StripeWidth), Math.Max(0, radius - EdgeWidth));
            var right = new Vector(Math.Max(0, radius - EdgeWidth), Math.Max(0, radius - EdgeWidth));
            if (Background is { } fill)
            {
                context.DrawRectangle(fill, null, new RoundedRect(inner, left, right, right, left));
            }
        }
        if (Ring is { } ring)
        {
            var half = EdgeWidth / 2;
            context.DrawRectangle(null, new Pen(ring, EdgeWidth), new RoundedRect(bounds.Inflate(half), radius + half));
        }
    }
}
