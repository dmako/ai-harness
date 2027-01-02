using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Harness.Ui.Highlighting;

namespace Harness.Ui.Controls;

/// <summary>
/// Code in the colours of the theme, outside Markdown. It is a <see cref="SelectableTextBlock"/> whose text stays one
/// plain string, so selecting, copying and Find in page work on it as on any other; only the drawing of the pieces
/// differs. An inline for each piece would cost the browser a control each.
/// </summary>
public sealed class CodeView : SelectableTextBlock
{
    public static readonly StyledProperty<CodeText?> CodeProperty = AvaloniaProperty.Register<CodeView, CodeText?>(
        nameof(Code)
    );

    private CodePalette? _palette;

    public CodeView() =>
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            InvalidateTextLayout();
        };

    public CodeText? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(SelectableTextBlock);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty)
        {
            SetCurrentValue(TextProperty, Code?.Text);
            // the same text may have other colours
            InvalidateTextLayout();
        }
    }

    protected override TextLayout CreateTextLayout(string? text)
    {
        if (Code is not { Pieces.Count: > 0 } code || !string.Equals(text, code.Text, StringComparison.Ordinal))
        {
            return base.CreateTextLayout(text);
        }
        _palette ??= CodePalette.Of(ActualThemeVariant);
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var plain = Properties(Foreground);
        var styles = new TextRunProperties?[Enum.GetValues<TokenKind>().Length];
        var size = GetMaxSizeFromConstraint();
        return new TextLayout(
            new Source(code, plain, StyleOf, SelectionStart, SelectionEnd),
            new GenericTextParagraphProperties(
                FlowDirection,
                TextAlignment,
                true,
                false,
                plain,
                TextWrapping,
                LineHeight,
                0,
                LetterSpacing
            ),
            TextTrimming,
            size.Width,
            size.Height,
            MaxLines
        );

        TextRunProperties StyleOf(TokenKind kind) => styles[(int)kind] ??= Properties(_palette[kind] ?? Foreground);

        GenericTextRunProperties Properties(IBrush? ink) =>
            new(typeface, FontSize, TextDecorations, ink, fontFeatures: FontFeatures);
    }

    /// <summary>The ground of the lines that are meant comes first, so that a selection is seen on it.</summary>
    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        if (
            Code is { } code
            && Application.Current?.TryGetResource("AccentWash", ActualThemeVariant, out var wash) is true
            && wash is IBrush ground
        )
        {
            using (context.PushTransform(Matrix.CreateTranslation(origin)))
            {
                foreach (var (start, length, _) in code.Pieces.Where(piece => piece.Kind is TokenKind.FocusedLine))
                {
                    foreach (var rect in TextLayout.HitTestTextRange(start, length))
                    {
                        context.FillRectangle(ground, rect);
                    }
                }
            }
        }
        base.RenderTextLayout(context, origin);
    }

    /// <summary>
    /// The text run by run: a coloured piece, or what lies before the next one. What is selected keeps the colour of the
    /// block, as in any other text: the colours of code cannot be read on the fill of a selection.
    /// </summary>
    private sealed class Source(
        CodeText code,
        TextRunProperties plain,
        Func<TokenKind, TextRunProperties> styleOf,
        int anchor,
        int caret
    ) : ITextSource
    {
        private readonly int _selected = anchor == caret ? 0 : Math.Min(anchor, caret);
        private readonly int _selectedEnd = anchor == caret ? 0 : Math.Max(anchor, caret);

        /// <summary>The piece last asked for: the layout goes from the start to the end, line by line.</summary>
        private int _next;

        public TextRun? GetTextRun(int textSourceIndex)
        {
            var pieces = code.Pieces;
            if (textSourceIndex >= code.Text.Length)
            {
                return null;
            }
            if (textSourceIndex >= _selected && textSourceIndex < _selectedEnd)
            {
                return Run(textSourceIndex, _selectedEnd, plain);
            }
            if (_next > 0 && End(_next - 1) > textSourceIndex)
            {
                _next = 0;
            }
            while (_next < pieces.Count && End(_next) <= textSourceIndex)
            {
                _next++;
            }
            if (_next == pieces.Count || pieces[_next].Start > textSourceIndex)
            {
                var end = _next == pieces.Count ? code.Text.Length : pieces[_next].Start;
                return Run(textSourceIndex, end, plain);
            }
            return Run(textSourceIndex, End(_next), styleOf(pieces[_next].Kind));
        }

        /// <summary>The text up to an end, or to the selection when that starts before it.</summary>
        private TextCharacters Run(int start, int end, TextRunProperties style)
        {
            end = Math.Min(end, code.Text.Length);
            return new(code.Text.AsMemory(start..(_selected > start ? Math.Min(end, _selected) : end)), style);
        }

        private int End(int piece) => code.Pieces[piece].Start + code.Pieces[piece].Length;
    }
}
