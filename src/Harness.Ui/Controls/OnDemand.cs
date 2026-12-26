using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;

namespace Harness.Ui.Controls;

/// <summary>
/// A part that waits for the user's request (a fold's body, a memory's history, a transcript), built only while it is
/// shown (TASK-0013): on a ContentControl, <c>OnDemand.Template</c> draws <c>OnDemand.Content</c>, and the control gets
/// what the template builds as its Content only while it is shown, and drops it once hidden again. An Expander shows it
/// while open; another ContentControl while <c>OnDemand.Shown</c> is true. Content written inside an Expander, or a
/// ContentTemplate, would be built with the page even while folded: a ContentPresenter applies its template to empty
/// content too, and inline content is created, styled and bound with the page. On the browser's interpreter that costs
/// about 1–2.5 ms a control (doc/architecture/ui-performance.md).
/// </summary>
public sealed class OnDemand : AvaloniaObject
{
    /// <summary>What the part shows once it is shown: the data its template is built for.</summary>
    public static readonly AttachedProperty<object?> ContentProperty = AvaloniaProperty.RegisterAttached<
        OnDemand,
        ContentControl,
        object?
    >("Content");

    /// <summary>The part's controls, built for <see cref="ContentProperty"/> when it is shown.</summary>
    public static readonly AttachedProperty<IDataTemplate?> TemplateProperty = AvaloniaProperty.RegisterAttached<
        OnDemand,
        ContentControl,
        IDataTemplate?
    >("Template");

    /// <summary>Whether the part is shown, for a ContentControl that is not an Expander.</summary>
    public static readonly AttachedProperty<bool> ShownProperty = AvaloniaProperty.RegisterAttached<
        OnDemand,
        ContentControl,
        bool
    >("Shown");

    // set once the control is given a template: an Expander without one keeps the content written inside it
    private static readonly AttachedProperty<bool> UsedProperty = AvaloniaProperty.RegisterAttached<
        OnDemand,
        ContentControl,
        bool
    >("Used");

    static OnDemand()
    {
        TemplateProperty.Changed.AddClassHandler<ContentControl>(
            (control, _) =>
            {
                control.SetValue(UsedProperty, true);
                control.Content = null;
                Update(control);
            }
        );
        ContentProperty.Changed.AddClassHandler<ContentControl>((control, _) => Update(control));
        ShownProperty.Changed.AddClassHandler<ContentControl>((control, _) => Update(control));
        Expander.IsExpandedProperty.Changed.AddClassHandler<Expander>((expander, _) => Update(expander));
    }

    private OnDemand() { }

    public static object? GetContent(ContentControl control) => control.GetValue(ContentProperty);

    public static void SetContent(ContentControl control, object? value) => control.SetValue(ContentProperty, value);

    public static IDataTemplate? GetTemplate(ContentControl control) => control.GetValue(TemplateProperty);

    public static void SetTemplate(ContentControl control, IDataTemplate? value) =>
        control.SetValue(TemplateProperty, value);

    public static bool GetShown(ContentControl control) => control.GetValue(ShownProperty);

    public static void SetShown(ContentControl control, bool value) => control.SetValue(ShownProperty, value);

    private static void Update(ContentControl control)
    {
        if (!control.GetValue(UsedProperty))
        {
            return;
        }
        var shown = control is Expander expander ? expander.IsExpanded : control.GetValue(ShownProperty);
        var data = control.GetValue(ContentProperty);
        var template = control.GetValue(TemplateProperty);
        if (!shown || data is null || template is null)
        {
            control.Content = null;
            return;
        }
        // shown already: the part follows its data (a recycled card) and keeps its controls
        if (control.Content is Control part)
        {
            part.DataContext = data;
            return;
        }
        part = template.Build(data) ?? new Panel();
        part.DataContext = data;
        control.Content = part;
    }
}
