using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Views;

/// <summary>
/// The frame of a section: title, hint, loading, error with Retry, then its content. A view whose view model is the
/// section (HealthView) puts its controls in <see cref="Body"/>; without one the content is the DataTemplate of the
/// view model's type. A reload that changed what the section shows glows it once (app.js put: .msec.flash).
/// </summary>
public sealed partial class SectionView : UserControl
{
    public static readonly StyledProperty<object?> BodyProperty = AvaloniaProperty.Register<SectionView, object?>(
        nameof(Body)
    );

    /// <summary>How long the glow of a changed section lasts (style.css flash: 1.4 s).</summary>
    public static TimeSpan FlashTime { get; } = TimeSpan.FromSeconds(1.4);

    private SectionViewModel? _section;
    private string? _before;
    private IDisposable? _flashEnd;

    public SectionView() => InitializeComponent();

    /// <summary>The section's content (set as SectionView.Body), shown once it has loaded.</summary>
    public object? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>How many times this section has glowed for a change (for tests).</summary>
    public int Flashes { get; private set; }

    // the content is set here, never bound: a view that is its section's own DataTemplate would otherwise show itself
    // inside itself until Body replaced the binding
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty || change.Property == DataContextProperty)
        {
            BodyHost.Content = Body ?? DataContext;
        }
        if (change.Property == DataContextProperty)
        {
            _section?.PropertyChanged -= SectionChanged;
            _section = DataContext as SectionViewModel;
            _section?.PropertyChanged += SectionChanged;
            _before = null;
        }
    }

    // a reload starts: what it shows now; it ends: once laid out, glow if that changed
    private void SectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(SectionViewModel.Refreshing) || _section is not { } section)
        {
            return;
        }
        if (section.Refreshing)
        {
            _before = section.GlowsOnChange && Motion.IsOn(this) ? Shown() : null;
            return;
        }
        if (_before is not { } before || section.HasError)
        {
            _before = null;
            return;
        }
        _before = null;
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!string.Equals(Shown(), before, StringComparison.Ordinal))
                {
                    Flash();
                }
            },
            DispatcherPriority.Background
        );
    }

    /// <summary>The text the section shows, in order: what a reload is compared by (app.js: textContent).</summary>
    private string Shown() =>
        string.Join(
            '\n',
            BodyHost.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text)
        );

    private void Flash()
    {
        Flashes++;
        _flashEnd?.Dispose();
        Classes.Remove("flash");
        // the style's animation starts when the class comes back
        Dispatcher.UIThread.Post(() => Classes.Add("flash"), DispatcherPriority.Render);
        _flashEnd = DispatcherTimer.RunOnce(() => Classes.Remove("flash"), FlashTime);
    }
}
