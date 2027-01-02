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
        ReadDocumentMark(ref line, flow);
        while (true)
        {
            line.TakeBlanks();
            if (TryReadLast(ref line, ref state, flow, parent))
            {
                return state;
            }
            var column = line.Position;
            switch (line.Current)
            {
                case '-' or '?' when !flow && key && IsEnd(line.Peek(1)):
                    parent = column;
                    line.Take(1);
                    break;
                case '&' or '*' or '!':
                    ReadNodeProperty(ref line, flow);
                    break;
                default:
                    if (!TryReadKey(ref line, ref state, key, flow))
                    {
                        return state;
                    }
                    (key, parent) = (flow, column);
                    break;
            }
        }
    }

    /// <summary>A directive, or the mark that starts or ends a document: only at the start of a line of block YAML.</summary>
    private static void ReadDocumentMark(ref CodeLine line, bool flow)
    {
        if (flow || line.Position != 0)
        {
            return;
        }
        if (line.Current is '%')
        {
            line.TakeRest(TokenKind.Keyword);
        }
        else if ((line.StartsWith("---") || line.StartsWith("...")) && IsEnd(line.Peek(3)))
        {
            line.Take(3, TokenKind.Keyword);
        }
    }

    /// <summary>
    /// Reads what no key can follow on the line: its end, a comment, a block scalar's header or a bracket. False,
    /// having taken nothing, when the position has none of these.
    /// </summary>
    private bool TryReadLast(ref CodeLine line, ref CodeState? state, bool flow, int parent)
    {
        switch (line.Current)
        {
            case '\0' when line.AtEnd:
                return true;
            case '#' when line.AfterBlank:
                line.TakeRest(TokenKind.Comment);
                return true;
            case '|' or '>' when !flow:
                return TryReadBlockHeader(ref line, ref state, parent);
            case '[' or '{':
                _flow.Open(ref line, ref state);
                return true;
            case ',' or ']' or '}' when flow:
                line.Take(1);
                return true;
            default:
                return false;
        }
    }

    /// <summary>An anchor, alias or tag: up to a blank or, in brackets, to what ends a value.</summary>
    private static void ReadNodeProperty(ref CodeLine line, bool flow)
    {
        var length = flow
            ? line.Count(static c => !IsEnd(c) && c is not (',' or ']' or '}'), 1)
            : line.Count(static c => !IsEnd(c), 1);
        line.Take(1 + length, TokenKind.Keyword);
    }

    /// <summary>
    /// Reads a quoted or plain scalar. True for a key, its colon taken too; false for a value, which ends what this
    /// state covers.
    /// </summary>
    private bool TryReadKey(ref CodeLine line, ref CodeState? state, bool key, bool flow)
    {
        if (line.Current is '"' or '\'')
        {
            var before = state;
            ReadKeyOrString(ref line, ref state, line.Current is '"' ? Double : Single, key ? ":" : "");
            // a string that goes on to the next line is no key
            if (!key || !ReferenceEquals(before, state) || line.Next is not ':')
            {
                return false;
            }
        }
        else if (!ReadPlain(ref line, key, flow))
        {
            return false;
        }
        TakeColon(ref line);
        return true;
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

/// <summary>The keywords of the common dialects; a backslash in a string is an ordinary character, as in the standard.</summary>
internal sealed class SqlLanguage : CodeLanguage
{
    private static readonly Delimited Bracketed = new("[", "]", TokenKind.Key) { Doubled = true, EndsWithLine = true };

    public SqlLanguage()
        : base(
            """
            add after all alter analyze and any apply array as asc autoincrement auto_increment before begin between
            bigint binary bit blob boolean break by cascade case cast char check clob close collate column commit
            conflict constraint continue create cross cube current current_date current_time current_timestamp cursor
            database date datetime decimal declare default deferrable delete desc describe distinct do double drop each
            else elsif end escape except exec execute exists explain false fetch filter first float for foreign from
            full function go grant group grouping having identity if ignore ilike immutable in index inner inout insert
            instead int integer intersect interval into is isnull join json jsonb key language last lateral leading left
            like limit lock loop materialized merge natural nchar next no not notnull null nulls numeric nvarchar of
            offset on only open or order out outer over partition pivot plpgsql pragma precision primary print
            procedure raise range real recursive references rename replace restrict return returning returns revoke
            right rollback rollup row rows savepoint schema select sequence serial set show smallint table temp
            temporary text then time timestamp tinyint to top trailing transaction trigger true truncate type union
            unique unpivot update upsert use using uuid vacuum values varbinary varchar view virtual when where while
            window with without xml
            """,
            ignoreCase: true
        )
    {
        LineComments = ["--"];
        Blocks =
        [
            new("/*", "*/", TokenKind.Comment),
            new("'", "'", TokenKind.String) { Doubled = true },
            new("\"", "\"", TokenKind.Key) { Doubled = true, EndsWithLine = true },
            new("`", "`", TokenKind.Key) { Doubled = true, EndsWithLine = true },
        ];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            // a[1] and ARRAY[…] are no quoted names
            case '[' when char.IsLetter(line.Peek(1)) && !IsWord(line.Peek(-1)) && line.Peek(-1) is not (']' or ')'):
                state = Bracketed.Open(ref line, state);
                return true;
            case '@':
                line.Take(1 + line.Count(c => IsWord(c) || c is '@', 1), TokenKind.Key);
                return true;
            default:
                return false;
        }
    }
}
