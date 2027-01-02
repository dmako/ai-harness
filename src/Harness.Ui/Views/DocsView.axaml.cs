using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Harness.Ui.Controls;

namespace Harness.Ui.Views;

/// <summary>
/// Docs (<see cref="ViewModels.DocsPage"/>): the sections beside the text when there is room (style.css .docs),
/// above it when narrow.
/// </summary>
public sealed partial class DocsView : UserControl
{
    /// <summary>From this width the list of sections stands beside the text.</summary>
    public const double Wide = 900;

    private int _arranged = -1;

    public DocsView()
    {
        InitializeComponent();
        DocText.PropertyChanged += (_, e) =>
        {
            if (e.Property == DocsMarkdown.BodyProperty)
            {
                ToStart();
            }
        };
    }

    /// <summary>
    /// Another section starts at its beginning: it arrives in parts, so where the last one was scrolled to says nothing.
    /// </summary>
    private void ToStart()
    {
        if (this.FindAncestorOfType<ScrollViewer>() is { } scroller)
        {
            var start = _arranged is 1 ? 0 : Article.TranslatePoint(default, this)?.Y ?? 0;
            if (scroller.Offset.Y > start)
            {
                scroller.Offset = scroller.Offset.WithY(start);
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var wide = double.IsInfinity(availableSize.Width) || availableSize.Width >= Wide ? 1 : 0;
        if (wide != _arranged)
        {
            _arranged = wide;
            Columns.ColumnDefinitions = ColumnDefinitions.Parse(wide is 1 ? "240,*" : "*");
            Columns.RowDefinitions = RowDefinitions.Parse(wide is 1 ? "Auto" : "Auto,Auto");
            Grid.SetColumn(Article, wide);
            Grid.SetRow(Article, 1 - wide);
        }
        return base.MeasureOverride(availableSize);
    }
}
