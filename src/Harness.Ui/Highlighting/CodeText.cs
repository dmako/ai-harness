namespace Harness.Ui.Highlighting;

/// <summary>
/// Code to show outside Markdown (<see cref="Controls.CodeView"/>): the text exactly as it is selected, copied and
/// found, and beside it which of its pieces have a colour.
/// </summary>
public sealed class CodeText
{
    internal CodeText(string text, IReadOnlyList<CodeSpan> pieces)
    {
        Text = text;
        Pieces = pieces;
    }

    public string Text { get; }

    /// <summary>The coloured pieces in their order; what lies between them has the colour of the block.</summary>
    internal IReadOnlyList<CodeSpan> Pieces { get; }

    /// <summary>Text without colours: a message, a list of files, a language harness does not know.</summary>
    public static CodeText Plain(string text) => new(text, []);

    /// <summary>The whole of a text in a language, by the name a code block gives it.</summary>
    public static CodeText Of(string text, string language) =>
        new CodeTextReader(CodeLanguages.Find(language)).Read(text.Split('\n'));

    /// <summary>The same with a note under it.</summary>
    public CodeText Then(string note) => new(Text + "\n" + note, Pieces);
}

/// <summary>What stands before a line and is not code: its number, and whether it is one of those meant.</summary>
internal readonly record struct CodeMargin(string Text, bool Focused);

/// <summary>Reads the lines of a text part by part; each part goes on where the one before it ended.</summary>
internal sealed class CodeTextReader(CodeLanguage? language)
{
    private readonly List<CodeSpan> _line = [];
    private CodeState? _state;

    /// <summary>
    /// Prepares for lines from the middle of a file. Only a block comment written with a star before every line is
    /// recognised as such, for nothing else says reliably that a text starts inside a comment or a string.
    /// </summary>
    public void StartInside(IEnumerable<string> lines)
    {
        foreach (var line in lines.Select(line => line.Trim()))
        {
            if (line is not ['*', ..])
            {
                return;
            }
            if (line.EndsWith("*/", StringComparison.Ordinal))
            {
                // null in a language without such comments
                _state = language?.ReadLine("/*", null, _line);
                return;
            }
        }
    }

    /// <summary>Reads the next lines.</summary>
    /// <param name="lines">The lines, without their line ends.</param>
    /// <param name="width">A longer line is cut here, after all of it was read.</param>
    /// <param name="margin">What stands before the line of an index.</param>
    public CodeText Read(IEnumerable<string> lines, int width = int.MaxValue, Func<int, CodeMargin>? margin = null)
    {
        var text = new System.Text.StringBuilder();
        var pieces = new List<CodeSpan>();
        foreach (var (index, line) in lines.Index())
        {
            if (index > 0)
            {
                text.Append('\n');
            }
            if (margin?.Invoke(index) is { } before)
            {
                var kind = before.Focused ? TokenKind.FocusedLine : TokenKind.LineNumber;
                pieces.Add(new CodeSpan(text.Length, before.Text.Length, kind));
                text.Append(before.Text);
            }
            var shown = Math.Min(line.Length, width);
            if (language is not null)
            {
                _state = language.ReadLine(line, _state, _line);
                if (shown <= MarkdownHighlighter.MaxColouredLine)
                {
                    Add(pieces, line.AsSpan(0, shown), text.Length);
                }
            }
            text.Append(line, 0, shown);
            if (shown < line.Length)
            {
                text.Append('…');
            }
        }
        return new CodeText(text.ToString(), pieces);
    }

    /// <summary>
    /// Adds the coloured pieces of a line. Those of one colour with only blanks between them become one: each piece
    /// is drawn on its own, which counts in the browser.
    /// </summary>
    private void Add(List<CodeSpan> pieces, ReadOnlySpan<char> line, int offset)
    {
        var first = pieces.Count;
        foreach (var (start, length, kind) in _line)
        {
            var end = Math.Min(start + length, line.Length);
            if (kind is TokenKind.Text || start >= end)
            {
                continue;
            }
            if (pieces.Count > first && pieces[^1] is var last && last.Kind == kind)
            {
                var until = last.Start + last.Length - offset;
                if (line[until..start].IsWhiteSpace())
                {
                    pieces[^1] = last with { Length = offset + end - last.Start };
                    continue;
                }
            }
            pieces.Add(new CodeSpan(offset + start, end - start, kind));
        }
    }
}
