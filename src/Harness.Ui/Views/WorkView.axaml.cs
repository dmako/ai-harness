using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>
/// A project's Work (<see cref="WorkViewModel"/>). Dragging with the pointer (app.js draggableTask, dropZone,
/// bpDraggable): a task row (drag-task) dropped on another blueprint's group, or on a chip of the Move to strip,
/// moves the task there; a blueprint's card or group header (drag-blueprint) dropped on another one
/// (drop-blueprint) is placed before or after it, by which half it lands on, and while it is dragged a
/// <see cref="DropMarker"/> shows that place. While a task is dragged, the target it would move to under the pointer
/// (not its own blueprint) is highlighted (droptarget, TASK-0253). A press that does not move is a click; Escape
/// cancels a drag.
/// </summary>
public sealed partial class WorkView : UserControl
{
    /// <summary>How far the pointer moves before a press becomes a drag.</summary>
    public const double Threshold = 6;

    private Point _start;
    private object? _dragged;
    private bool _dragging;
    private Control? _marked;
    private Control? _highlighted;
    private TopLevel? _top;

    /// <summary>The blueprint the dragged task is in now: no target for it.</summary>
    private string? _from;

    public WorkView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => Classes.Set("compact", e.NewSize.Width < 600);
        AddHandler(PointerPressedEvent, Pressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, Moved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, Released, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, _) => Cancel(), RoutingStrategies.Bubble, handledEventsToo: true);
        // Escape goes to whatever has focus, often nothing inside Work during a drag: listen at the window
        AttachedToVisualTree += (_, _) =>
        {
            _top = TopLevel.GetTopLevel(this);
            _top?.AddHandler(KeyDownEvent, Escaped, RoutingStrategies.Tunnel);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _top?.RemoveHandler(KeyDownEvent, Escaped);
            _top = null;
        };
        PointerExited += (_, _) => Highlight(null);
    }

    private WorkPlan? Plan => (DataContext as WorkViewModel)?.Plan;

    private static string? IdOf(object? item) =>
        item switch
        {
            TaskGroup group => group.Id,
            BlueprintCard card => card.Id,
            _ => null,
        };

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        // a click on a control inside the handle (an arrow, Edit, Delete) is that control's, never a drag
        var handle = source
            .GetSelfAndVisualAncestors()
            .OfType<Control>()
            .FirstOrDefault(c => c.Classes.Contains("drag-task") || c.Classes.Contains("drag-blueprint"));
        var inner = source.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault();
        if (handle is null || (inner is not null && inner.Classes.Contains("icon")))
        {
            _dragged = null;
            return;
        }
        _dragged = handle.DataContext switch
        {
            TaskRow row => row,
            BlueprintCard card when card.HasBlueprint => card,
            TaskGroup group when group.Movable => group,
            _ => null,
        };
        _from =
            _dragged is TaskRow
                ? IdOf(
                    handle
                        .GetVisualAncestors()
                        .OfType<Control>()
                        .FirstOrDefault(c => c.Classes.Contains("drop-blueprint"))
                        ?.DataContext
                )
                : null;
        _start = e.GetPosition(this);
        _dragging = false;
    }

    private void Moved(object? sender, PointerEventArgs e)
    {
        if (_dragged is null)
        {
            return;
        }
        var at = e.GetPosition(this);
        if (!_dragging)
        {
            if (Math.Abs(at.X - _start.X) + Math.Abs(at.Y - _start.Y) < Threshold)
            {
                return;
            }
            _dragging = true;
            if (_dragged is TaskRow)
            {
                DropStrip.IsVisible = true;
            }
            Classes.Add("dragging");
            if (this.FindDescendantOfType<StackPanel>() is { } root)
            {
                root.Classes.Add("dragging");
            }
        }
        if (_dragged is BlueprintCard or TaskGroup)
        {
            var place = Placement(at);
            Mark(place?.Target, place?.After ?? false);
        }
        else if (_dragged is TaskRow)
        {
            Highlight(TaskTargetAt(at));
        }
    }

    /// <summary>Where the dragged task would move if released at the point: a blueprint other than its own.</summary>
    private Control? TaskTargetAt(Point point) =>
        TargetAt(point) is { } target && IdOf(target.DataContext) is { } id && id != _from ? target : null;

    /// <summary>Highlights the target (or none) the dragged task would move to; one target at a time.</summary>
    private void Highlight(Control? target)
    {
        if (target == _highlighted)
        {
            return;
        }
        _highlighted?.Classes.Remove("droptarget");
        _highlighted = target;
        target?.Classes.Add("droptarget");
    }

    private void Escaped(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape && _dragging)
        {
            e.Handled = true;
            Cancel();
        }
    }

    /// <summary>The drop-blueprint target under the point, if any.</summary>
    private Control? TargetAt(Point point) =>
        this.GetVisualsAt(point)
            .SelectMany(v => v.GetSelfAndVisualAncestors())
            .OfType<Control>()
            .FirstOrDefault(c => c.Classes.Contains("drop-blueprint"));

    /// <summary>
    /// Where the dragged blueprint lands if released at the point: another blueprint's card or group, before it in
    /// its upper half, after it in its lower half (both lists stack vertically); never itself or "no blueprint".
    /// </summary>
    private (Control Target, string Id, bool After)? Placement(Point point)
    {
        var target = TargetAt(point);
        if (target?.DataContext is not (BlueprintCard or TaskGroup) || IdOf(target.DataContext) is not { } id)
        {
            return null;
        }
        if (id is "—" || id == IdOf(_dragged))
        {
            return null;
        }
        var local = this.TranslatePoint(point, target) ?? default;
        return (target, id, local.Y > target.Bounds.Height / 2);
    }

    /// <summary>Marks the target (or none) with a bar on the side the blueprint lands; one target at a time.</summary>
    private void Mark(Control? target, bool after)
    {
        if (
            target is not null
            && target == _marked
            && AdornerLayer.GetAdorner(target) is DropMarker marker
            && marker.After == after
        )
        {
            return;
        }
        if (_marked is not null)
        {
            AdornerLayer.SetAdorner(_marked, null);
        }
        _marked = target;
        if (target is not null)
        {
            AdornerLayer.SetAdorner(target, new DropMarker(after));
        }
    }

    /// <summary>Ends a drag without a drop: no mark, no Move to strip, nothing outlined.</summary>
    private void Cancel()
    {
        _dragged = null;
        _dragging = false;
        _from = null;
        Mark(null, false);
        Highlight(null);
        DropStrip.IsVisible = false;
        Classes.Remove("dragging");
        if (this.FindDescendantOfType<StackPanel>() is { } root)
        {
            root.Classes.Remove("dragging");
        }
    }

    private async void Released(object? sender, PointerReleasedEventArgs e)
    {
        var dragged = _dragged;
        var dragging = _dragging;
        // what it lands on, before the Move to strip goes away
        var point = e.GetPosition(this);
        var target = dragging ? TaskTargetAt(point) : null;
        var place = dragging && dragged is BlueprintCard or TaskGroup ? Placement(point) : null;
        Cancel();
        if (!dragging || dragged is null || Plan is not { } plan)
        {
            return;
        }
        // the drop is the drag's: no click on what it was released over
        e.Handled = true;
        switch (dragged)
        {
            case TaskRow row when IdOf(target?.DataContext) is { } id:
                await plan.MoveTaskAsync(row.Id, id);
                break;
            case BlueprintCard or TaskGroup when place is { } p:
                await plan.PlaceAsync(IdOf(dragged)!, p.Id, p.After);
                break;
        }
    }
}
