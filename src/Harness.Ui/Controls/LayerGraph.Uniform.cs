using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Harness.Ui.Controls;

/// <summary>
/// The graph with nodes of one size, for hundreds of them (TASK-0306): where each node goes follows from the width
/// alone, so only the nodes in view are built, a few at a time, and those scrolled away are used again for others. The
/// lines are drawn between places, whether a node is built or not. The graph is one stop for Tab, as only some nodes
/// exist; the arrow keys, Home and End go from node to node and bring them into view.
/// </summary>
public sealed partial class LayerGraph
{
    /// <summary>The least width of a node; 0 (the default) sizes each node by its words and builds them all.</summary>
    public static readonly StyledProperty<double> NodeWidthProperty = AvaloniaProperty.Register<LayerGraph, double>(
        nameof(NodeWidth)
    );

    /// <summary>A uniform node's height: two lines of text.</summary>
    public const double NodeHeight = 60;

    /// <summary>Narrower than this, a row's label is above its nodes, so that two of them fit beside each other.</summary>
    private const double Stacked = 520;

    private const double StackedLabel = 22;

    /// <summary>A uniform node's height where nodes have a third line.</summary>
    private const double TallNode = 78;

    /// <summary>Nodes wider than this say more than a name: on a phone they get the whole width, and more elsewhere.</summary>
    private const double Wordy = 200;

    /// <summary>Room for a row's label beside its nodes, wide enough for "Configuration".</summary>
    private const double UniformLabel = 104;

    /// <summary>Nodes grow up to this to fill the width.</summary>
    private const double WidestNode = 240;

    /// <summary>Built before anything is known of what is in view.</summary>
    private const double FirstView = 700;

    /// <summary>Built beyond the view, so that a small scroll shows them at once.</summary>
    private const double Ahead = TallNode + Gap;

    /// <summary>Nodes built in one go. One costs about 15 ms in the browser; the rest follow after input.</summary>
    private const int AtOnce = 8;

    private readonly List<Slot> _slots = [];
    private readonly Dictionary<string, int> _slotOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UniformNode> _built = new(StringComparer.Ordinal);
    private readonly Stack<UniformNode> _spare = [];
    private readonly List<(TextBlock Label, Border? Band, Rect Place)> _bands = [];
    private double _width;
    private double _height;
    private Rect? _view;
    private bool _more;

    /// <summary>The node Tab goes to: the one last focused or chosen, while it is built.</summary>
    private string? _stop;

    /// <summary>The least width of a node; 0 sizes each by its words.</summary>
    public double NodeWidth
    {
        get => GetValue(NodeWidthProperty);
        set => SetValue(NodeWidthProperty, value);
    }

    private bool IsUniform => NodeWidth > 0;

    private bool IsStacked => IsUniform && _width < Stacked;

    /// <summary>How many nodes are built now (for tests): those in view, not all.</summary>
    public int BuiltNodes => _nodes.Count;

    /// <summary>Brings the node into view, builds it when it is not and focuses it when asked to.</summary>
    public void Reveal(string id, bool focus = false)
    {
        if (!IsUniform || !_slotOf.TryGetValue(id, out var index))
        {
            return;
        }
        var place = _slots[index].Place;
        this.BringIntoView(place.Inflate(new Thickness(0, Gap)));
        if (!focus)
        {
            return;
        }
        if (!_built.TryGetValue(id, out var node))
        {
            node = Take(_slots[index].Node);
            node.Button.Measure(place.Size);
            node.Button.Arrange(place);
        }
        SetStop(id);
        node.Button.Focus(NavigationMethod.Directional);
    }

    private Rect? PlaceOf(string id)
    {
        if (IsUniform)
        {
            return _slotOf.TryGetValue(id, out var index) ? _slots[index].Place : null;
        }
        return _nodes.TryGetValue(id, out var node) ? node.Bounds : null;
    }

    private void BuildUniform()
    {
        var rows = Rows ?? [];
        if (!Children.Contains(_lines))
        {
            Children.Insert(0, _lines);
        }
        foreach (var (label, band, _) in _bands)
        {
            Children.Remove(label);
            if (band is not null)
            {
                Children.Remove(band);
            }
        }
        _bands.Clear();
        foreach (var row in rows)
        {
            Border? band = null;
            if (row.Highlight)
            {
                band = new Border { Classes = { "layer-band" }, IsHitTestVisible = false };
                Children.Insert(0, band);
            }
            var label = new TextBlock
            {
                Text = row.Label,
                Classes = { "muted", "small" },
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Top,
            };
            Children.Add(label);
            _bands.Add((label, band, default));
        }
        _width = 0;
        // a node that is still there keeps its control, and with it the focus
        var wanted = rows.SelectMany(row => row.Nodes)
            .GroupBy(node => node.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        foreach (var (id, node) in _built.ToArray())
        {
            if (wanted.TryGetValue(id, out var data))
            {
                node.Show(data);
            }
            else
            {
                Release(id, node);
            }
        }
        InvalidateMeasure();
        Mark();
    }

    /// <summary>Where every node goes for this width.</summary>
    private void Lay(double width)
    {
        _slots.Clear();
        _slotOf.Clear();
        _width = width;
        var stacked = width < Stacked;
        var left = stacked ? 0 : UniformLabel;
        var room = Math.Max(80, width - left);
        var least = Math.Min(room, stacked && NodeWidth <= Wordy ? Math.Min(NodeWidth, (room - Gap) / 2) : NodeWidth);
        var columns = Math.Max(1, (int)((room + Gap) / (least + Gap)));
        var wide = stacked ? room : NodeWidth * 1.4;
        var widest = NodeWidth > Wordy ? Math.Max(WidestNode, wide) : WidestNode;
        var height = (Rows ?? []).Any(row => row.Nodes.Any(node => node.Detail is not null)) ? TallNode : NodeHeight;
        var size = new Size(Math.Min(Math.Max(least, widest), (room - ((columns - 1) * Gap)) / columns), height);
        var y = 0.0;
        var at = 0;
        foreach (var nodes in (Rows ?? []).Select(row => row.Nodes))
        {
            var top = y;
            y += stacked ? StackedLabel : 0;
            var lines = (nodes.Count + columns - 1) / columns;
            for (var i = 0; i < nodes.Count; i++)
            {
                var (line, column) = (i / columns, i % columns);
                // a row that is not full is centred, as in the graph of few nodes
                var inLine = line == lines - 1 ? nodes.Count - (line * columns) : columns;
                var used = (inLine * (size.Width + Gap)) - Gap;
                var start = left + (lines is 1 && !stacked ? Math.Max(0, (room - used) / 2) : 0);
                var place = new Rect(
                    new Point(start + (column * (size.Width + Gap)), y + (line * (height + Gap))),
                    size
                );
                if (_slotOf.TryAdd(nodes[i].Id, _slots.Count))
                {
                    _slots.Add(new Slot(nodes[i], place));
                }
            }
            y += Math.Max(height, (lines * (height + Gap)) - Gap);
            _bands[at] = _bands[at] with { Place = new Rect(0, top, width, y - top) };
            at++;
            y += RowGap;
        }
        _height = Math.Max(0, y - RowGap);
    }

    private Size MeasureUniform(double width)
    {
        // a scroll bar's comings and goings change the width by nothing that matters
        if (Math.Abs(width - _width) > 0.5)
        {
            Lay(width);
        }
        foreach (var (label, band, place) in _bands)
        {
            label.Measure(new Size(width < Stacked ? width : UniformLabel, double.PositiveInfinity));
            band?.Measure(place.Size);
        }
        Realize();
        foreach (var (id, node) in _built)
        {
            node.Button.Measure(_slots[_slotOf[id]].Place.Size);
        }
        return new Size(width, _height);
    }

    private void ArrangeUniform(Size size)
    {
        foreach (var (label, band, place) in _bands)
        {
            var (top, wide) = _width < Stacked ? (0, _width) : (6, UniformLabel);
            label.Arrange(new Rect(place.X, place.Y + top, wide, label.DesiredSize.Height));
            band?.Arrange(place);
        }
        foreach (var (id, node) in _built)
        {
            node.Button.Arrange(_slots[_slotOf[id]].Place);
        }
        _lines.Arrange(new Rect(size));
        _lines.InvalidateVisual();
    }

    /// <summary>Builds the nodes in view, at most <see cref="AtOnce"/> new ones; the others follow.</summary>
    private void Realize()
    {
        var view = (_view ?? new Rect(0, 0, _width, FirstView)).Inflate(new Thickness(0, Ahead));
        // both in order from the top, so what is in view is one run of a few rows
        var wanted = _slots.Where(slot => slot.Place.Intersects(view)).ToArray();
        var ids = wanted.Select(slot => slot.Node.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, node) in _built.ToArray())
        {
            if (!ids.Contains(id) && !node.Button.IsKeyboardFocusWithin)
            {
                Release(id, node);
            }
        }
        var made = 0;
        _more = false;
        foreach (var slot in wanted.Where(slot => !_built.ContainsKey(slot.Node.Id)))
        {
            // used again, a node costs little; a new one is what takes time
            if (_spare.Count is 0 && made++ >= AtOnce)
            {
                _more = true;
                break;
            }
            Take(slot.Node);
        }
        if (_stop is null || !_built.ContainsKey(_stop))
        {
            SetStop(wanted.Select(slot => slot.Node.Id).FirstOrDefault(_built.ContainsKey));
        }
        if (_more)
        {
            Dispatcher.UIThread.Post(InvalidateMeasure, DispatcherPriority.Background);
        }
    }

    private UniformNode Take(GraphNode data)
    {
        var node = _spare.Count > 0 ? _spare.Pop() : Create();
        node.Show(data);
        node.Button.IsVisible = true;
        node.Button.IsTabStop = false;
        _built[data.Id] = node;
        _nodes[data.Id] = node.Button;
        MarkNode(data.Id, node.Button);
        return node;
    }

    private void Release(string id, UniformNode node)
    {
        _built.Remove(id);
        _nodes.Remove(id);
        // kept in the tree: put in again, it would be styled anew
        node.Button.IsVisible = false;
        _spare.Push(node);
        if (_hover == id)
        {
            _hover = null;
        }
    }

    private UniformNode Create()
    {
        var node = new UniformNode();
        node.Button.Click += (_, _) =>
        {
            SetStop(node.Id);
            Selected = Selected == node.Id ? null : node.Id;
        };
        node.Button.GotFocus += (_, _) => SetStop(node.Id);
        node.Button.PointerEntered += (_, _) =>
        {
            _hover = node.Id;
            _lines.InvalidateVisual();
        };
        node.Button.PointerExited += (_, _) =>
        {
            if (_hover == node.Id)
            {
                _hover = null;
                _lines.InvalidateVisual();
            }
        };
        Children.Add(node.Button);
        return node;
    }

    private void SetStop(string? id)
    {
        if (_stop is { } old && _built.TryGetValue(old, out var before))
        {
            before.Button.IsTabStop = false;
        }
        _stop = id;
        if (id is not null && _built.TryGetValue(id, out var node))
        {
            node.Button.IsTabStop = true;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        EffectiveViewportChanged += Viewed;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        EffectiveViewportChanged -= Viewed;
        base.OnDetachedFromVisualTree(e);
    }

    private void Viewed(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var view = e.EffectiveViewport;
        // nothing in view: hidden, or scrolled past; what is built stays for the way back
        if (!IsUniform || view.Width <= 0 || view.Height <= 0 || view == _view)
        {
            return;
        }
        _view = view;
        InvalidateMeasure();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (
            !IsUniform
            || e.Handled
            || e.KeyModifiers is not KeyModifiers.None
            || _built.FirstOrDefault(pair => pair.Value.Button.IsKeyboardFocusWithin).Key is not { } focused
            || Next(_slotOf[focused], e.Key) is not { } next
        )
        {
            return;
        }
        e.Handled = true;
        Reveal(_slots[next].Node.Id, focus: true);
    }

    /// <summary>The node a key leads to: beside it in the row's order, or the nearest one in the next line.</summary>
    private int? Next(int from, Key key)
    {
        var place = _slots[from].Place;
        switch (key)
        {
            case Key.Left:
                return Math.Max(0, from - 1);
            case Key.Right:
                return Math.Min(_slots.Count - 1, from + 1);
            case Key.Home:
                return 0;
            case Key.End:
                return _slots.Count - 1;
            case Key.Up or Key.Down:
                var lines = _slots
                    .Select((slot, index) => (slot.Place, index))
                    .Where(one => key is Key.Down ? one.Place.Y > place.Y + 1 : one.Place.Y < place.Y - 1)
                    .GroupBy(one => one.Place.Y)
                    .ToArray();
                if (lines.Length is 0)
                {
                    return from;
                }
                var line = key is Key.Down ? lines.MinBy(group => group.Key)! : lines.MaxBy(group => group.Key)!;
                return line.MinBy(one => Math.Abs(one.Place.Center.X - place.Center.X)).index;
            default:
                return null;
        }
    }

    private void MarkNode(string id, Button button)
    {
        var selected = Selected;
        var edges = selected is null ? [] : Edges ?? [];
        var isOut = edges.Any(e => e.From == selected && e.To == id);
        var isIn = edges.Any(e => e.To == selected && e.From == id);
        button.Classes.Set("sel", id == selected);
        button.Classes.Set("rel-out", isOut);
        button.Classes.Set("rel-in", isIn);
        button.Classes.Set("dim", selected is not null && id != selected && !isOut && !isIn);
    }

    /// <summary>A node and where it goes.</summary>
    private readonly record struct Slot(GraphNode Node, Rect Place);

    /// <summary>A node's controls, used for one node after another.</summary>
    private sealed class UniformNode
    {
        private readonly TextBlock _label = new()
        {
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        private readonly TextBlock _meta = new()
        {
            Classes = { "small", "muted" },
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        private readonly TextBlock _badge = new()
        {
            Classes = { "small", "node-badge" },
            Margin = new Thickness(6, 0, 0, 0),
        };
        private readonly TextBlock _detail = new()
        {
            Classes = { "small", "muted" },
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        private string? _role;
        private string? _state;

        public UniformNode()
        {
            var second = new DockPanel();
            DockPanel.SetDock(_badge, Dock.Right);
            second.Children.Add(_badge);
            second.Children.Add(_meta);
            var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(_label);
            text.Children.Add(second);
            text.Children.Add(_detail);
            Button = new Button
            {
                Content = new NodeFrame { Child = text },
                Classes = { "anode" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
        }

        public Button Button { get; }
        public string Id { get; private set; } = "";

        public void Show(GraphNode node)
        {
            Id = node.Id;
            Button.Tag = node.Id;
            _label.Text = node.Label;
            _meta.Text = node.Meta;
            _badge.Text = node.Badge;
            _detail.Text = node.Detail;
            _detail.IsVisible = node.Detail is not null;
            _badge.IsVisible = node.Badge is { Length: > 0 };
            Swap(ref _role, node.Role is { } role ? "role-" + role : null);
            Swap(ref _state, node.State is { } state ? "is-" + state : null);
            ToolTip.SetTip(Button, node.Tip ?? node.Label);
            AutomationProperties.SetName(
                Button,
                string.Join(
                    ' ',
                    new[] { node.Meta, node.Label, node.Badge, node.Detail }.Where(part => part is { Length: > 0 })
                )
            );
        }

        private void Swap(ref string? now, string? wanted)
        {
            if (now == wanted)
            {
                return;
            }
            if (now is not null)
            {
                Button.Classes.Remove(now);
            }
            if (wanted is not null)
            {
                Button.Classes.Add(wanted);
            }
            now = wanted;
        }
    }
}
