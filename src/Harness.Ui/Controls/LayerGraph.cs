using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Harness.Ui.Controls;

/// <summary>
/// A node of a layered graph: its id, words, a second line, a badge (users, or how it differs), its tooltip, and a
/// <paramref name="State"/> (added, removed, changed) its badge is coloured by. A <paramref name="Detail"/> is a third
/// line of a node in a graph with nodes of one size, which are all higher then.
/// </summary>
public sealed record GraphNode(
    string Id,
    string Label,
    string? Meta = null,
    string? Badge = null,
    string? Tip = null,
    string? Role = null,
    string? State = null,
    string? Detail = null
);

/// <summary>A row of the graph, labelled (tests, layer 2, …), its nodes left to right.</summary>
public sealed record GraphRow(string Label, IReadOnlyList<GraphNode> Nodes, bool Highlight = false);

/// <summary>
/// A line from a node to one it references; dashed when it only builds first; quiet when shown only in focus; in its
/// own colour token (a call's style) when it has a <paramref name="Tone"/>, else the axis colour, lit in focus.
/// </summary>
public sealed record GraphEdge(
    string From,
    string To,
    bool Dashed = false,
    bool Quiet = false,
    string? Tone = null,
    string? Tip = null
);

/// <summary>
/// A layered graph (app.js's layer map, a workspace's maps): rows of nodes, the highest first, and lines from a node to
/// those it references, drawn under the nodes. A node is selected with a click (again to clear): it is marked, what it
/// references and what references it are lit, the rest dimmed, and only its lines show. Pointing at a node shows its
/// lines while nothing is selected. With <see cref="LinesOnFocus"/> (a large graph) lines show only for the node in
/// focus. Reused wherever the UI draws who-references-whom. With a <see cref="NodeWidth"/> the nodes are all of one
/// size and only those in view are built (LayerGraph.Uniform.cs), for graphs of hundreds.
/// </summary>
public sealed partial class LayerGraph : Panel
{
    public static readonly StyledProperty<IReadOnlyList<GraphRow>?> RowsProperty = AvaloniaProperty.Register<
        LayerGraph,
        IReadOnlyList<GraphRow>?
    >(nameof(Rows));

    public static readonly StyledProperty<IReadOnlyList<GraphEdge>?> EdgesProperty = AvaloniaProperty.Register<
        LayerGraph,
        IReadOnlyList<GraphEdge>?
    >(nameof(Edges));

    public static readonly StyledProperty<string?> SelectedProperty = AvaloniaProperty.Register<LayerGraph, string?>(
        nameof(Selected),
        defaultBindingMode: Avalonia.Data.BindingMode.TwoWay
    );

    public static readonly StyledProperty<bool> LinesOnFocusProperty = AvaloniaProperty.Register<LayerGraph, bool>(
        nameof(LinesOnFocus)
    );

    /// <summary>The width of the row labels' column.</summary>
    public const double LabelWidth = 64;

    public const double Gap = 10;
    public const double RowGap = 28;

    private readonly Dictionary<string, Button> _nodes = new(StringComparer.Ordinal);
    private readonly EdgeLayer _lines;
    private readonly List<(TextBlock Label, IReadOnlyList<Button> Nodes, Border? Band)> _rows = [];
    private string? _hover;

    static LayerGraph() => AffectsMeasure<LayerGraph>(RowsProperty);

    public LayerGraph()
    {
        _lines = new EdgeLayer(this);
        Children.Add(_lines);
    }

    public IReadOnlyList<GraphRow>? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public IReadOnlyList<GraphEdge>? Edges
    {
        get => GetValue(EdgesProperty);
        set => SetValue(EdgesProperty, value);
    }

    /// <summary>The selected node's id; null when none is.</summary>
    public string? Selected
    {
        get => GetValue(SelectedProperty);
        set => SetValue(SelectedProperty, value);
    }

    public bool LinesOnFocus
    {
        get => GetValue(LinesOnFocusProperty);
        set => SetValue(LinesOnFocusProperty, value);
    }

    /// <summary>The node control drawn for <paramref name="id"/> (for tests and focus).</summary>
    public Button? NodeFor(string id) => _nodes.GetValueOrDefault(id);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RowsProperty)
        {
            Build();
        }
        if (change.Property == SelectedProperty || change.Property == EdgesProperty)
        {
            Mark();
        }
    }

    private void Build()
    {
        if (IsUniform)
        {
            BuildUniform();
            return;
        }
        Children.Clear();
        Children.Add(_lines);
        _nodes.Clear();
        _rows.Clear();
        foreach (var row in Rows ?? [])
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
                Margin = new Thickness(10, 0, 0, 0),
                Classes = { "muted", "small" },
                VerticalAlignment = VerticalAlignment.Center,
            };
            Children.Add(label);
            var buttons = new List<Button>();
            foreach (var node in row.Nodes)
            {
                var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(
                    new TextBlock
                    {
                        Text = node.Label,
                        FontWeight = FontWeight.SemiBold,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    }
                );
                if (node.Meta is { Length: > 0 } || node.Badge is { Length: > 0 })
                {
                    var meta = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    if (node.Meta is { Length: > 0 } m)
                    {
                        meta.Children.Add(
                            new TextBlock
                            {
                                Text = m,
                                Classes = { "small", "muted" },
                                TextTrimming = TextTrimming.CharacterEllipsis,
                            }
                        );
                    }
                    if (node.Badge is { Length: > 0 } b)
                    {
                        meta.Children.Add(
                            new TextBlock
                            {
                                Text = b,
                                Classes = { "small" },
                                TextTrimming = TextTrimming.CharacterEllipsis,
                            }
                        );
                    }
                    text.Children.Add(meta);
                }
                // its outline (style.css .anode): a 1 px line with the role's colour as its 3 px left edge
                var frame = new NodeFrame { Child = text };
                var button = new Button
                {
                    Content = frame,
                    Classes = { "anode" },
                    MaxWidth = 220,
                    MinHeight = 60,
                    Tag = node.Id,
                };
                if (
                    node.Role
                    is "model"
                        or "base"
                        or "data"
                        or "logic"
                        or "feature"
                        or "api"
                        or "page"
                        or "test"
                        or "hooks"
                        or "ui"
                )
                {
                    button.Classes.Add("role-" + node.Role);
                }
                ToolTip.SetTip(button, node.Tip ?? node.Label);
                Avalonia.Automation.AutomationProperties.SetName(button, node.Label);
                var id = node.Id;
                button.Click += (_, _) => Selected = Selected == id ? null : id;
                button.PointerEntered += (_, _) =>
                {
                    _hover = id;
                    Mark();
                };
                button.PointerExited += (_, _) =>
                {
                    if (_hover == id)
                    {
                        _hover = null;
                        Mark();
                    }
                };
                Children.Add(button);
                buttons.Add(button);
                _nodes[id] = button;
            }
            _rows.Add((label, buttons, band));
        }
        Mark();
    }

    /// <summary>Marks the selected node, what it references (out) and what references it (in), and dims the rest.</summary>
    private void Mark()
    {
        var selected = Selected;
        var edges = Edges ?? [];
        var outs = selected is null
            ? []
            : edges.Where(e => e.From == selected).Select(e => e.To).ToHashSet(StringComparer.Ordinal);
        var ins = selected is null
            ? []
            : edges.Where(e => e.To == selected).Select(e => e.From).ToHashSet(StringComparer.Ordinal);
        foreach (var (id, button) in _nodes)
        {
            button.Classes.Set("sel", id == selected);
            button.Classes.Set("rel-out", outs.Contains(id));
            button.Classes.Set("rel-in", ins.Contains(id));
            button.Classes.Set(
                "dim",
                selected is not null && id != selected && !outs.Contains(id) && !ins.Contains(id)
            );
        }
        _lines.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _lines.Measure(Size.Infinity);
        var width = double.IsInfinity(availableSize.Width) ? 960 : availableSize.Width;
        if (IsUniform)
        {
            return MeasureUniform(width);
        }
        var y = 0.0;
        foreach (var (label, nodes, band) in _rows)
        {
            band?.Measure(new Size(width, double.PositiveInfinity));
            label.Measure(new Size(LabelWidth, double.PositiveInfinity));
            var x = LabelWidth;
            var line = 0.0;
            foreach (var node in nodes)
            {
                node.Measure(new Size(Math.Max(80, width - LabelWidth), double.PositiveInfinity));
                if (x + node.DesiredSize.Width > width && x > LabelWidth)
                {
                    y += line + Gap;
                    x = LabelWidth;
                    line = 0;
                }
                x += node.DesiredSize.Width + Gap;
                line = Math.Max(line, node.DesiredSize.Height);
            }
            y += Math.Max(line, label.DesiredSize.Height) + RowGap;
        }
        return new Size(width, Math.Max(0, y - RowGap));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (IsUniform)
        {
            ArrangeUniform(finalSize);
            return finalSize;
        }
        var y = 0.0;
        foreach (var (label, nodes, band) in _rows)
        {
            var top = y;
            var line = 0.0;
            var index = 0;
            while (index < nodes.Count)
            {
                var end = index;
                var lineWidth = 0.0;
                while (end < nodes.Count)
                {
                    var nextWidth = lineWidth + (end > index ? Gap : 0) + nodes[end].DesiredSize.Width;
                    if (end > index && LabelWidth + nextWidth > finalSize.Width)
                    {
                        break;
                    }
                    lineWidth = nextWidth;
                    end++;
                }
                var x = LabelWidth + Math.Max(0, (finalSize.Width - LabelWidth - lineWidth) / 2);
                line = 0;
                for (var i = index; i < end; i++)
                {
                    var node = nodes[i];
                    node.Arrange(new Rect(new Point(x, y), node.DesiredSize));
                    x += node.DesiredSize.Width + Gap;
                    line = Math.Max(line, node.DesiredSize.Height);
                }
                index = end;
                if (index < nodes.Count)
                {
                    y += line + Gap;
                }
            }
            var height = Math.Max(line, label.DesiredSize.Height);
            label.Arrange(new Rect(0, top, LabelWidth, Math.Max(height, (y + height) - top)));
            band?.Arrange(new Rect(0, top, finalSize.Width, (y + height) - top));
            y += height + RowGap;
        }
        _lines.Arrange(new Rect(finalSize));
        _lines.InvalidateVisual();
        return finalSize;
    }

    /// <summary>The lines, under the nodes: from the bottom of the referencing node to the top of the referenced one.</summary>
    private void DrawEdges(DrawingContext context)
    {
        var focus = Selected ?? _hover;
        var axis = Brush("Axis");
        foreach (var edge in (Edges ?? []).Where(edge => Shown(edge, focus)))
        {
            if (PlaceOf(edge.From) is not { } from || PlaceOf(edge.To) is not { } to)
            {
                continue;
            }
            var hot = focus is not null;
            var brush = EdgeBrush(edge, focus, axis);
            var pen = new Pen(brush, hot ? 1.8 : 1.2, edge.Dashed ? new DashStyle([4, 3], 0) : null);
            DrawEdge(context, from, to, pen, brush);
        }
    }

    /// <summary>
    /// Whether a line is drawn: with a focus only the focused node's, without one all but the quiet ones (none when
    /// lines show on focus only, or in a narrow graph, where they would run behind node after node).
    /// </summary>
    private bool Shown(GraphEdge edge, string? focus) =>
        focus is null ? !edge.Quiet && !LinesOnFocus && !IsStacked : edge.From == focus || edge.To == focus;

    /// <summary>A line's own tone; else, on focus, outgoing or incoming; else the axis.</summary>
    private IBrush EdgeBrush(GraphEdge edge, string? focus, IBrush axis)
    {
        if (edge.Tone is { } tone)
        {
            return Brush(tone);
        }
        if (focus is null)
        {
            return axis;
        }
        return Brush(edge.From == focus ? "Accent" : "CConvention");
    }

    /// <summary>The curve from one node to the other, and the arrowhead at the referenced one.</summary>
    private static void DrawEdge(DrawingContext context, Rect a, Rect b, Pen pen, IBrush brush)
    {
        var down = b.Top > a.Bottom;
        var start = new Point(a.Center.X, down ? a.Bottom : a.Top);
        var end = new Point(b.Center.X, down ? b.Top : b.Bottom);
        var middle = (start.Y + end.Y) / 2;
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(start, false);
            g.CubicBezierTo(new Point(start.X, middle), new Point(end.X, middle), end);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, pen, geometry);
        var dir = down ? -1 : 1;
        var head = new StreamGeometry();
        using (var g = head.Open())
        {
            g.BeginFigure(end, true);
            g.LineTo(new Point(end.X - 4, end.Y + (dir * 7)));
            g.LineTo(new Point(end.X + 4, end.Y + (dir * 7)));
            g.EndFigure(true);
        }
        context.DrawGeometry(brush, null, head);
    }

    private IBrush Brush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    /// <summary>The lines' layer, the first child: under the nodes, never hit by the pointer.</summary>
    private sealed class EdgeLayer : Control
    {
        private readonly LayerGraph _owner;

        public EdgeLayer(LayerGraph owner)
        {
            _owner = owner;
            IsHitTestVisible = false;
        }

        public override void Render(DrawingContext context) => _owner.DrawEdges(context);
    }
}
