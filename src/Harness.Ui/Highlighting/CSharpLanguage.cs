namespace Harness.Ui.Highlighting;

internal sealed class CSharpLanguage : CodeLanguage
{
    private readonly Quoted _regular;
    private readonly Quoted _verbatim;
    private readonly Quoted _rawLine;
    private readonly Quoted _raw;

    public CSharpLanguage()
        : base(
            """
            abstract and as async await base bool break byte case catch char checked class const continue decimal default
            delegate do double dynamic else enum event explicit extern false finally fixed float for foreach get global
            goto if implicit in init int interface internal is lock long nameof namespace new nint not null nuint object
            operator or out override params partial private protected public readonly record ref required return sbyte
            sealed set short sizeof stackalloc static string struct switch this throw true try typeof uint ulong
            unchecked unmanaged unsafe ushort using var virtual void volatile when where while with yield
            """
        )
    {
        Nested hole = new(this, "([{");
        _regular = new(hole, QuotedForm.Regular) { EndsWithLine = true };
        _verbatim = new(hole, QuotedForm.Verbatim);
        _rawLine = new(hole, QuotedForm.Raw) { EndsWithLine = true };
        _raw = new(hole, QuotedForm.Raw);
        LineComments = ["//"];
        Blocks = [new("/*", "*/", TokenKind.Comment)];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '"' or '$' or '@':
                ReadQuoted(ref line, ref state);
                return true;
            case '\'':
                var length = CharLength(line.Rest);
                line.Take(Math.Max(length, 1), length > 0 ? TokenKind.String : TokenKind.Text);
                return true;
            case '#' when line.Position == line.Indent:
                ReadDirective(ref line);
                return true;
            // the format of a hole's value; a conditional is in parentheses there, and :: is no format
            case ':' when state?.Outer?.Context is Quoted && line.Peek(1) is not ':' && line.Peek(-1) is not ':':
                line.Take(1);
                line.Take(line.Count(c => c is not ('}' or '"')), TokenKind.String);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A directive's word; what follows is code only after #if, and may be any text after #region.</summary>
    private static void ReadDirective(ref CodeLine line)
    {
        if (line.Peek(1) is '!')
        {
            line.TakeRest(TokenKind.Comment);
            return;
        }
        var word = line.Count(IsWord, 1);
        var condition = line.Rest.Slice(1, word) is "if" or "elif";
        line.Take(1 + word, TokenKind.Keyword);
        if (!condition)
        {
            line.TakeRest(TokenKind.Text);
        }
    }

    /// <summary>The length of a character literal; 0 when the quote is only an apostrophe.</summary>
    private static int CharLength(ReadOnlySpan<char> rest)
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

    private void ReadQuoted(ref CodeLine line, ref CodeState? state)
    {
        var prefix = line.Count(c => c is '$' or '@');
        var dollars = line.Rest[..prefix].Count('$');
        var verbatim = dollars < prefix;
        var quotes = line.Count(c => c is '"', prefix);
        if (quotes == 0)
        {
            // @class is a name, not a keyword
            line.Take(prefix + line.Count(IsWord, prefix));
            return;
        }
        var raw = quotes >= 3 && !verbatim;
        var mark = raw ? quotes : 1;
        var form = verbatim ? _verbatim : _regular;
        if (raw)
        {
            form = line.Rest[(prefix + quotes)..].IsWhiteSpace() ? _raw : _rawLine;
        }
        CodeState.TryPush(ref state, form, new string('"', mark), dollars);
        line.Take(prefix + mark, TokenKind.String);
    }

    private enum QuotedForm
    {
        Regular,
        Verbatim,
        Raw,
    }

    /// <summary>
    /// A string after its opening quotes. The state's end is the quotes that close it, its size the number of $: how
    /// many braces open a hole of a raw string.
    /// </summary>
    private sealed class Quoted(Nested hole, QuotedForm form) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var rest = line.Rest;
            var i = 0;
            while (i < rest.Length)
            {
                var c = rest[i];
                if (c is '\\' && form is QuotedForm.Regular)
                {
                    i += 2;
                    continue;
                }
                if (c is not '"' && !(c is '{' && state!.Size > 0))
                {
                    i++;
                    continue;
                }
                var after = rest[i..].IndexOfAnyExcept(c);
                var run = after < 0 ? rest.Length - i : after;
                if (c is '"' && Closing(run, state!.End.Length) is var close and > 0)
                {
                    line.Take(i + close, TokenKind.String);
                    return state.Outer;
                }
                var braces = form is QuotedForm.Raw ? state!.Size : 1;
                // {{ is a brace outside raw strings
                var opens = form is QuotedForm.Raw ? run >= braces : run % 2 == 1;
                if (c is '{' && opens && CodeState.TryPush(ref state, hole, new string('}', braces)))
                {
                    line.Take(i + run - braces, TokenKind.String);
                    line.Take(braces);
                    return state;
                }
                i += run;
            }
            line.TakeRest(TokenKind.String);
            return state;
        }

        /// <summary>How many of the quotes in a row belong to a string they close; 0 when they do not close it.</summary>
        private int Closing(int run, int quotes) =>
            form switch
            {
                QuotedForm.Raw => run >= quotes ? run : 0,
                // "" is a quote
                QuotedForm.Verbatim => run % 2 == 1 ? run : 0,
                _ => 1,
            };
    }
}
