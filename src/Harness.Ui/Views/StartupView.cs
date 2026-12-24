using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;

namespace Harness.Ui.Views;

/// <summary>
/// The desktop app's start screen, the web page's splash: the logo whose rays light up one by one, the glow that
/// breathes and the name, with what it is doing under them. It covers the window while the app finds or starts harness
/// ui and until the first view has loaded, or says why it could not connect, with the command and the server's last
/// output. With reduced motion, and once it failed, the logo is shown finished and still.
/// </summary>
public sealed class StartupView : UserControl
{
    private readonly TextBlock _status = new()
    {
        Name = "StartupStatus",
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
    };
    private readonly SelectableTextBlock _error = new()
    {
        Name = "StartupError",
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false,
    };
    private readonly SplashMark _mark;
    private readonly SplashLayer _name;
    private readonly bool _moving;

    public StartupView()
        : this(true) { }

    /// <param name="motion">False when the user asked for reduced motion.</param>
    public StartupView(bool motion)
    {
        _moving = motion;
        IsMoving = motion;
        Classes.Add("page");
        _status.Classes.Add("muted");
        _error.Classes.Add("mono");
        _error.Classes.Add("small");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        var title = new TextBlock
        {
            Name = "StartupName",
            Text = "harness",
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        title.Classes.Add("splashName");
        _mark = new SplashMark(motion) { HorizontalAlignment = HorizontalAlignment.Center };
        _name = new SplashLayer(null)
        {
            Motion = motion ? new(SplashTimeline.Name) { FromOpacity = 0, Rise = 6 } : null,
            Child = title,
        };
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new StackPanel
            {
                Spacing = 24,
                // none at the sides: the mark measures its 60 % on the window's width
                Margin = new Thickness(0, 24),
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    _mark,
                    _name,
                    new StackPanel
                    {
                        Spacing = 12,
                        MaxWidth = 720,
                        Margin = new Thickness(24, 0),
                        Children = { _status, _error },
                    },
                },
            },
        };
    }

    /// <summary>What it is doing now.</summary>
    public string Status => _status.Text ?? "";

    /// <summary>Why it could not connect, once it failed.</summary>
    public string? Error => _error.IsVisible ? _error.Text : null;

    /// <summary>Whether the logo moves: not with reduced motion, nor after a failure or once the splash has gone.</summary>
    public bool IsMoving { get; private set; }

    /// <summary>The splash is going: the view under it shows through, and takes the pointer.</summary>
    public bool IsLeaving { get; private set; }

    public void Report(string status) => _status.Text = status;

    public void Fail(string message)
    {
        _mark.Still();
        _name.Stop();
        IsMoving = false;
        _status.Text = "Could not reach harness ui.";
        _status.Classes.Remove("muted");
        _status.Classes.Add("error");
        _error.Text = message;
        _error.IsVisible = true;
    }

    /// <summary>
    /// Fades the splash away over the view behind it; with reduced motion it is not faded. The result is how long
    /// until it can be taken away.
    /// </summary>
    internal TimeSpan Leave()
    {
        IsLeaving = true;
        IsHitTestVisible = false;
        if (!_moving || ElementComposition.GetElementVisual(this) is not { } visual)
        {
            return TimeSpan.Zero;
        }
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 1);
        fade.InsertKeyFrame(1, 0, SplashTimeline.Ease);
        fade.Duration = SplashTimeline.Fade;
        visual.StartAnimation("Opacity", fade);
        return SplashTimeline.Removal;
    }

    /// <summary>Ends all movement, before the splash is taken away.</summary>
    internal void Stop()
    {
        _mark.Stop();
        _name.Stop();
        ElementComposition.GetElementVisual(this)?.StopAnimation("Opacity");
        IsMoving = false;
    }
}
