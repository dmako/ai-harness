using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>
/// A memory type's group of cards (<see cref="MemoryGroup"/>). Its cards are virtualized, so the cards out of view do
/// not exist and Tab alone would skip them: Tab from a card's last control (Shift+Tab from its first) brings the next
/// (previous) card into view, which builds it, and focuses its first (last) control, so the keyboard goes through the
/// whole group. Within a card Tab moves as usual, and past the group's ends it leaves the group as usual.
/// </summary>
public sealed partial class MemoryGroupView : UserControl
{
    public MemoryGroupView()
    {
        InitializeComponent();
        Cards.AddHandler(KeyDownEvent, Tabbed, RoutingStrategies.Tunnel);
    }

    private void Tabbed(object? sender, KeyEventArgs e)
    {
        if (
            e.Key is not Key.Tab
            || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not Control focused
            || focused.FindAncestorOfType<MemoryCardView>(includeSelf: true)
                is not { DataContext: MemoryCard card } view
        )
        {
            return;
        }
        var back = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var stops = Stops(view);
        var at = stops.IndexOf(focused);
        if (at < 0 || (back ? at > 0 : at < stops.Count - 1))
        {
            return;
        }
        var next = Cards.Items.IndexOf(card) + (back ? -1 : 1);
        if (next < 0 || next >= Cards.ItemCount)
        {
            return;
        }
        Cards.ScrollIntoView(next);
        Cards.UpdateLayout();
        if (Cards.ContainerFromIndex(next) is { } container && Stops(container) is { Count: > 0 } targets)
        {
            (back ? targets[^1] : targets[0]).Focus(NavigationMethod.Tab);
            e.Handled = true;
        }
    }

    /// <summary>The controls Tab stops at within <paramref name="root"/>, in their order.</summary>
    private static List<Control> Stops(Control root) =>
        [
            .. root.GetVisualDescendants()
                .OfType<Control>()
                .Where(c => c.Focusable && c.IsTabStop && c.IsEffectivelyVisible && c.IsEffectivelyEnabled),
        ];
}
