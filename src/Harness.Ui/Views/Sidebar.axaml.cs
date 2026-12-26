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
/// The sidebar (<see cref="MainViewModel"/>). Its rows are placed by dragging them with the pointer (TASK-0262): a
/// workspace among the workspaces, a project among its workspace's members or among the projects outside workspaces,
/// a bar showing where it lands. A project dropped on another workspace (its row, or between its members) joins it, a
/// workspace's project dropped among the projects outside, or on the drop zone under PROJECTS, leaves it; the
/// workspace it would join is tinted. The dragged row is dimmed; a press that does not move is a click; Escape cancels
/// a drag. Alt+Up/Down moves the focused row one place.
/// </summary>
public sealed partial class Sidebar : UserControl
{
    /// <summary>How far the pointer moves before a press becomes a drag.</summary>
    public const double Threshold = 6;

    private Point _start;
    private Dragged? _pressed;
    private bool _dragging;
    private Control? _marked;
    private Control? _highlighted;
    private TopLevel? _top;

    /// <summary>What is dragged: a workspace (its block) or a project (its row) and the workspace it is in.</summary>
    private sealed record Dragged(object Item, string? Workspace, Control Visual);

    /// <summary>
    /// Where a drop lands: in workspace <paramref name="To"/> (null: outside workspaces) before
    /// <paramref name="Before"/> (null: last), shown by a bar on <paramref name="Mark"/> or by tinting
    /// <paramref name="Highlight"/>.
    /// </summary>
    private sealed record Drop(string? To, string? Before, Control? Mark, bool After, Control? Highlight);

    public Sidebar()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, Pressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, Moved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, Released, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, _) => Cancel(), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, Keyed, RoutingStrategies.Bubble);
        // Escape goes to whatever has focus, often nothing in the sidebar during a drag: listen at the window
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
    }

    private MainViewModel? Model => DataContext as MainViewModel;

    /// <summary>Whether a drag is under way (tests look at it).</summary>
    public bool Dragging => _dragging;

    /// <summary>The row or workspace a press or the focus is on, if it can be moved.</summary>
    private static Dragged? RowOf(Visual? source)
    {
        var link = source?.GetSelfAndVisualAncestors().OfType<AppLink>().FirstOrDefault();
        if (link is null)
        {
            return null;
        }
        var block = link.GetVisualAncestors().OfType<StackPanel>().FirstOrDefault(p => p.Classes.Contains("wsblock"));
        return link.DataContext switch
        {
            NavWorkspace workspace when link.Classes.Contains("ws") && block is not null => new(workspace, null, block),
            NavProject project => new(project, (block?.DataContext as NavWorkspace)?.Name, link),
            _ => null,
        };
    }

    private void Pressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || e.Source is not Visual source)
        {
            return;
        }
        _pressed = RowOf(source);
        _start = e.GetPosition(this);
        _dragging = false;
    }

    private void Moved(object? sender, PointerEventArgs e)
    {
        if (_pressed is not { } pressed)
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
            pressed.Visual.Classes.Add("dragged");
            OutsideDrop.IsVisible = pressed is { Item: NavProject, Workspace: not null };
        }
        Show(DropAt(at));
    }

    private void Escaped(object? sender, KeyEventArgs e)
    {
        if (e.Key is Key.Escape && _dragging)
        {
            e.Handled = true;
            Cancel();
        }
    }

    /// <summary>Where the dragged row lands if released at the point, if anywhere.</summary>
    private Drop? DropAt(Point point)
    {
        if (_pressed is not { } pressed || Model is not { } model)
        {
            return null;
        }
        var under = this.GetVisualsAt(point).SelectMany(v => v.GetSelfAndVisualAncestors()).OfType<Control>().ToArray();
        var block = under.OfType<StackPanel>().FirstOrDefault(p => p.Classes.Contains("wsblock"));
        var target = block?.DataContext as NavWorkspace;
        return pressed.Item is NavWorkspace workspace
            ? WorkspaceDrop(point, model, workspace, block, target)
            : ProjectDrop(point, model, pressed, (NavProject)pressed.Item, under, block, target);
    }

    /// <summary>A workspace dragged onto another workspace's block: before or after it.</summary>
    private Drop? WorkspaceDrop(
        Point point,
        MainViewModel model,
        NavWorkspace workspace,
        Control? block,
        NavWorkspace? target
    )
    {
        if (block is null || target is null || target.Name == workspace.Name)
        {
            return null;
        }
        var names = model.Workspaces.Select(w => w.Name).ToList();
        var after = Lower(point, block);
        var before = after ? Next(names, target.Name) : target.Name;
        return Unchanged(names, workspace.Name, before) ? null : new(null, before, block, after, null);
    }

    private Drop? ProjectDrop(
        Point point,
        MainViewModel model,
        Dragged pressed,
        NavProject project,
        Control[] under,
        Control? block,
        NavWorkspace? target
    )
    {
        var row = under.OfType<AppLink>().FirstOrDefault(l => l.DataContext is NavProject && !l.Classes.Contains("ws"));
        if (row?.DataContext is NavProject over)
        {
            return OverRowDrop(point, model, pressed, project, row, over, target);
        }
        if (target is not null)
        {
            return target.Name == pressed.Workspace || target.Members.Any(p => p.Id == project.Id)
                ? null
                : new(target.Name, null, null, false, block);
        }
        if (pressed.Workspace is not null && under.Any(c => c == OutsideDrop || c == ProjectsHead || c == ProjectList))
        {
            return new(null, null, null, false, OutsideDrop);
        }
        return null;
    }

    /// <summary>A project dragged onto another project's row: before or after it, in its workspace or outside.</summary>
    private Drop? OverRowDrop(
        Point point,
        MainViewModel model,
        Dragged pressed,
        NavProject project,
        AppLink row,
        NavProject over,
        NavWorkspace? target
    )
    {
        if (over.Id == project.Id)
        {
            return null;
        }
        var to = target?.Name;
        var ids = (target?.Members ?? (IEnumerable<NavProject>)model.Outside).Select(p => p.Id).ToList();
        var after = Lower(point, row);
        var before = after ? Next(ids, over.Id) : over.Id;
        if (to == pressed.Workspace && Unchanged(ids, project.Id, before))
        {
            return null;
        }
        // a project another workspace already holds is not added again
        if (to != pressed.Workspace && target?.Members.Any(p => p.Id == project.Id) is true)
        {
            return null;
        }
        return new(to, before, row, after, null);
    }

    private bool Lower(Point point, Control target) =>
        (this.TranslatePoint(point, target) ?? default).Y > target.Bounds.Height / 2;

    /// <summary>The one after <paramref name="id"/> in the list, null when it is the last.</summary>
    private static string? Next(List<string> ids, string id)
    {
        var at = ids.IndexOf(id);
        return at >= 0 && at + 1 < ids.Count ? ids[at + 1] : null;
    }

    private static bool Unchanged(List<string> ids, string id, string? before) =>
        SidebarOrdering.Place(ids, id, before).SequenceEqual(ids);

    /// <summary>Shows where the drop lands: a bar on one row, or one workspace tinted; nothing for no drop.</summary>
    private void Show(Drop? drop)
    {
        if (
            drop?.Mark != _marked
            || (drop?.Mark is { } same && AdornerLayer.GetAdorner(same) is DropMarker m && m.After != drop.After)
        )
        {
            if (_marked is not null)
            {
                AdornerLayer.SetAdorner(_marked, null);
            }
            _marked = drop?.Mark;
            if (_marked is not null)
            {
                AdornerLayer.SetAdorner(_marked, new DropMarker(drop!.After, 0));
            }
        }
        if (drop?.Highlight != _highlighted)
        {
            _highlighted?.Classes.Remove("droptarget");
            _highlighted = drop?.Highlight;
            _highlighted?.Classes.Add("droptarget");
        }
    }

    /// <summary>Ends a drag without a drop: no bar, nothing tinted or dimmed, no drop zone.</summary>
    private void Cancel()
    {
        _pressed?.Visual.Classes.Remove("dragged");
        _pressed = null;
        _dragging = false;
        Show(null);
        OutsideDrop.IsVisible = false;
    }

    private async void Released(object? sender, PointerReleasedEventArgs e)
    {
        var pressed = _pressed;
        var dragging = _dragging;
        var drop = dragging ? DropAt(e.GetPosition(this)) : null;
        Cancel();
        if (!dragging || pressed is null || Model is not { } model)
        {
            return;
        }
        // the drop is the drag's: no click on what it was released over
        e.Handled = true;
        if (drop is null)
        {
            return;
        }
        switch (pressed.Item)
        {
            case NavWorkspace workspace:
                await model.MoveWorkspaceAsync(workspace.Name, drop.Before);
                break;
            case NavProject project:
                await model.MoveProjectAsync(project.Id, pressed.Workspace, drop.To, drop.Before);
                break;
        }
    }

    /// <summary>Alt+Up/Down: the focused row one place up or down in its list, keeping the focus on it.</summary>
    private async void Keyed(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.Alt || e.Key is not (Key.Up or Key.Down) || Model is not { } model)
        {
            return;
        }
        if (RowOf(e.Source as Visual) is not { } row)
        {
            return;
        }
        e.Handled = true;
        await model.MoveByAsync(row.Item, row.Workspace, e.Key is Key.Up ? -1 : 1);
        Refocus(row);
    }

    /// <summary>After a move the row may be a new control: the focus goes back to the row of the same item.</summary>
    private void Refocus(Dragged row)
    {
        var link = this.GetVisualDescendants()
            .OfType<AppLink>()
            .FirstOrDefault(l =>
                (row.Item, l.DataContext) switch
                {
                    (NavWorkspace a, NavWorkspace b) => l.Classes.Contains("ws") && a.Name == b.Name,
                    (NavProject a, NavProject b) => a.Id == b.Id
                        && (
                            l.GetVisualAncestors()
                                .OfType<StackPanel>()
                                .FirstOrDefault(p => p.Classes.Contains("wsblock"))
                                ?.DataContext as NavWorkspace
                        )?.Name == row.Workspace,
                    _ => false,
                }
            );
        link?.Focus(NavigationMethod.Directional);
    }
}
