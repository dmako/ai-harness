using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace Harness.Ui.Controls;

/// <summary>
/// A segmented single choice (style.css .seg's radiogroup) that always keeps one option chosen: Ctrl+click and
/// Ctrl+Space, which would leave a ListBox with none, choose the option instead. Unlike
/// <see cref="SelectionMode.AlwaysSelected"/> it never picks an option by itself while the bound value is still loading.
/// </summary>
public static class SingleChoice
{
    public static readonly AttachedProperty<bool> KeepOneProperty = AvaloniaProperty.RegisterAttached<ListBox, bool>(
        "KeepOne",
        typeof(SingleChoice)
    );

    static SingleChoice() =>
        KeepOneProperty.Changed.AddClassHandler<ListBox>(
            (list, change) =>
            {
                if (change.GetNewValue<bool>())
                {
                    list.AddHandler(InputElement.PointerPressedEvent, Pressed, RoutingStrategies.Tunnel);
                    list.AddHandler(InputElement.KeyDownEvent, KeyPressed, RoutingStrategies.Tunnel);
                }
                else
                {
                    list.RemoveHandler(InputElement.PointerPressedEvent, Pressed);
                    list.RemoveHandler(InputElement.KeyDownEvent, KeyPressed);
                }
            }
        );

    public static bool GetKeepOne(ListBox list) => list.GetValue(KeepOneProperty);

    public static void SetKeepOne(ListBox list, bool value) => list.SetValue(KeepOneProperty, value);

    private static void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (
            sender is ListBox list
            && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta))
            && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item
            && list.IndexFromContainer(item) is >= 0 and var index
        )
        {
            list.SelectedIndex = index;
            item.Focus(NavigationMethod.Pointer);
            e.Handled = true;
        }
    }

    private static void KeyPressed(object? sender, KeyEventArgs e)
    {
        if (
            sender is ListBox list
            && e.Key is Key.Space
            && e.KeyModifiers.HasFlag(KeyModifiers.Control)
            && (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { } item
            && list.IndexFromContainer(item) is >= 0 and var index
        )
        {
            list.SelectedIndex = index;
            e.Handled = true;
        }
    }
}
