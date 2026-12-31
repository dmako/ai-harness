namespace Harness.Ui.Highlighting;

/// <summary>
/// A language to highlight: text and the state before it in, pieces and the state after it out. It knows nothing of
/// Markdown or brushes. Most of a language is data: its words, how its comments start, and its strings and block
/// comments. What data cannot say goes into <see cref="ReadOwn"/>. It is a sensible reading, not a parser.
/// </summary>
internal class CodeLanguage : CodeContext
{
    private readonly string[] _keywords;
    private readonly StringComparison _comparison;

    /// <param name="keywords">The keywords, separated by blanks.</param>
    /// <param name="ignoreCase">Whether they may be written in any case.</param>
    public CodeLanguage(string keywords = "", bool ignoreCase = false)
    {
        _comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        _keywords = keywords.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Array.Sort(_keywords, StringComparer.FromComparison(_comparison));
    }

    /// <summary>What a comment that goes on to the end of the line starts with.</summary>
    public string[] LineComments { get; init; } = [];

    /// <summary>The strings and block comments; one whose mark starts another's goes after it.</summary>
    public Delimited[] Blocks { get; init; } = [];

    /// <summary>
    /// Reads a line without its line end, adding its pieces, which together are the whole line, to
    /// <paramref name="spans"/>.
    /// </summary>
    /// <param name="line">The line's text.</param>
    /// <param name="state">What the line before returned; null for the first one.</param>
    /// <param name="spans">Where the pieces go.</param>
    /// <returns>The state to read the next line with.</returns>
    public CodeState? ReadLine(ReadOnlySpan<char> line, CodeState? state, List<CodeSpan> spans)
    {
        spans.Clear();
        var reader = new CodeLine(line, spans);
        return ReadAll(ref reader, state);
    }

    /// <summary>Reads this language's code in a part of another's line.</summary>
    public CodeState? ReadPart(ref CodeLine line, int length, CodeState? state)
    {
        var part = line.Part(length);
        state = ReadAll(ref part, state);
        line.Skip(length);
        return state;
    }

    private CodeState? ReadAll(ref CodeLine reader, CodeState? state)
    {
        var idle = 0;
        while (!reader.AtEnd)
        {
            var position = reader.Position;
            state = (state?.Context ?? this).Read(ref reader, state);
            idle = reader.Position > position ? 0 : idle + 1;
            // leaving every construct takes nothing at most once for each; more is a mistake in a language
            if (idle > CodeState.MaxDepth)
            {
                reader.Take(1);
            }
        }
        return reader.Finish(state);
    }

    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        if (char.IsWhiteSpace(line.Current))
        {
            line.TakeBlanks();
            return state;
        }
        if (ReadOwn(ref line, ref state))
        {
            return state;
        }
        foreach (var comment in LineComments)
        {
            if (line.StartsWith(comment))
            {
                line.TakeRest(TokenKind.Comment);
                return state;
            }
        }
        foreach (var block in Blocks)
        {
            if (line.StartsWith(block.OpenMark))
            {
                return block.Open(ref line, state);
            }
        }
        if (char.IsAsciiDigit(line.Current))
        {
            ReadNumber(ref line);
        }
        else if (IsWord(line.Current))
        {
            ReadWord(ref line);
        }
        else
        {
            line.Take(1);
        }
        return state;
    }

    /// <summary>Reads what only this language has, before anything else is tried; false when it is not that.</summary>
    protected virtual bool ReadOwn(ref CodeLine line, ref CodeState? state) => false;

    protected static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_';

    public bool IsKeyword(ReadOnlySpan<char> word)
    {
        var (low, high) = (0, _keywords.Length - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            var order = word.CompareTo(_keywords[middle], _comparison);
            if (order == 0)
            {
                return true;
            }
            (low, high) = order < 0 ? (low, middle - 1) : (middle + 1, high);
        }
        return false;
    }

    /// <summary>Digits with what may be in a number: 0x1F, 1_000, 1.5e-3f, but not the dots of 1..2.</summary>
    protected static void ReadNumber(ref CodeLine line)
    {
        var rest = line.Rest;
        var hex = rest.Length > 1 && rest[1] is 'x' or 'X';
        var end = 1;
        while (
            end < rest.Length
            && (
                IsWord(rest[end])
                || (rest[end] is '.' && end + 1 < rest.Length && char.IsAsciiDigit(rest[end + 1]))
                || (rest[end] is '+' or '-' && !hex && rest[end - 1] is 'e' or 'E')
            )
        )
        {
            end++;
        }
        line.Take(end, TokenKind.Number);
    }

    /// <summary>The length of a character literal; 0 when the quote is only an apostrophe.</summary>
    protected static int CharLength(ReadOnlySpan<char> rest)
    {
        // the longest escape is '\U0010FFFF'
        const int Longest = 12;
        if (rest.Length < 3 || rest[1] is not '\\')
        {
            return rest.Length >= 3 && rest[2] is '\'' ? 3 : 0;
        }
        var close = rest[3..Math.Min(rest.Length, Longest)].IndexOf('\'');
        return close < 0 ? 0 : close + 4;
    }

    /// <summary>The same where a character is a whole code point, which may be a surrogate pair.</summary>
    protected static int RuneLength(ReadOnlySpan<char> rest) =>
        rest.Length >= 4 && char.IsSurrogatePair(rest[1], rest[2]) && rest[3] is '\'' ? 4 : CharLength(rest);

    /// <summary>A keyword or a name; after a dot it is a member's name.</summary>
    protected virtual void ReadWord(ref CodeLine line)
    {
        var length = line.Count(IsWord);
        var keyword = line.Peek(-1) is not '.' && IsKeyword(line.Rest[..length]);
        line.Take(length, keyword ? TokenKind.Keyword : TokenKind.Text);
    }

    /// <summary>Reads a string that is a key when one of <paramref name="after"/> follows it.</summary>
    protected static void ReadKeyOrString(ref CodeLine line, ref CodeState? state, Delimited text, string after)
    {
        var before = state;
        state = text.Open(ref line, state);
        if (ReferenceEquals(before, state) && !line.AtEnd && after.Contains(line.Next, StringComparison.Ordinal))
        {
            line.Recolour(TokenKind.Key);
        }
    }
}
