using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Harness.Ui.Highlighting;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;

namespace Harness.Ui.Controls;

/// <summary>Markdown rendered with the application's theme, coloured code and Mermaid support.</summary>
public class HarnessMarkdown : MarkdownViewer
{
    public HarnessMarkdown()
    {
        this.UseMermaid();
        // Mermaid's renderer draws every fenced block, with the highlighter it finds
        Extensions.Add(new MarkdownHighlighter());
        LinkClicked += OnLinkClicked;
    }

    protected override Type StyleKeyOverride => typeof(MarkdownViewer);

    private void OnLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (e.Url.StartsWith("harness-doc:", StringComparison.Ordinal))
        {
            e.Handled = true;
            var slug = Uri.UnescapeDataString(e.Url["harness-doc:".Length..]);
            RaiseEvent(new NavigateEventArgs(AppLink.NavigateEvent, "#/docs/" + Uri.EscapeDataString(slug)));
            return;
        }
        if (!Uri.TryCreate(e.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            e.Handled = true;
        }
    }
}

/// <summary>
/// Documentation uses hash links to identify other documentation sections. A long section (<see cref="Body"/>) is
/// built in parts, one a frame, so that it does not hold the browser's only thread (TASK-0344): each part adds whole
/// blocks below those already shown, which stay as they are.
/// </summary>
public sealed class DocsMarkdown : HarnessMarkdown
{
    /// <summary>Characters in the first part.</summary>
    public const int FirstPart = 1000;
    private const int LeastPart = 500;

    /// <summary>A part that takes longer to build, lay out and draw makes the next one smaller.</summary>
    private static readonly TimeSpan LongPart = TimeSpan.FromMilliseconds(80);

    public static readonly StyledProperty<string?> BodyProperty = AvaloniaProperty.Register<DocsMarkdown, string?>(
        nameof(Body)
    );

    public static readonly DirectProperty<DocsMarkdown, bool> IsWholeProperty = AvaloniaProperty.RegisterDirect<
        DocsMarkdown,
        bool
    >(nameof(IsWhole), docs => docs.IsWhole);

    private static readonly MarkdownPipeline DocsPipeline = CreatePipeline();

    private int _shown;
    private int _part;
    private long _partStart;
    private bool _growing;

    public DocsMarkdown()
    {
        Pipeline = DocsPipeline;
        // a longer Markdown keeps the blocks already built
        IsIncrementalRenderingEnabled = true;
        // a code block that is coloured later is laid out twice, in one go when it is in view
        IsLazyRenderingEnabled = false;
        // what acts on the whole text has the whole text
        AddHandler(
            KeyDownEvent,
            (_, e) =>
            {
                if (Application.Current?.PlatformSettings?.HotkeyConfiguration.SelectAll.Any(k => k.Matches(e)) is true)
                {
                    ShowAll();
                }
            },
            RoutingStrategies.Tunnel
        );
        AddHandler(ContextRequestedEvent, (_, _) => ShowAll(), RoutingStrategies.Tunnel);
    }

    /// <summary>The section's Markdown.</summary>
    public string? Body
    {
        get => GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>Whether all of <see cref="Body"/> is shown.</summary>
    public bool IsWhole
    {
        get;
        private set => SetAndRaise(IsWholeProperty, ref field, value);
    } = true;

    /// <summary>Shows the rest of the section now; false when all of it was shown.</summary>
    public bool ShowAll()
    {
        if (IsWhole)
        {
            return false;
        }
        Show(Body!.Length);
        return true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        if (change.Property == BodyProperty)
        {
            Begin(Body ?? "");
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        GrowNextFrame();
    }

    private void Begin(string body)
    {
        // another section shares no block with the last one
        Markdown = null;
        _shown = 0;
        _part = FirstPart;
        _partStart = Stopwatch.GetTimestamp();
        Show(NextEnd(body, 0, _part));
        GrowNextFrame();
    }

    /// <summary>Adds the next part, smaller or larger than the one before by how long that one took.</summary>
    private void Grow(string body)
    {
        var took = Stopwatch.GetElapsedTime(_partStart);
        if (took > LongPart)
        {
            _part = Math.Max(_part / 2, LeastPart);
        }
        else if (took < LongPart / 2)
        {
            _part *= 2;
        }
        _partStart = Stopwatch.GetTimestamp();
        Show(NextEnd(body, _shown, _part));
    }

    private void Show(int end)
    {
        var body = Body ?? "";
        _shown = end;
        IsWhole = end == body.Length;
        Markdown = IsWhole ? body : body[..end];
    }

    /// <summary>
    /// Where the blocks that start at <paramref name="from"/> and fit in <paramref name="part"/> end, or the first one
    /// alone when it is longer. Only the text ahead is read; its last block may go on after it, so that one waits.
    /// </summary>
    private static int NextEnd(string body, int from, int part)
    {
        var longer = false;
        while (longer || from + part < body.Length)
        {
            var ahead = Markdig.Markdown.Parse(body.Substring(from, Math.Min(part, body.Length - from)), DocsPipeline);
            var starts = ahead.Select(block => block.Span.Start).Where(start => start > 0).ToList();
            if (starts.Count > 0)
            {
                return from + (longer ? starts.Min() : starts.Max());
            }
            if (from + part >= body.Length)
            {
                break;
            }
            longer = true;
            part *= 2;
        }
        return body.Length;
    }

    private void GrowNextFrame()
    {
        if (!IsWhole && !_growing && TopLevel.GetTopLevel(this) is { } top)
        {
            _growing = true;
            top.RequestAnimationFrame(_ =>
            {
                _growing = false;
                // it goes on when the page is shown again
                if (!IsWhole && TopLevel.GetTopLevel(this) is not null)
                {
                    Grow(Body!);
                    GrowNextFrame();
                }
            });
        }
    }

    private static MarkdownPipeline CreatePipeline()
    {
        var builder = new MarkdownPipelineBuilder().UseGitHubExtensions();
        builder.DocumentProcessed += document =>
        {
            foreach (var link in document.Descendants<LinkInline>())
            {
                if (!link.IsImage && link.Url is { } url && url.StartsWith('#', StringComparison.Ordinal))
                {
                    link.Url = "harness-doc:" + Uri.EscapeDataString(url[1..]);
                }
            }
        };
        return builder.Build();
    }
}
