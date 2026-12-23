using Avalonia.Controls;

namespace Harness.Ui.Views;

/// <summary>
/// A package source that could not be read, in Architecture › Packages and Machine › Tools
/// (<see cref="Api.PackageSourceFailure"/>).
/// </summary>
public sealed partial class SourceFailureView : UserControl
{
    public SourceFailureView() => InitializeComponent();
}
