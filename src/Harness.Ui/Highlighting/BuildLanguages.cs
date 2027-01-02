namespace Harness.Ui.Highlighting;

/// <summary>Windows batch files.</summary>
internal sealed class BatLanguage : CodeLanguage
{
    /// <summary>A longer name is no variable; without a limit a line of % would be read over and over.</summary>
    private const int MaxName = 200;

    private readonly Text _quoted;
    private readonly Text _echoed;
    private readonly NextLine _continued;

    public BatLanguage()
        : base(
            """
            call cd chdir choice cls copy defined del dir do echo else endlocal equ errorlevel exist exit findstr for
            geq goto gtr if in leq lss md mkdir move neq not off on pause popd pushd rd ren rmdir set setlocal shift
            start title type
            """,
            ignoreCase: true
        )
    {
        _quoted = new(TokenKind.String, "\"") { EndsWithLine = true };
        _echoed = new(TokenKind.Text, "&|") { EndsWithLine = true };
        _continued = new(this) { EndsWithLine = true };
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case ':' when state is null && line.Position == line.Indent && line.Peek(1) is ':':
                line.TakeRest(TokenKind.Comment);
                return true;
            case ':' when state is null && line.Position == line.Indent:
                line.TakeRest(TokenKind.Key);
                return true;
            case '"':
                CodeState.TryPush(ref state, _quoted);
                line.Take(1, TokenKind.String);
                return true;
            case '%' or '!':
                ReadVariable(ref line);
                return true;
            case '^':
                // at the end it joins the next line to this one
                if (line.Rest.TrimEnd().Length == 1)
                {
                    line.Defer(_continued, "", 0);
                }
                line.Take(2);
                return true;
            case '/' when line.AfterBlank && (char.IsAsciiLetter(line.Peek(1)) || line.Peek(1) is '?'):
                line.Take(2 + line.Count(IsWord, 2), TokenKind.Key);
                return true;
            case var c when char.IsLetter(c) || c is '_':
                ReadCommandWord(ref line, ref state);
                return true;
            default:
                return false;
        }
    }

    private void ReadCommandWord(ref CodeLine line, ref CodeState? state)
    {
        var length = line.Count(c => IsWord(c) || c is '-' or '.');
        var word = line.Rest[..length];
        if (word.Equals("rem", StringComparison.OrdinalIgnoreCase) && line.Previous is '\0' or '@' or '&' or '(')
        {
            line.TakeRest(TokenKind.Comment);
        }
        else if (
            line.Peek(length) is '='
            && line.Keyword.Equals("set", StringComparison.OrdinalIgnoreCase)
            // set x=, set "x= and set /a x=
            && line.SinceKeyword is { Length: < 8 } since
            && since.TrimStart() is "" or "\"" or "/a " or "/p "
        )
        {
            line.Take(length, TokenKind.Key);
        }
        else if (word.Equals("echo", StringComparison.OrdinalIgnoreCase))
        {
            line.Take(length, TokenKind.Keyword);
            // echo on and echo off switch, anything else is text to print
            var after = line.Rest.Trim();
            if (
                !after.Equals("on", StringComparison.OrdinalIgnoreCase)
                && !after.Equals("off", StringComparison.OrdinalIgnoreCase)
            )
            {
                CodeState.TryPush(ref state, _echoed);
            }
        }
        else
        {
            line.Take(length, IsKeyword(word) ? TokenKind.Keyword : TokenKind.Text);
        }
    }

    /// <summary>%name%, !name!, %1, %~dp0 and the %%i of a for.</summary>
    private static void ReadVariable(ref CodeLine line)
    {
        var mark = line.Current;
        var at = mark is '%' && line.Peek(1) is '%' ? 2 : 1;
        var next = line.Peek(at);
        var length = 0;
        if (mark is '%' && next is '~')
        {
            length = at + 1 + line.Count(IsWord, at + 1);
        }
        else if (at == 2)
        {
            length = char.IsAsciiLetter(next) ? 3 : 0;
        }
        else if (mark is '%' && (char.IsAsciiDigit(next) || next is '*'))
        {
            length = 2;
        }
        else if (!char.IsWhiteSpace(next))
        {
            var rest = line.Rest;
            var close = rest[1..Math.Min(rest.Length, MaxName)].IndexOf(mark);
            length = close > 0 ? close + 2 : 0;
        }
        if (length > 0)
        {
            line.Take(length, TokenKind.Key);
        }
        else
        {
            line.Take(at);
        }
    }

    /// <summary>A line after one that ended in <c>^</c>: its start is no start of a line.</summary>
    private sealed class NextLine(BatLanguage language) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state) => language.Read(ref line, state);
    }

    /// <summary>
    /// Text with variables: a string up to its quote, or what echo prints up to the next command, which stays.
    /// </summary>
    private sealed class Text(TokenKind kind, string ends) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var quoted = kind is TokenKind.String;
            // what echo prints goes on after a ^ at the end
            if (!quoted && line.Rest.TrimEnd() is "^")
            {
                line.Defer(this, "", 0);
            }
            if (line.Current is '%' or '!')
            {
                ReadVariable(ref line);
                return state;
            }
            if (ends.Contains(line.Current, StringComparison.Ordinal))
            {
                if (quoted)
                {
                    line.Take(1, kind);
                }
                return state!.Outer;
            }
            var length = !quoted && line.Current is '^' ? 2 : 1;
            var rest = line.Rest;
            while (
                length < rest.Length
                && rest[length] is not ('%' or '!')
                && !ends.Contains(rest[length], StringComparison.Ordinal)
            )
            {
                // ^& is no next command; the last ^ is left to be seen
                if (!quoted && rest[length] is '^' && rest[(length + 1)..].IsWhiteSpace())
                {
                    break;
                }
                length += !quoted && rest[length] is '^' ? 2 : 1;
            }
            line.Take(length, kind);
            return state;
        }
    }
}

/// <summary>The rest of a line that ended in a backslash: its start is no start of a rule or an instruction.</summary>
internal sealed class Continued : CodeContext
{
    private readonly ContinuingLanguage _language;

    public Continued(ContinuingLanguage language)
    {
        _language = language;
        EndsWithLine = true;
    }

    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        if (line.Position == line.Indent)
        {
            _language.Continue(ref line);
        }
        return _language.Read(ref line, state);
    }
}

/// <summary>A language of lines that a backslash at their end joins to the next.</summary>
internal abstract class ContinuingLanguage : CodeLanguage
{
    private readonly Continued _continued;

    protected ContinuingLanguage(string keywords, bool ignoreCase = false)
        : base(keywords, ignoreCase)
    {
        _continued = new(this);
    }

    /// <summary>Keeps the next line a part of this one when this one ends in a backslash.</summary>
    public void Continue(ref CodeLine line)
    {
        if (line.Text.TrimEnd().EndsWith('\\'))
        {
            line.Defer(_continued, "", 0);
        }
    }

    /// <summary>Whether the position is where the line, not a continued one, starts.</summary>
    protected static bool AtStart(ref CodeLine line, CodeState? state) => state is null && line.Position == line.Indent;
}

internal sealed class MakeLanguage : ContinuingLanguage
{
    private readonly Delimited[] _strings;

    public MakeLanguage()
        : base("define else endef endif export ifdef ifeq ifndef ifneq include override sinclude unexport vpath")
    {
        CodeReader variable = (ref line, ref state) => TryReadVariable(ref line);
        _strings =
        [
            new("\"", "\"", TokenKind.String)
            {
                Escape = '\\',
                HoleMark = '$',
                Hole = variable,
                EndsWithLine = true,
            },
            new("'", "'", TokenKind.String)
            {
                HoleMark = '$',
                Hole = variable,
                EndsWithLine = true,
            },
        ];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        var recipe = line.Text is ['\t', ..];
        if (AtStart(ref line, state) && TryReadLineStart(ref line, recipe))
        {
            return true;
        }
        // what only a command has goes first: its - is no option
        if (recipe && TryReadCommandMark(ref line, ref state))
        {
            return true;
        }
        switch (line.Current)
        {
            case '#' when line.Peek(-1) is not '\\':
                line.TakeRest(TokenKind.Comment);
                return true;
            case '\\':
                line.Take(2);
                return true;
            case '$':
                ReadDollar(ref line);
                return true;
            case var c when IsNamePart(c):
                ReadOptionOrName(ref line, recipe);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Keeps a continued line's next one a part of it, and reads what only stands at a line's start; false, having
    /// taken nothing, when the line sets no variable and starts no rule.
    /// </summary>
    private bool TryReadLineStart(ref CodeLine line, bool recipe)
    {
        Continue(ref line);
        return !recipe && TryReadDefinition(ref line);
    }

    /// <summary>A quote of the shell, or one of make's own marks before a command.</summary>
    private bool TryReadCommandMark(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '"' or '\'':
                state = _strings[line.Current is '"' ? 0 : 1].Open(ref line, state);
                return true;
            case '@' or '-' or '+' when line.Position == line.Indent:
                line.Take(1, TokenKind.Keyword);
                return true;
            default:
                return false;
        }
    }

    /// <summary>A variable, or a dollar that starts none.</summary>
    private static void ReadDollar(ref CodeLine line)
    {
        if (!TryReadVariable(ref line))
        {
            line.Take(1);
        }
    }

    private static bool IsNamePart(char c) => IsWord(c) || c is '-' or '.';

    /// <summary>A command's option, or a name or a word; a directive, which starts its line, is a keyword.</summary>
    private void ReadOptionOrName(ref CodeLine line, bool recipe)
    {
        // an option is a - with a blank before it and something after it
        if (line.Current is '-' && line.AfterBlank && !char.IsWhiteSpace(line.Peek(1)) && line.Peek(1) is not '\0')
        {
            line.Take(line.Count(static c => IsWord(c) || c is '-'), TokenKind.Key);
            return;
        }
        var length = line.Count(IsNamePart);
        var keyword = !recipe && line.Previous is '\0' && IsKeyword(line.Rest[..length].TrimStart('-'));
        line.Take(length, keyword ? TokenKind.Keyword : TokenKind.Text);
    }

    /// <summary>The name of a variable that is set, or the targets of a rule.</summary>
    private bool TryReadDefinition(ref CodeLine line)
    {
        var rest = line.Rest;
        var at = rest.IndexOfAny(':', '=', '#');
        if (at <= 0 || rest[at] is '#')
        {
            return false;
        }
        var assigns = rest[at] is '=' || rest[at..].TrimStart(':').StartsWith("=");
        var name = rest[..at].TrimEnd();
        if (assigns && rest[at] is '=' && name[^1] is '?' or '+' or '!')
        {
            name = name[..^1].TrimEnd();
        }
        var blank = name.IndexOfAny(' ', '\t');
        if (blank >= 0 && name[..blank] is "export" or "override")
        {
            line.Take(blank, TokenKind.Keyword);
            line.TakeBlanks();
            name = name[blank..].TrimStart();
        }
        else if (blank >= 0 && IsKeyword(name[..blank]))
        {
            // another directive is no name
            return false;
        }
        line.Take(name.Length, name is ['.', ..] ? TokenKind.Keyword : TokenKind.Key);
        return true;
    }

    /// <summary>$(name), ${name}, $@ and $$; of a function such as $(shell …) the start.</summary>
    private static bool TryReadVariable(ref CodeLine line)
    {
        var next = line.Peek(1);
        if (next is '\0' || char.IsWhiteSpace(next))
        {
            return false;
        }
        var length = 2;
        if (next is '(' or '{')
        {
            length += line.Count(IsNamePart, 2);
            length += line.Peek(length) is ')' or '}' ? 1 : 0;
        }
        line.Take(length, TokenKind.Key);
        return true;
    }
}

/// <summary>Dockerfiles; what RUN runs is read as a shell script, heredocs included.</summary>
internal sealed class DockerLanguage : ContinuingLanguage
{
    private readonly Run _run;

    public DockerLanguage(CodeLanguage shell)
        : base(
            "add arg cmd copy entrypoint env expose from healthcheck label maintainer onbuild run shell stopsignal "
                + "user volume workdir",
            ignoreCase: true
        )
    {
        _run = new(shell);
        CodeReader variable = (ref line, ref state) => TryReadVariable(ref line);
        Blocks =
        [
            new("\"", "\"", TokenKind.String)
            {
                Escape = '\\',
                HoleMark = '$',
                Hole = variable,
                EndsWithLine = true,
            },
            new("'", "'", TokenKind.String) { EndsWithLine = true },
        ];
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        if (line.Position == line.Indent)
        {
            if (line.Current is '#')
            {
                line.TakeRest(TokenKind.Comment);
                return true;
            }
            if (state is null)
            {
                Continue(ref line);
            }
        }
        switch (line.Current)
        {
            case '$':
                if (!TryReadVariable(ref line))
                {
                    line.Take(1);
                }
                return true;
            case '\\':
                line.Take(2);
                return true;
            case '<' when line.Peek(1) is '<':
                ShellLanguage.ReadHeredoc(ref line);
                return true;
            case '-' when line.Peek(1) is '-' && line.AfterBlank:
                line.Take(line.Count(c => IsWord(c) || c is '-'), TokenKind.Key);
                return true;
            case var c when char.IsAsciiLetter(c):
                ReadInstruction(ref line, ref state);
                return true;
            default:
                return false;
        }
    }

    private void ReadInstruction(ref CodeLine line, ref CodeState? state)
    {
        var length = line.Count(c => IsWord(c) || c is '-' or '.' or '/' or ':');
        var word = line.Rest[..length];
        var first =
            state is null
            && (line.Position == line.Indent || line.Keyword.Equals("onbuild", StringComparison.OrdinalIgnoreCase));
        // HEALTHCHECK's CMD, which may stand on a continued line
        var keyword =
            (first && IsKeyword(word))
            || (
                word is "CMD"
                && (
                    line.Position == line.Indent
                    || line.Keyword.Equals("healthcheck", StringComparison.OrdinalIgnoreCase)
                )
            )
            || (
                word.Equals("as", StringComparison.OrdinalIgnoreCase)
                && line.Keyword.Equals("from", StringComparison.OrdinalIgnoreCase)
            );
        var run = keyword && word.Equals("run", StringComparison.OrdinalIgnoreCase);
        line.Take(length, keyword ? TokenKind.Keyword : TokenKind.Text);
        if (run && !line.Rest.IsWhiteSpace())
        {
            CodeState.TryPush(ref state, _run);
        }
    }

    private static bool TryReadVariable(ref CodeLine line)
    {
        var braced = line.Peek(1) is '{';
        var length = line.Count(IsWord, braced ? 2 : 1);
        if (length == 0)
        {
            return false;
        }
        length += braced ? 2 : 1;
        length += braced && line.Peek(length) is '}' ? 1 : 0;
        line.Take(length, TokenKind.Key);
        return true;
    }

    /// <summary>The shell's lines: continued ones, and those of its heredocs and unclosed strings.</summary>
    private sealed class Run(CodeLanguage shell) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            // a comment line does not end the instruction it stands in
            if (state!.Inner is null && line.Position == line.Indent && line.Current is '#')
            {
                line.TakeRest(TokenKind.Comment);
                return state;
            }
            var continued = line.Text.TrimEnd().EndsWith('\\');
            var inner = shell.ReadPart(ref line, line.Rest.Length, state.Inner);
            return inner is null && !continued ? state.Outer : state.With(inner);
        }
    }
}
