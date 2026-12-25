using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>What a repository deploys (<see cref="DeploymentSection"/>).</summary>
public sealed partial class DeploymentView : UserControl
{
    /// <summary>The graph's box is at least this high, and leaves the rest of the window to what is around it.</summary>
    private const double LeastHeight = 320;

    private DeploymentSection? _section;
    private TopLevel? _top;

    public DeploymentView()
    {
        InitializeComponent();
        Graph.PropertyChanged += (_, e) =>
        {
            if (e.Property == LayerGraph.SelectedProperty && e.NewValue is not null)
            {
                Dispatcher.UIThread.Post(ShowSide, DispatcherPriority.Background);
            }
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _section?.Reveal = null;
        _section = DataContext as DeploymentSection;
        _section?.Reveal = Reveal;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _top = TopLevel.GetTopLevel(this);
        _top?.SizeChanged += Fit;
        Fit(null, null);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _top?.SizeChanged -= Fit;
        _top = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void Fit(object? sender, SizeChangedEventArgs? e) =>
        GraphScroll.MaxHeight = Math.Max(LeastHeight, (_top?.ClientSize.Height ?? 0) * 0.7);

    /// <summary>On a narrow page the panel is under the graph: what was selected shows where its facts are.</summary>
    private void ShowSide()
    {
        if (Grid.GetRow(Side) is 1 && _section is { HasSelection: true } && Side.IsAttachedToVisualTree())
        {
            Side.BringIntoView(new Rect(0, 0, Side.Bounds.Width, Math.Min(Side.Bounds.Height, 160)));
        }
    }

    private void Reveal(string id) =>
        // the filter may just have let it in: once it has its place
        Dispatcher.UIThread.Post(() => Graph.Reveal(id), DispatcherPriority.Background);
}
