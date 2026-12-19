using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace Harness.Ui.Controls;

/// <summary>
/// Where a dragged blueprint lands (app.js bpDraggable, style.css <c>.bpdrop-before</c> / <c>.bpdrop-after</c>): a
/// 3 px Accent bar adorning the target, above it or below it, in the middle of the gap to its neighbour. An adorner, so
/// marking a target never moves the layout. Styled in Work.axaml.
/// </summary>
public sealed class DropMarker : Border
{
    /// <summary>The bar's height.</summary>
    public const double Thickness = 3;

    /// <summary>The gap between stacked blueprints (the lists' StackPanel Spacing) the bar sits in.</summary>
    public const double Gap = 12;

    /// <param name="after">Below the target, else above it.</param>
    /// <param name="gap">The gap between the stacked targets the bar sits in (the sidebar's rows have none).</param>
    public DropMarker(bool after, double gap = Gap)
    {
        After = after;
        IsHitTestVisible = false;
        Height = Thickness;
        VerticalAlignment = after ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        var outside = -(gap + Thickness) / 2;
        Margin = after ? new Thickness(0, 0, 0, outside) : new Thickness(0, outside, 0, 0);
        // drawn outside the target: the adorner layer must not clip it to the target's bounds
        AdornerLayer.SetIsClipEnabled(this, false);
    }

    /// <summary>Below the target (the blueprint lands after it); otherwise above it.</summary>
    public bool After { get; }
}
