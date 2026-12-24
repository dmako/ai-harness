using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Animations;

namespace Harness.Ui.Views;

/// <summary>
/// The logo of the start screen: the drawing inlined in the web page's index.html (Harness.Web/Assets/logo.svg without
/// its still radiance, on a 512 square) over its halo, each moving part a layer of its own. 256 px, or 60 % of a
/// narrower width.
/// </summary>
internal sealed class SplashMark : Panel
{
    private const double Units = 512;
    private const double Largest = 256;

    /// <summary>The halo reaches 30 % past the mark on every side.</summary>
    private const double HaloReach = 0.3;

    private static readonly Color Gold = Color.Parse("#E2A33B");
    private static readonly IBrush GoldFill = new SolidColorBrush(Gold);
    private static readonly IBrush TileFill = new SolidColorBrush(Color.Parse("#1C1C1B"));
    private static readonly IBrush StepFill = new SolidColorBrush(Color.Parse("#006B6C"));
    private static readonly IBrush StripeFill = new SolidColorBrush(Color.Parse("#9C6A1C"), 0.55);

    /// <summary>From the capstone's left to its right, as they light up.</summary>
    private static readonly (Point From, Point To)[] Rays =
    [
        (new(206, 190), new(184, 190)),
        (new(212.7, 165), new(200.6, 158)),
        (new(231, 146.7), new(220, 127.6)),
        (new(256, 140), new(256, 126)),
        (new(281, 146.7), new(292, 127.6)),
        (new(299.3, 165), new(311.4, 158)),
        (new(306, 190), new(328, 190)),
    ];

    private static readonly Rect Cap = new(226, 166, 60, 48);

    private readonly SplashLayer _halo;
    private readonly SplashLayer _shade;

    public SplashMark(bool moving)
    {
        var origin = new RelativePoint(256 / Units, 190 / Units, RelativeUnit.Relative);
        _halo = new SplashLayer(DrawHalo)
        {
            Motion = moving ? new(SplashTimeline.Halo) { FromOpacity = 0, FromScale = 0.6 } : null,
        };
        Children.Add(_halo);
        Children.Add(new SplashLayer(DrawTile));
        // the glow comes in once and then breathes: one layer for each, their opacity and scale multiplying
        var breathing = new SplashLayer(DrawGlow)
        {
            Origin = origin,
            Motion = moving
                ? new(SplashTimeline.Breathe)
                {
                    ToOpacity = 0.55f,
                    ToScale = 1.08,
                    Breathes = true,
                }
                : null,
        };
        Children.Add(
            new SplashLayer(null)
            {
                Origin = origin,
                Motion = moving ? new(SplashTimeline.GlowIn) { FromOpacity = 0, FromScale = 0.6 } : null,
                Child = breathing,
            }
        );
        Children.Add(new SplashLayer(DrawPyramid));
        for (var index = 0; index < Rays.Length; index++)
        {
            var (from, to) = Rays[index];
            Children.Add(
                new SplashLayer(context => context.DrawLine(new Pen(GoldFill, 8, lineCap: PenLineCap.Round), from, to))
                {
                    Origin = origin,
                    Motion = moving ? new(SplashTimeline.Ray(index)) { FromOpacity = 0, FromScale = 0.7 } : null,
                }
            );
        }
        Children.Add(new SplashLayer(context => context.DrawRectangle(GoldFill, null, Cap, 10, 10)));
        // CSS brightness(0.55) on the capstone: black over it at 0.45, going
        _shade = new SplashLayer(context => context.DrawRectangle(Brushes.Black, null, Cap, 10, 10))
        {
            IsVisible = moving,
            Motion = moving ? new(SplashTimeline.Cap) { FromOpacity = 0.45f, ToOpacity = 0 } : null,
        };
        Children.Add(_shade);
    }

    /// <summary>The light stops where it is finished (a failed start): every part still, the halo faint.</summary>
    public void Still()
    {
        _halo.Opacity = 0.35;
        Stop();
    }

    /// <summary>Ends every part's movement: each shows as finished.</summary>
    public void Stop()
    {
        _shade.IsVisible = false;
        foreach (var layer in Children.OfType<SplashLayer>())
        {
            layer.Stop();
            (layer.Child as SplashLayer)?.Stop();
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var side = Math.Min(Largest, 0.6 * availableSize.Width);
        foreach (var child in Children)
        {
            child.Measure(new Size(side, side));
        }
        return new Size(side, side);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var mark = new Rect(finalSize);
        foreach (var child in Children)
        {
            child.Arrange(child == _halo ? mark.Inflate(HaloReach * finalSize.Width) : mark);
        }
        return finalSize;
    }

    /// <summary>A radial gradient over the layer's square, out to its closest side.</summary>
    private static void DrawRadial(
        DrawingContext context,
        Point centre,
        double radius,
        params (double At, double Alpha)[] stops
    )
    {
        var brush = new RadialGradientBrush();
        foreach (var (at, alpha) in stops)
        {
            brush.GradientStops.Add(
                new GradientStop(
                    new Color((byte)Math.Round(alpha * 255, MidpointRounding.AwayFromZero), Gold.R, Gold.G, Gold.B),
                    at
                )
            );
        }
        context.DrawEllipse(brush, null, centre, radius, radius);
    }

    // the halo's layer is larger than the mark, so it draws in its own 512 units
    private static void DrawHalo(DrawingContext context) =>
        DrawRadial(context, new Point(256, 256), 256, (0, 0.55), (0.6, 0.18), (1, 0));

    // the SVG clips it to the tile, which it never leaves
    private static void DrawGlow(DrawingContext context) =>
        DrawRadial(context, new Point(256, 190), 118, (0, 0.34), (1, 0));

    private static void DrawTile(DrawingContext context) =>
        context.DrawRectangle(TileFill, null, new Rect(32, 32, 448, 448), 104, 104);

    private static void DrawPyramid(DrawingContext context)
    {
        context.DrawRectangle(StepFill, null, new Rect(106, 348, 300, 48), 10, 10);
        context.DrawRectangle(StepFill, null, new Rect(146, 286, 220, 48), 10, 10);
        context.DrawRectangle(StepFill, null, new Rect(186, 224, 140, 48), 10, 10);
        var path = new StreamGeometry();
        using (var figure = path.Open())
        {
            figure.BeginFigure(new Point(218, 396), true);
            figure.LineTo(new Point(294, 396));
            figure.LineTo(new Point(271, 224));
            figure.LineTo(new Point(241, 224));
            figure.EndFigure(true);
        }
        var light = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.Parse("#F3C566"), 0), new GradientStop(Gold, 1) },
        };
        context.DrawGeometry(light, null, path);
        foreach (var stripe in Stripes)
        {
            context.FillRectangle(StripeFill, stripe);
        }
    }

    private static readonly Rect[] Stripes =
    [
        new(239.8, 231.5, 32.4, 2.6),
        new(238, 245.2, 36, 2.8),
        new(235.8, 261.5, 40.4, 3.1),
        new(233.3, 279.9, 45.4, 3.3),
        new(230.6, 300, 50.8, 3.6),
        new(227.7, 321.5, 56.6, 3.9),
        new(224.6, 344.4, 62.8, 4.3),
        new(221.4, 368.4, 69.2, 4.6),
    ];
}

/// <summary>How a layer moves: from these values to those, over <see cref="Step"/>.</summary>
internal sealed record SplashMotion(SplashStep Step)
{
    public float FromOpacity { get; init; } = 1;
    public float ToOpacity { get; init; } = 1;
    public double FromScale { get; init; } = 1;
    public double ToScale { get; init; } = 1;

    /// <summary>How far below its place it starts, in pixels.</summary>
    public double Rise { get; init; }

    /// <summary>Back and forth without end, from the finished look; otherwise once, ending in it.</summary>
    public bool Breathes { get; init; }
}

/// <summary>
/// One part of the start screen: what it draws (on the mark's 512 units) or holds, and how it moves. The movement is a
/// composition animation, so it runs on the render thread: it goes on while the main view is built underneath, lays
/// nothing out, and ends with <see cref="Stop"/> or with the layer leaving the window.
/// </summary>
internal sealed class SplashLayer(Action<DrawingContext>? draw) : Decorator
{
    private bool _stopped;

    public SplashMotion? Motion { get; init; }

    /// <summary>Where it scales from.</summary>
    public RelativePoint Origin { get; init; } = RelativePoint.Center;

    public override void Render(DrawingContext context)
    {
        if (draw is null)
        {
            return;
        }
        using (context.PushTransform(Matrix.CreateScale(Bounds.Width / 512, Bounds.Height / 512)))
        {
            draw(context);
        }
    }

    /// <summary>Ends the movement and shows the layer at rest: in its place, at its own <see cref="Visual.Opacity"/>.</summary>
    public void Stop()
    {
        _stopped = true;
        if (ElementComposition.GetElementVisual(this) is not { } visual)
        {
            return;
        }
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Translation");
        Rest(visual);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (ElementComposition.GetElementVisual(this) is not { } visual)
        {
            return;
        }
        if (Motion is not { } motion || _stopped)
        {
            return;
        }
        var compositor = visual.Compositor;
        if (Math.Abs(motion.ToOpacity - motion.FromOpacity) > 0.001)
        {
            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.InsertKeyFrame(0, motion.FromOpacity);
            opacity.InsertKeyFrame(1, motion.ToOpacity, motion.Step.Easing);
            Start(visual, "Opacity", opacity, motion);
        }
        if (Math.Abs(motion.ToScale - motion.FromScale) > 0.001)
        {
            var scale = compositor.CreateVector3DKeyFrameAnimation();
            scale.InsertKeyFrame(0, new Vector3D(motion.FromScale, motion.FromScale, 1));
            scale.InsertKeyFrame(1, new Vector3D(motion.ToScale, motion.ToScale, 1), motion.Step.Easing);
            Start(visual, "Scale", scale, motion);
        }
        if (motion.Rise > 0)
        {
            var rise = compositor.CreateVector3DKeyFrameAnimation();
            rise.InsertKeyFrame(0, new Vector3D(0, motion.Rise, 0));
            rise.InsertKeyFrame(1, default, motion.Step.Easing);
            Start(visual, "Translation", rise, motion);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (ElementComposition.GetElementVisual(this) is { } visual)
        {
            var centre = Origin.ToPixels(e.NewSize);
            visual.CenterPoint = new Vector3D(centre.X, centre.Y, 0);
        }
    }

    private static void Start(
        CompositionVisual visual,
        string property,
        KeyFrameAnimation animation,
        SplashMotion motion
    )
    {
        animation.Duration = motion.Step.Duration;
        animation.DelayTime = motion.Step.Delay;
        animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        if (motion.Breathes)
        {
            animation.IterationBehavior = AnimationIterationBehavior.Forever;
            animation.Direction = Avalonia.Animation.PlaybackDirection.Alternate;
        }
        visual.StartAnimation(property, animation);
    }

    private void Rest(CompositionVisual visual)
    {
        // a value the visual already holds on this side is not sent: change it first, so the animation's gives way
        visual.Opacity = 0;
        visual.Opacity = (float)Opacity;
        visual.Scale = default;
        visual.Scale = new Vector3D(1, 1, 1);
        visual.Translation = new Vector3D(0, 1, 0);
        visual.Translation = default;
    }
}
