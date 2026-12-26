using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;

namespace Harness.Ui.Controls;

/// <summary>What a pointer resting on something may soon open: it starts reading ahead, and stops once disposed.</summary>
public interface IHoverIntent
{
    /// <summary>Starts reading what opening <paramref name="parameter"/> needs; null when there is nothing to read.</summary>
    IDisposable? Intend(object? parameter);
}

/// <summary>
/// A mouse resting on a control for <see cref="Delay"/> (a Board card, a task row) tells <c>HoverIntent.Target</c> what
/// it may open (<c>HoverIntent.Parameter</c>), so a click finds it read already (TASK-0019); leaving before the
/// click drops what is still being read. A pointer passing over does nothing, and touch has no hover.
/// </summary>
public sealed class HoverIntent : AvaloniaObject
{
    public static readonly AttachedProperty<IHoverIntent?> TargetProperty = AvaloniaProperty.RegisterAttached<
        HoverIntent,
        Control,
        IHoverIntent?
    >("Target");

    public static readonly AttachedProperty<object?> ParameterProperty = AvaloniaProperty.RegisterAttached<
        HoverIntent,
        Control,
        object?
    >("Parameter");

    private static readonly AttachedProperty<Pending?> PendingProperty = AvaloniaProperty.RegisterAttached<
        HoverIntent,
        Control,
        Pending?
    >("Pending");

    /// <summary>How long the pointer rests before reading starts (a pass along the cards reads nothing).</summary>
    public static TimeSpan Delay { get; set; } = TimeSpan.FromMilliseconds(150);

    static HoverIntent() =>
        TargetProperty.Changed.AddClassHandler<Control>(
            (control, e) =>
            {
                control.PointerEntered -= Entered;
                control.PointerExited -= Exited;
                control.DetachedFromVisualTree -= Detached;
                if (e.NewValue is not null)
                {
                    control.PointerEntered += Entered;
                    control.PointerExited += Exited;
                    control.DetachedFromVisualTree += Detached;
                }
            }
        );

    private HoverIntent() { }

    public static IHoverIntent? GetTarget(Control control) => control.GetValue(TargetProperty);

    public static void SetTarget(Control control, IHoverIntent? value) => control.SetValue(TargetProperty, value);

    public static object? GetParameter(Control control) => control.GetValue(ParameterProperty);

    public static void SetParameter(Control control, object? value) => control.SetValue(ParameterProperty, value);

    private static void Entered(object? sender, PointerEventArgs e)
    {
        if (sender is not Control control || e.Pointer.Type is not PointerType.Mouse)
        {
            return;
        }
        Stop(control);
        var pending = new Pending();
        pending.Timer = DispatcherTimer.RunOnce(
            () => pending.Read = GetTarget(control)?.Intend(GetParameter(control)),
            Delay
        );
        control.SetValue(PendingProperty, pending);
    }

    private static void Exited(object? sender, PointerEventArgs e)
    {
        if (sender is Control control)
        {
            Stop(control);
        }
    }

    private static void Detached(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (sender is Control control)
        {
            Stop(control);
        }
    }

    private static void Stop(Control control)
    {
        if (control.GetValue(PendingProperty) is { } pending)
        {
            pending.Timer?.Dispose();
            pending.Read?.Dispose();
            control.ClearValue(PendingProperty);
        }
    }

    private sealed class Pending
    {
        public IDisposable? Timer { get; set; }
        public IDisposable? Read { get; set; }
    }
}
