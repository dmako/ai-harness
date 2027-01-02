using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;
using MarkView.Avalonia.Extensions;
using MarkView.Avalonia.Rendering;

namespace Harness.Ui.Highlighting;

/// <summary>
/// Colours the code blocks of MarkView's Markdown with harness's own languages. MarkView's TextMate add-on needs a
/// native library that has no build for .NET 11's WebAssembly.
/// </summary>
internal sealed class MarkdownHighlighter : IMarkViewExtension, IDualThemeCodeHighlighter
{
    /// <summary>Colouring every piece of a longer line (minified JSON) would hold the UI up; it stays plain.</summary>
    public const int MaxColouredLine = 2000;

    private readonly List<CodeSpan> _spans = [];
    private CodePalette? _dark;
    private CodePalette? _light;

    public void Register(AvaloniaRenderer renderer) => renderer.CodeHighlighter = this;

    public IReadOnlyList<(string Text, IBrush? Dark, IBrush? Light)>? HighlightBoth(
        ReadOnlyMemory<char> line,
        string? language,
        ref object? state
    )
    {
        if (CodeLanguages.Find(language) is not { } code)
        {
            return null;
        }
        state = code.ReadLine(line.Span, state as CodeState, _spans);
        if (line.Length > MaxColouredLine)
        {
            return [(line.ToString(), null, null)];
        }
        _dark ??= CodePalette.Of(ThemeVariant.Dark);
        _light ??= CodePalette.Of(ThemeVariant.Light);
        var pieces = new (string Text, IBrush? Dark, IBrush? Light)[_spans.Count];
        for (var i = 0; i < pieces.Length; i++)
        {
            var (start, length, kind) = _spans[i];
            pieces[i] = (line.Span.Slice(start, length).ToString(), _dark[kind], _light[kind]);
        }
        return pieces;
    }

    public IReadOnlyList<(string Text, IBrush? Dark, IBrush? Light)>? HighlightBoth(
        ReadOnlyMemory<char> line,
        string? language
    )
    {
        object? state = null;
        return HighlightBoth(line, language, ref state);
    }

    public IReadOnlyList<(string Text, IBrush? Foreground)>? HighlightVariant(
        ReadOnlyMemory<char> line,
        string? language,
        bool isDark,
        ref object? state
    ) =>
        HighlightBoth(line, language, ref state)
            ?.Select(piece => (piece.Text, isDark ? piece.Dark : piece.Light))
            .ToArray();

    public IReadOnlyList<(string Text, IBrush? Foreground)>? HighlightVariant(
        ReadOnlyMemory<char> line,
        string? language,
        bool isDark
    )
    {
        object? state = null;
        return HighlightVariant(line, language, isDark, ref state);
    }

    public IReadOnlyList<(string Text, IBrush? Foreground)>? Highlight(
        ReadOnlyMemory<char> line,
        string? language,
        ref object? state
    ) => HighlightVariant(line, language, Application.Current?.ActualThemeVariant == ThemeVariant.Dark, ref state);

    public IReadOnlyList<(string Text, IBrush? Foreground)>? Highlight(ReadOnlyMemory<char> line, string? language)
    {
        object? state = null;
        return Highlight(line, language, ref state);
    }
}

/// <summary>The colours of code in one theme (Tokens.axaml).</summary>
internal sealed class CodePalette
{
    private readonly IBrush?[] _brushes;

    private CodePalette(IBrush?[] brushes) => _brushes = brushes;

    /// <summary>The colour of a kind; null for text, which keeps the colour of the block.</summary>
    public IBrush? this[TokenKind kind] => _brushes[(int)kind];

    /// <summary>The resource of a kind's colour; null for text.</summary>
    public static string? Key(TokenKind kind) =>
        kind switch
        {
            TokenKind.Comment => "CodeComment",
            TokenKind.String => "CodeString",
            TokenKind.Number => "CodeNumber",
            TokenKind.Keyword => "CodeKeyword",
            TokenKind.Key => "CodeKey",
            TokenKind.Added => "CodeAdded",
            TokenKind.Removed => "CodeRemoved",
            TokenKind.LineNumber => "Muted",
            TokenKind.FocusedLine => "Ink",
            _ => null,
        };

    public static CodePalette Of(ThemeVariant theme) =>
        new([
            .. Enum.GetValues<TokenKind>()
                .Select(kind =>
                    Key(kind) is { } key && Application.Current?.TryGetResource(key, theme, out var brush) is true
                        ? brush as IBrush
                        : null
                ),
        ]);
}
