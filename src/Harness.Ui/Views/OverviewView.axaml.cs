using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>
/// A project's Overview (<see cref="ViewModels.OverviewViewModel"/>). Its grids follow the width as style.css's
/// .ovtop and .withside do: the rings, the Now card and the proposals tile side by side when wide, the rings over the
/// other two when medium, one column when narrow; the activity beside Needs attention only when wide.
/// </summary>
public sealed partial class OverviewView : UserControl
{
    /// <summary>From this width the activity goes beside Needs attention, and the top is one row.</summary>
    public const double Wide = 1000;

    /// <summary>From this width the Now card and the proposals tile share a row under the rings.</summary>
    public const double Medium = 640;

    private int _arranged = -1;
    private int _highlight = -1;

    public OverviewView()
    {
        InitializeComponent();
        SeeActivity.Click += (_, _) => ActivitySection.BringIntoView();
        // a ring and its legend row light up together, from either side (app.js rings(): .ringcard[data-hl])
        Rings.HoveredChanged += (_, e) => Highlight(e.Ring);
        RingLegend.AddHandler(
            PointerMovedEvent,
            (_, e) => Highlight(LegendRow(e.Source)),
            RoutingStrategies.Bubble,
            handledEventsToo: true
        );
        RingLegend.PointerExited += (_, _) => Highlight(-1);
        // a row a live reload replaced comes back as dim as its neighbours; a ring that went away is not highlighted
        RingLegend.ContainerPrepared += (_, e) => Dim(e.Container, e.Index);
        RingLegend.Items.CollectionChanged += (_, _) =>
        {
            if (_highlight >= RingLegend.ItemCount)
            {
                Highlight(-1);
            }
        };
    }

    /// <summary>The ring highlighted with its legend row, or -1.</summary>
    public int Highlighted => _highlight;

    /// <summary>The legend row (its index) <paramref name="source"/> is in, or -1 between rows.</summary>
    private int LegendRow(object? source) =>
        source is Visual visual
        && visual.GetSelfAndVisualAncestors().OfType<AppLink>().FirstOrDefault()?.DataContext is RingRow row
            ? RingLegend.Items.IndexOf(row)
            : -1;

    private void Highlight(int ring)
    {
        if (ring == _highlight)
        {
            return;
        }
        _highlight = ring;
        Rings.Highlight = ring;
        for (var i = 0; i < RingLegend.ItemCount; i++)
        {
            if (RingLegend.ContainerFromIndex(i) is { } row)
            {
                Dim(row, i);
            }
        }
    }

    /// <summary>A legend row steps back, as its ring does, while another ring is highlighted.</summary>
    private void Dim(Control row, int index)
    {
        row.Transitions ??=
        [
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromSeconds(0.15) },
        ];
        row.Opacity = _highlight >= 0 && index != _highlight ? Controls.Rings.Faded : 1;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Arrange(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private void Arrange(double width)
    {
        var kind = 0;
        if (double.IsInfinity(width) || width >= Wide)
        {
            kind = 2;
        }
        else if (width >= Medium)
        {
            kind = 1;
        }
        if (kind == _arranged)
        {
            return;
        }
        _arranged = kind;
        switch (kind)
        {
            case 2:
                Place(Top, "Auto,*,200", "Auto", (RingCard, 0, 0, 1), (NowCard, 0, 1, 1), (ProposalsTile, 0, 2, 1));
                Place(Columns, "*,340", "Auto", (Main, 0, 0, 1), (Side, 0, 1, 1));
                break;
            case 1:
                Place(Top, "*,200", "Auto,Auto", (RingCard, 0, 0, 2), (NowCard, 1, 0, 1), (ProposalsTile, 1, 1, 1));
                Place(Columns, "*", "Auto,Auto", (Main, 0, 0, 1), (Side, 1, 0, 1));
                break;
            default:
                Place(Top, "*", "Auto,Auto,Auto", (RingCard, 0, 0, 1), (NowCard, 1, 0, 1), (ProposalsTile, 2, 0, 1));
                Place(Columns, "*", "Auto,Auto", (Main, 0, 0, 1), (Side, 1, 0, 1));
                break;
        }
    }

    private static void Place(
        Grid grid,
        string columns,
        string rows,
        params (Control Child, int Row, int Column, int Span)[] cells
    )
    {
        grid.ColumnDefinitions = ColumnDefinitions.Parse(columns);
        grid.RowDefinitions = RowDefinitions.Parse(rows);
        foreach (var (child, row, column, span) in cells)
        {
            Grid.SetRow(child, row);
            Grid.SetColumn(child, column);
            Grid.SetColumnSpan(child, span);
        }
    }
}
