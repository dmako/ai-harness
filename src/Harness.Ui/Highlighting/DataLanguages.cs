namespace Harness.Ui.Highlighting;

internal sealed class JsonLanguage : CodeLanguage
{
    private static readonly Delimited Text = new("\"", "\"", TokenKind.String) { Escape = '\\', EndsWithLine = true };

    public JsonLanguage()
        : base("true false null")
    {
        // what JSON with comments (settings files) adds
        LineComments = ["//"];
        Blocks = [new("/*", "*/", TokenKind.Comment)];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        if (line.Current is not '"')
        {
            return false;
        }
        ReadKeyOrString(ref line, ref state, Text, ":");
        return true;
    }
}

internal sealed class TomlLanguage : CodeLanguage
{
    private static readonly Delimited Basic = new("\"", "\"", TokenKind.String) { Escape = '\\', EndsWithLine = true };
    private static readonly Delimited Literal = new("'", "'", TokenKind.String) { EndsWithLine = true };
    private readonly Nested _brackets;

    public TomlLanguage()
        : base("true false inf nan")
    {
        _brackets = new(this, "[{");
        LineComments = ["#"];
        Blocks = [new("\"\"\"", "\"\"\"", TokenKind.String) { Escape = '\\' }, new("'''", "'''", TokenKind.String)];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '[' when state is null && line.Position == line.Indent:
                // [table] or [[table]]
                line.Take(line.Count(c => c is not ']'), TokenKind.Key);
                line.Take(line.StartsWith("]]") ? 2 : 1, TokenKind.Key);
                return true;
            case '[' or '{':
                return _brackets.Open(ref line, ref state);
            case '"' when !line.StartsWith("\"\"\""):
                ReadKeyOrString(ref line, ref state, Basic, "=.");
                return true;
            case '\'' when !line.StartsWith("'''"):
                ReadKeyOrString(ref line, ref state, Literal, "=.");
                return true;
            case var c when IsBare(c):
                ReadBare(ref line);
                return true;
            default:
                return false;
        }
    }

    private static bool IsBare(char c) => IsWord(c) || c is '-';

    private void ReadBare(ref CodeLine line)
    {
        var word = line.Rest[..line.Count(IsBare)];
        var after = line.Rest[word.Length..].TrimStart();
        var digits = char.IsAsciiDigit(word[0]) || (word[0] is '-' && word.Length > 1 && char.IsAsciiDigit(word[1]));
        if (!after.IsEmpty && (after[0] is '=' || (after[0] is '.' && !digits)))
        {
            line.Take(word.Length, TokenKind.Key);
        }
        else if (digits)
        {
            // dates and times too
            line.Take(line.Count(c => IsBare(c) || c is '.' or ':' or '+'), TokenKind.Number);
        }
        else
        {
            line.Take(word.Length, IsKeyword(word) ? TokenKind.Keyword : TokenKind.Text);
        }
    }
}

internal sealed class YamlLanguage : CodeLanguage
{
    private static readonly Delimited Double = new("\"", "\"", TokenKind.String) { Escape = '\\' };
    private static readonly Delimited Single = new("'", "'", TokenKind.String) { Doubled = true };
    private static readonly BlockScalar Block = new(starts: false);
    private static readonly BlockScalar BlockStart = new(starts: true);
    private readonly Nested _flow;

    public YamlLanguage()
        : base("true false null yes no on off ~", ignoreCase: true)
    {
        _flow = new(this, "[{");
    }

    /// <summary>Reads as much of the line as one state covers: whether a key may come is known only from its start.</summary>
    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        var flow = state is not null;
        var key = flow || line.Position == 0;
        // the indentation a block scalar's text must go beyond
        var parent = -1;
        if (!flow && line.Position == 0)
        {
            if (line.Current is '%')
            {
                line.TakeRest(TokenKind.Keyword);
            }
            else if ((line.StartsWith("---") || line.StartsWith("...")) && IsEnd(line.Peek(3)))
            {
                line.Take(3, TokenKind.Keyword);
            }
        }
        while (true)
        {
            line.TakeBlanks();
            var column = line.Position;
            switch (line.Current)
            {
                case '\0' when line.AtEnd:
                    return state;
                case '#' when line.AfterBlank:
                    line.TakeRest(TokenKind.Comment);
                    return state;
                case '-' or '?' when !flow && key && IsEnd(line.Peek(1)):
                    parent = column;
                    line.Take(1);
                    break;
                case '&' or '*' or '!':
                    line.Take(
                        1 + line.Count(c => !IsEnd(c) && !(flow && c is ',' or ']' or '}'), 1),
                        TokenKind.Keyword
                    );
                    break;
                case '"' or '\'':
                    var before = state;
                    ReadKeyOrString(ref line, ref state, line.Current is '"' ? Double : Single, key ? ":" : "");
                    if (!key || !ReferenceEquals(before, state) || line.Next is not ':')
                    {
                        return state;
                    }
                    TakeColon(ref line);
                    (key, parent) = (flow, column);
                    break;
                case '|' or '>' when !flow && TryReadBlockHeader(ref line, ref state, parent):
                    return state;
                case '[' or '{':
                    _flow.Open(ref line, ref state);
                    return state;
                case ',' or ']' or '}' when flow:
                    line.Take(1);
                    return state;
                default:
                    if (!ReadPlain(ref line, key, flow))
                    {
                        return state;
                    }
                    TakeColon(ref line);
                    (key, parent) = (flow, column);
                    break;
            }
        }
    }

    private static bool IsEnd(char c) => c is '\0' || char.IsWhiteSpace(c);

    private static void TakeColon(ref CodeLine line)
    {
        line.TakeBlanks();
        line.Take(1);
    }

    /// <summary>Reads a key, returning true, or a value, up to a comment or, in brackets, to what ends it.</summary>
    private bool ReadPlain(ref CodeLine line, bool key, bool flow)
    {
        var rest = line.Rest;
        var end = 1;
        for (; end < rest.Length; end++)
        {
            var c = rest[end];
            if (key && c is ':' && (end + 1 == rest.Length || IsEnd(rest[end + 1])))
            {
                line.Take(end, TokenKind.Key);
                return true;
            }
            if (c is '#' && char.IsWhiteSpace(rest[end - 1]) || (flow && c is ',' or '[' or ']' or '{' or '}'))
            {
                break;
            }
        }
        var value = rest[..end].TrimEnd();
        var kind = IsNumber(value) ? TokenKind.Number : TokenKind.Text;
        line.Take(value.Length, IsKeyword(value) ? TokenKind.Keyword : kind);
        return false;
    }

    /// <summary>Digits with what numbers, dates and times have between them.</summary>
    private static bool IsNumber(ReadOnlySpan<char> value)
    {
        value = value.TrimStart("+-.");
        return !value.IsEmpty
            && char.IsAsciiDigit(value[0])
            && (
                value.IndexOfAnyExcept("0123456789+-._:eETZ") < 0
                || (value.Length > 2 && value[1] is 'x' or 'o' && value[2..].IndexOfAnyExcept(HexDigits) < 0)
            );
    }

    private const string HexDigits = "0123456789abcdefABCDEF";

    /// <summary>The <c>|</c> or <c>&gt;</c> of a block scalar with its indicators, and what else is on its line.</summary>
    private static bool TryReadBlockHeader(ref CodeLine line, ref CodeState? state, int parent)
    {
        var length = 1 + line.Count(c => c is '+' or '-' || char.IsAsciiDigit(c), 1);
        var after = line.Rest[length..].TrimStart();
        if (length > 3 || !IsEnd(line.Peek(length)) || !(after.IsEmpty || after[0] is '#'))
        {
            return false;
        }
        var digit = line.Rest[..length].IndexOfAnyInRange('1', '9');
        var indent = digit < 0 ? 0 : line.Peek(digit) - '0';
        line.Take(length, TokenKind.Keyword);
        line.TakeBlanks();
        line.TakeRest(TokenKind.Comment);
        if (indent == 0)
        {
            CodeState.TryPush(ref state, BlockStart, size: parent);
        }
        else
        {
            CodeState.TryPush(ref state, Block, size: Math.Max(parent, 0) + indent - 1);
        }
        return true;
    }

    /// <summary>
    /// A block scalar's lines: blank or indented deeper than the state's size, which the first line of text sets to
    /// its own indentation.
    /// </summary>
    private sealed class BlockScalar(bool starts) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var blank = line.Indent == line.Text.Length;
            if (!blank && line.Indent <= state!.Size)
            {
                return state.Outer;
            }
            var indent = line.Indent;
            line.TakeRest(TokenKind.String);
            if (starts && !blank)
            {
                state = state!.Outer;
                CodeState.TryPush(ref state, Block, size: indent - 1);
            }
            return state;
        }
    }
}
