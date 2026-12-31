using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>
/// The projects filter of a workspace's Board and Tasks (<see cref="ProjectFilterViewModel"/>). Opened, the focus is
/// on All projects (Tab and Shift+Tab go round the list, Space checks); closed from the keyboard or the list, it is
/// back on the button.
/// </summary>
public sealed partial class ProjectFilter : UserControl
{
    /// <summary>The most the list of projects is high before it scrolls.</summary>
    private const double ListHeight = 320;

    /// <summary>What the rest of the popup and its margins take of a short window's height.</summary>
    private const double Around = 110;

    private bool _returnFocus;

    public ProjectFilter()
    {
        InitializeComponent();
        var flyout = (Flyout)Open.Flyout!;
        flyout.Opened += (_, _) =>
        {
            var window = TopLevel.GetTopLevel(this)?.ClientSize.Height ?? double.PositiveInfinity;
            Scroller.MaxHeight = Math.Clamp(window - Around, 96, ListHeight);
            Dispatcher.UIThread.Post(() => All.Focus(NavigationMethod.Tab), DispatcherPriority.Input);
        };
        flyout.Closing += (_, _) => _returnFocus = Choices.IsKeyboardFocusWithin;
        flyout.Closed += (_, _) =>
        {
            if (_returnFocus)
            {
                Open.Focus(NavigationMethod.Tab);
            }
        };
        // All projects does not toggle off: a click leaves it checked when nothing else is
        All.Click += (_, _) => All.SetCurrentValue(CheckBox.IsCheckedProperty, Model?.IsAll is not false);
    }

    private ProjectFilterViewModel? Model => DataContext as ProjectFilterViewModel;
}
