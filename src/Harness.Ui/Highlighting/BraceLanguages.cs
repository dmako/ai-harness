namespace Harness.Ui.Highlighting;

/// <summary>
/// JavaScript and, with its further keywords, TypeScript. JSX is read as code: its tags and text stay plain and an
/// apostrophe in them ends with its line.
/// </summary>
internal sealed class JavaScriptLanguage : CodeLanguage
{
    private const string Words = """
        arguments as async await break case catch class const continue debugger default delete do else export extends
        false finally for from function get if import in instanceof let new null of return set static super switch this
        throw true try typeof undefined var void while with yield
        """;

    private const string TypeWords = """
         abstract any asserts bigint boolean declare enum implements infer interface is keyof module namespace never
        number object override private protected public readonly satisfies string symbol type unique unknown
        """;

    /// <summary>A longer regular expression stays plain; without a limit a line of slashes would be read over and over.</summary>
    private const int MaxRegex = 500;

    public JavaScriptLanguage(bool typed = false)
        : base(typed ? Words + TypeWords : Words)
    {
        LineComments = ["//"];
        Nested hole = new(this, "{");
        Blocks =
        [
            new("/*", "*/", TokenKind.Comment),
            new("\"", "\"", TokenKind.String) { Escape = '\\', EndsWithLine = true },
            new("'", "'", TokenKind.String) { Escape = '\\', EndsWithLine = true },
            new("`", "`", TokenKind.String)
            {
                Escape = '\\',
                HoleMark = '$',
                Hole = (ref line, ref state) =>
                {
                    if (line.Peek(1) is not '{' || !CodeState.TryPush(ref state, hole, "}"))
                    {
                        return false;
                    }
                    line.Take(2);
                    return true;
                },
            },
        ];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        // #! names the interpreter, and an apostrophe after a letter is one in the text of a JSX element
        if (line.Position == 0 && state is null && line.StartsWith("#!"))
        {
            line.TakeRest(TokenKind.Comment);
            return true;
        }
        if (line.Current is '\'' && char.IsLetter(line.Peek(-1)) && !line.AfterKeyword)
        {
            line.Take(1);
            return true;
        }
        // the // of an address in the text of a JSX element is no comment
        if (line.Current is '/' && line.Peek(1) is '/' && line.Peek(-1) is ':')
        {
            line.Take(2);
            return true;
        }
        if (line.Current is not '/' || line.Peek(1) is '/' or '*' || !MayStartRegex(ref line))
        {
            return false;
        }
        var length = RegexLength(line.Rest);
        if (length == 0)
        {
            return false;
        }
        line.Take(length, TokenKind.String);
        return true;
    }

    /// <summary>Whether a slash here starts a regular expression: it divides what ends a value.</summary>
    private static bool MayStartRegex(ref CodeLine line) =>
        line.Previous switch
        {
            '\0' => true,
            // => and a comparison, but not the text of a JSX element
            '>' => line.Peek(-1) is ' ' || line.Peek(-2) is '=',
            // </p> closes a JSX element, and {...props} /> ends one
            '<' => line.Peek(-1) is not '<',
            '}' => line.Peek(1) is not '>',
            var c when "(,=:[!&|?{;+-*%~^".Contains(c, StringComparison.Ordinal) => true,
            _ => line.AfterKeyword && line.Keyword is not ("this" or "super" or "true" or "false" or "null"),
        };

    /// <summary>The length of the regular expression with its flags; 0 when nothing closes it.</summary>
    private static int RegexLength(ReadOnlySpan<char> rest)
    {
        var inClass = false;
        var i = 1;
        while (i < Math.Min(rest.Length, MaxRegex))
        {
            switch (rest[i])
            {
                case '\\':
                    i++;
                    break;
                case '[':
                    inClass = true;
                    break;
                case ']':
                    inClass = false;
                    break;
                case '/' when !inClass:
                    var flags = rest[(i + 1)..].IndexOfAnyExcept("dgimsuvy");
                    return flags < 0 ? rest.Length : i + 1 + flags;
            }
            i++;
        }
        return 0;
    }

    /// <summary>A member's name and an object's key are no keywords; what follows ... is.</summary>
    protected override void ReadWord(ref CodeLine line)
    {
        var length = line.Count(IsWord);
        var word = line.Rest[..length];
        var member = line.Peek(-1) is '.' && line.Peek(-2) is not '.';
        var key = line.Peek(length) is ':' && line.Previous is '{' or ',' or '\0' && word is not "default";
        line.Take(length, !member && !key && IsKeyword(word) ? TokenKind.Keyword : TokenKind.Text);
    }
}

internal sealed class GoLanguage : CodeLanguage
{
    public GoLanguage()
        : base(
            """
            any bool break byte case chan complex128 complex64 const continue default defer else error fallthrough false
            float32 float64 for func go goto if import int int16 int32 int64 int8 interface iota map nil package range
            return rune select string struct switch true type uint uint16 uint32 uint64 uint8 uintptr var
            """
        )
    {
        LineComments = ["//"];
        Blocks =
        [
            new("/*", "*/", TokenKind.Comment),
            new("\"", "\"", TokenKind.String) { Escape = '\\', EndsWithLine = true },
            new("`", "`", TokenKind.String),
        ];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        if (line.Current is not '\'' || RuneLength(line.Rest) is not (var length and > 0))
        {
            return false;
        }
        line.Take(length, TokenKind.String);
        return true;
    }
}

internal sealed class RustLanguage : CodeLanguage
{
    private static readonly Delimited Raw = new("", "", TokenKind.String);
    private static readonly Delimited Text = new("\"", "\"", TokenKind.String) { Escape = '\\' };

    public RustLanguage()
        : base(
            """
            Self as async await bool break char const continue crate dyn else enum extern f32 f64 false fn for i128 i16
            i32 i64 i8 if impl in isize let loop match mod move mut pub ref return self static str struct super trait
            true type u128 u16 u32 u64 u8 union unsafe use usize where while
            """
        )
    {
        LineComments = ["//"];
        Blocks = [Text];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '/' when line.Peek(1) is '*':
                state = NestingComment.Instance.Open(ref line, state);
                return true;
            case '\'':
                ReadQuote(ref line, 0);
                return true;
            case 'b' when line.Peek(1) is '\'':
                ReadQuote(ref line, 1);
                return true;
            // a string of bytes or a C string
            case 'b' or 'c' when line.Peek(1) is '"' && CodeState.TryPush(ref state, Text):
                line.Take(2, TokenKind.String);
                return true;
            case 'r' when line.Peek(1) is '#' && char.IsLetter(line.Peek(2)):
                // a raw identifier: r#type
                line.Take(2 + line.Count(IsWord, 2));
                return true;
            case 'r' or 'b' or 'c':
                return TryReadRaw(ref line, ref state);
            default:
                return false;
        }
    }

    /// <summary>A character, or the name of a lifetime or a label.</summary>
    private static void ReadQuote(ref CodeLine line, int prefix)
    {
        var length = RuneLength(line.Rest[prefix..]);
        if (length > 0)
        {
            line.Take(prefix + length, TokenKind.String);
        }
        else
        {
            line.Take(prefix + 1 + line.Count(IsWord, prefix + 1), TokenKind.Key);
        }
    }

    /// <summary>r"…", r#"…"# with any number of #, and the same of bytes and C strings.</summary>
    private static bool TryReadRaw(ref CodeLine line, ref CodeState? state)
    {
        var prefix = line.Current is 'r' ? 1 : 2;
        if (prefix == 2 && line.Peek(1) is not 'r')
        {
            return false;
        }
        var hashes = line.Count(c => c is '#', prefix);
        if (line.Peek(prefix + hashes) is not '"')
        {
            return false;
        }
        var opening = prefix + hashes + 1;
        CodeState.TryPush(ref state, Raw, "\"" + new string('#', hashes));
        line.Take(opening, TokenKind.String);
        return true;
    }
}

internal sealed class DartLanguage : CodeLanguage
{
    private readonly Delimited _line;
    private readonly Delimited _lines;
    private static readonly Delimited RawLine = new("", "", TokenKind.String) { EndsWithLine = true };
    private static readonly Delimited RawLines = new("", "", TokenKind.String);

    public DartLanguage()
        : base(
            """
            abstract as assert async await base bool break case catch class const continue covariant default deferred do
            double dynamic else enum export extends extension external factory false final finally for get hide if
            implements import in int interface is late library mixin new null num of on operator part required rethrow
            return sealed set show static super switch sync this throw true try type typedef var void when while with
            yield
            """
        )
    {
        LineComments = ["//"];
        Nested hole = new(this, "{");
        CodeReader interpolation = (ref line, ref state) =>
        {
            if (line.Peek(1) is '{' && CodeState.TryPush(ref state, hole, "}"))
            {
                line.Take(2);
                return true;
            }
            if (!char.IsLetter(line.Peek(1)) && line.Peek(1) is not '_')
            {
                return false;
            }
            line.Take(1 + line.Count(IsWord, 1), TokenKind.Key);
            return true;
        };
        _line = new("", "", TokenKind.String)
        {
            Escape = '\\',
            HoleMark = '$',
            Hole = interpolation,
            EndsWithLine = true,
        };
        _lines = new("", "", TokenKind.String)
        {
            Escape = '\\',
            HoleMark = '$',
            Hole = interpolation,
        };
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        if (line.Current is '/' && line.Peek(1) is '*')
        {
            state = NestingComment.Instance.Open(ref line, state);
            return true;
        }
        var raw = line.Current is 'r' ? 1 : 0;
        var quote = line.Peek(raw);
        if (quote is not ('"' or '\''))
        {
            return false;
        }
        var triple = line.Peek(raw + 1) == quote && line.Peek(raw + 2) == quote;
        var text = (raw, triple) switch
        {
            (1, true) => RawLines,
            (1, false) => RawLine,
            (_, true) => _lines,
            _ => _line,
        };
        CodeState.TryPush(ref state, text, new string(quote, triple ? 3 : 1));
        line.Take(raw + (triple ? 3 : 1), TokenKind.String);
        return true;
    }
}
