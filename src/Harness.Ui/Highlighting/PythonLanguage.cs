namespace Harness.Ui.Highlighting;

internal sealed class PythonLanguage : CodeLanguage
{
    /// <summary>The string prefixes; a raw string differs in nothing here, as its backslash keeps a quote too.</summary>
    private const string Prefixes = "rRbBuUfFtT";

    private readonly Delimited _line = new("", "", TokenKind.String) { Escape = '\\', EndsWithLine = true };
    private readonly Delimited _lines = new("", "", TokenKind.String) { Escape = '\\' };
    private readonly Delimited _formatLine;
    private readonly Delimited _formatLines;

    public PythonLanguage()
        : base(
            """
            False None True and as assert async await break class continue def del elif else except finally for from
            global if import in is lambda nonlocal not or pass raise return try while with yield
            """
        )
    {
        LineComments = ["#"];
        Nested hole = new(this, "([{");
        CodeReader brace = (ref line, ref state) =>
        {
            // {{ is a brace
            if (line.Peek(1) is '{')
            {
                line.Take(2, TokenKind.String);
                return true;
            }
            if (!CodeState.TryPush(ref state, hole, "}"))
            {
                return false;
            }
            line.Take(1);
            return true;
        };
        _formatLine = new("", "", TokenKind.String)
        {
            Escape = '\\',
            HoleMark = '{',
            Hole = brace,
            EndsWithLine = true,
        };
        _formatLines = new("", "", TokenKind.String)
        {
            Escape = '\\',
            HoleMark = '{',
            Hole = brace,
        };
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        // the format of a hole's value, unless it is the := operator
        if (line.Current is ':' && line.Peek(1) is not '=' && state?.Outer?.Context is Delimited)
        {
            line.Take(1);
            line.Take(line.Count(c => c is not ('}' or '{' or '"' or '\'')), TokenKind.String);
            return true;
        }
        if (line.Current is '@' && line.Position == line.Indent)
        {
            line.Take(1 + line.Count(c => IsWord(c) || c is '.', 1), TokenKind.Key);
            return true;
        }
        var prefix = 0;
        while (prefix < 2 && Prefixes.Contains(line.Peek(prefix), StringComparison.Ordinal))
        {
            prefix++;
        }
        var quote = line.Peek(prefix);
        if (quote is not ('"' or '\''))
        {
            return false;
        }
        var format = line.Rest[..prefix].IndexOfAny("fFtT") >= 0;
        var triple = line.Peek(prefix + 1) == quote && line.Peek(prefix + 2) == quote;
        var text = (format, triple) switch
        {
            (true, true) => _formatLines,
            (true, false) => _formatLine,
            (false, true) => _lines,
            _ => _line,
        };
        CodeState.TryPush(ref state, text, new string(quote, triple ? 3 : 1));
        line.Take(prefix + (triple ? 3 : 1), TokenKind.String);
        return true;
    }

    /// <summary>match and case are keywords only where they open a block.</summary>
    protected override void ReadWord(ref CodeLine line)
    {
        var length = line.Count(IsWord);
        if (
            line.Position == line.Indent
            && line.Rest[..length] is "match" or "case"
            && line.Peek(length) is ' '
            && line.Text.TrimEnd().EndsWith(':')
        )
        {
            line.Take(length, TokenKind.Keyword);
            return;
        }
        base.ReadWord(ref line);
    }
}
