namespace Harness.Ui.Highlighting;

/// <summary>
/// A line being read from left to right. Text is only ever taken in order, so the spans always cover exactly the line's
/// text, whatever a language makes of it.
/// </summary>
internal ref struct CodeLine
{
    private const int MaxDeferred = 8;

    private readonly ReadOnlySpan<char> _text;
    private readonly List<CodeSpan> _spans;

    /// <summary>Where the text starts in the whole line, when it is a part of one.</summary>
    private readonly int _offset;
    private List<(CodeContext Context, string End, int Size)>? _deferred;
    private CodeSpan _keyword;

    public CodeLine(ReadOnlySpan<char> text, List<CodeSpan> spans, int offset = 0)
    {
        _offset = offset;
        _text = text;
        _spans = spans;
        Indent = text.Length - text.TrimStart().Length;
    }

    /// <summary>How many blanks the line starts with.</summary>
    public int Indent { get; }

    public int Position { get; private set; }

    public readonly bool AtEnd => Position >= _text.Length;

    public readonly ReadOnlySpan<char> Text => _text;

    public readonly ReadOnlySpan<char> Rest => _text[Position..];

    public readonly char Current => Peek(0);

    /// <summary>Whether a blank, or nothing, is before the position.</summary>
    public readonly bool AfterBlank => Position == 0 || char.IsWhiteSpace(_text[Position - 1]);

    /// <summary>The last character before the position that is not a blank; NUL when there is none.</summary>
    public readonly char Previous
    {
        get
        {
            var before = _text[..Position].TrimEnd();
            return before.IsEmpty ? '\0' : before[^1];
        }
    }

    /// <summary>Whether only blanks are between the last keyword and the position.</summary>
    public readonly bool AfterKeyword => Keyword.Length > 0 && SinceKeyword.IsWhiteSpace();

    /// <summary>The last keyword of the line before the position; empty when there is none.</summary>
    public readonly ReadOnlySpan<char> Keyword => _text.Slice(_keyword.Start, _keyword.Length);

    /// <summary>The text between the last keyword and the position.</summary>
    public readonly ReadOnlySpan<char> SinceKeyword => _text[(_keyword.Start + _keyword.Length)..Position];

    /// <summary>The first character from the position on that is not a blank; NUL when there is none.</summary>
    public readonly char Next
    {
        get
        {
            var after = Rest.TrimStart();
            return after.IsEmpty ? '\0' : after[0];
        }
    }

    /// <summary>The character <paramref name="offset"/> places from the position; NUL outside the line.</summary>
    public readonly char Peek(int offset) =>
        (uint)(Position + offset) < (uint)_text.Length ? _text[Position + offset] : '\0';

    public readonly bool StartsWith(string text) => Rest.StartsWith(text, StringComparison.Ordinal);

    /// <summary>How many characters from the position on are of a kind.</summary>
    public readonly int Count(Func<char, bool> of, int from = 0)
    {
        var rest = Rest;
        var end = from;
        while (end < rest.Length && of(rest[end]))
        {
            end++;
        }
        return end - from;
    }

    public void Take(int length, TokenKind kind = TokenKind.Text)
    {
        length = Math.Min(length, _text.Length - Position);
        if (length <= 0)
        {
            return;
        }
        if (kind is TokenKind.Text && _spans.Count > 0 && _spans[^1] is { Kind: TokenKind.Text } last)
        {
            _spans[^1] = last with { Length = last.Length + length };
        }
        else
        {
            _spans.Add(new CodeSpan(_offset + Position, length, kind));
        }
        if (kind is TokenKind.Keyword)
        {
            _keyword = new CodeSpan(Position, length, kind);
        }
        Position += length;
    }

    /// <summary>The next <paramref name="length"/> characters as a line of their own, for another language.</summary>
    public readonly CodeLine Part(int length) => new(Rest[..length], _spans, _offset + Position);

    /// <summary>Goes past a part that was read on its own.</summary>
    public void Skip(int length) => Position += length;

    public void TakeRest(TokenKind kind) => Take(_text.Length - Position, kind);

    public void TakeBlanks() => Take(Count(char.IsWhiteSpace));

    /// <summary>Gives the piece taken last another kind: a string that turned out to be a key.</summary>
    public readonly void Recolour(TokenKind kind) => _spans[^1] = _spans[^1] with { Kind = kind };

    /// <summary>A construct that starts on the next line, as a heredoc's text does.</summary>
    public void Defer(CodeContext context, string end, int size)
    {
        _deferred ??= [];
        if (_deferred.Count < MaxDeferred)
        {
            _deferred.Add((context, end, size));
        }
    }

    /// <summary>The state the next line starts in.</summary>
    public readonly CodeState? Finish(CodeState? state)
    {
        for (var inside = state; inside is not null; inside = inside.Outer)
        {
            if (inside.Context.EndsWithLine)
            {
                state = inside.Outer;
            }
        }
        for (var i = (_deferred?.Count ?? 0) - 1; i >= 0; i--)
        {
            var (context, end, size) = _deferred![i];
            CodeState.TryPush(ref state, context, end, size);
        }
        return state;
    }
}
