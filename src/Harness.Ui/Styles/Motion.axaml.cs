using Avalonia.Markup.Xaml;

namespace Harness.Ui.Styles;

/// <summary>Styles/Motion.axaml, compiled: added to the main view in code without loading XAML at run time.</summary>
public sealed partial class MotionStyles : Avalonia.Styling.Styles
{
    public MotionStyles() => AvaloniaXamlLoader.Load(this);
}
