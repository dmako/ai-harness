using Avalonia;
using Avalonia.Controls;

namespace Harness.Ui.Controls;

/// <summary>
/// A table that scrolls sideways only below its minimum width: its content is as wide as the space there is, at least
/// its <c>MinWidth</c>. A plain <see cref="ScrollViewer"/> measures what it scrolls with unlimited width, so star
/// columns take the width of their content and nothing wraps (TASK-0300).
/// </summary>
public sealed class TableScroller : ScrollViewer
{
    protected override Type StyleKeyOverride => typeof(ScrollViewer);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Content is Control table && double.IsFinite(availableSize.Width))
        {
            table.MaxWidth = Math.Max(availableSize.Width, table.MinWidth);
        }
        return base.MeasureOverride(availableSize);
    }
}
