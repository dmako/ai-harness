namespace Harness.Ui.Highlighting;

/// <summary>
/// What shells share: words that may hold almost anything, keywords only where a command may stand, options, variables
/// and commands inside strings.
/// </summary>
internal abstract class ScriptLanguage : CodeLanguage
{
    private readonly Nested _commands;

    /// <summary>What a command may follow, besides a keyword and the start of the line.</summary>
    private readonly string _beforeCommand;

    protected ScriptLanguage(string keywords, string beforeCommand, bool ignoreCase = false)
        : base(keywords, ignoreCase)
    {
        _commands = new(this, "(");
        _beforeCommand = beforeCommand;
    }

    protected static bool ReadComment(ref CodeLine line)
    {
        if (line.Current is not '#' || !(line.AfterBlank || line.Peek(-1) is ';' or '(' or ')' or '{' or '}' or '|'))
        {
            return false;
        }
        line.TakeRest(TokenKind.Comment);
        return true;
    }

    /// <summary>Reads a bracket whose closing one matters: a ) of a script is not one of the string around it.</summary>
    protected bool ReadBracket(ref CodeLine line, ref CodeState? state) => _commands.Open(ref line, ref state);

    /// <summary>Whether a command, and so a keyword, may stand here.</summary>
    protected bool AtCommand(ref CodeLine line) =>
        line.Previous is var previous
        && (previous is '\0' || _beforeCommand.Contains(previous, StringComparison.Ordinal) || line.AfterKeyword);

    /// <summary>Reads what a $ starts, in code and in strings; false for a $ alone.</summary>
    protected bool ReadDollar(ref CodeLine line, ref CodeState? state)
    {
        var next = line.Peek(1);
        if (next is '(')
        {
            if (CodeState.TryPush(ref state, _commands, ")"))
            {
                line.Take(2);
                return true;
            }
            return false;
        }
        int length;
        if (next is '{')
        {
            length = 2 + line.Count(c => c is not ('}' or '"' or '\'' or '$' or '`') && !char.IsWhiteSpace(c), 2);
            length += line.Peek(length) is '}' ? 1 : 0;
        }
        else if (char.IsLetter(next) || next is '_')
        {
            length = 1 + NameLength(ref line);
        }
        else if (char.IsAsciiDigit(next) || SpecialVariables.Contains(next, StringComparison.Ordinal))
        {
            length = 2;
        }
        else
        {
            return false;
        }
        line.Take(length, TokenKind.Key);
        return true;
    }

    /// <summary>The variables named by one character.</summary>
    protected abstract string SpecialVariables { get; }

    /// <summary>The length of the variable's name after the $.</summary>
    protected virtual int NameLength(ref CodeLine line) => line.Count(IsWord, 1);
}

internal sealed class ShellLanguage : ScriptLanguage
{
    private static readonly Heredoc Document = new();
    private static readonly Delimited Ansi = new("$'", "'", TokenKind.String) { Escape = '\\' };

    public ShellLanguage()
        : base(
            """
            alias break case continue declare do done elif else esac eval exec exit export fi for function if local
            readonly return select set shift source then time trap typeset unalias unset until while
            """,
            ";|&(){}!`"
        )
    {
        Blocks =
        [
            new("\"", "\"", TokenKind.String)
            {
                Escape = '\\',
                HoleMark = '$',
                Hole = ReadDollar,
            },
            new("'", "'", TokenKind.String),
        ];
    }

    protected override string SpecialVariables => "?#!@*$-";

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '"' or '\'':
                return false;
            case '#' when ReadComment(ref line):
                return true;
            case '\\':
                line.Take(2);
                return true;
            case '$' when line.Peek(1) is '\'':
                state = Ansi.Open(ref line, state);
                return true;
            case '$':
                if (!ReadDollar(ref line, ref state))
                {
                    line.Take(1);
                }
                return true;
            case '(':
                return ReadBracket(ref line, ref state);
            case '<' when line.StartsWith("<<<"):
                line.Take(3);
                return true;
            // in (( )) it shifts bits
            case '<' when line.StartsWith("<<") && state is not { End: ")", Outer.End: ")" }:
                ReadHeredoc(ref line);
                return true;
            case var c when IsPlain(c):
                ReadCommandWord(ref line);
                return true;
            default:
                line.Take(1);
                return true;
        }
    }

    private static bool IsPlain(char c) =>
        !char.IsWhiteSpace(c) && !";|&()<>{}\"'$\\`=!".Contains(c, StringComparison.Ordinal);

    internal static void ReadHeredoc(ref CodeLine line)
    {
        var tabs = line.Peek(2) is '-';
        line.Take(tabs ? 3 : 2);
        var blanks = line.Count(c => c is ' ' or '\t');
        var length = line.Count(
            c => !char.IsWhiteSpace(c) && c is not (';' or '|' or '&' or '(' or ')' or '<' or '>'),
            blanks
        );
        var end = line.Rest.Slice(blanks, length).ToString();
        end = end.Replace("\"", "", StringComparison.Ordinal)
            .Replace("'", "", StringComparison.Ordinal)
            .Replace("\\", "", StringComparison.Ordinal);
        if (end.Length > 0 && (char.IsLetter(end[0]) || end[0] is '_'))
        {
            line.Take(blanks);
            line.Take(length, TokenKind.String);
            line.Defer(Document, end, tabs ? 1 : 0);
        }
    }

    private void ReadCommandWord(ref CodeLine line)
    {
        var length = line.Count(IsPlain);
        var word = line.Rest[..length];
        var name = word is [.. var start, '+'] ? start : word;
        TokenKind kind;
        if (line.Peek(length) is '=' && (line.AfterBlank || AtCommand(ref line)) && IsName(name))
        {
            line.Take(name.Length, TokenKind.Key);
            line.Take(length - name.Length + 1);
            return;
        }
        if (word.Length > 1 && word[0] is '-' && line.AfterBlank)
        {
            kind = TokenKind.Key;
        }
        else if (char.IsAsciiDigit(word[0]) && word.IndexOfAnyExcept("0123456789.") < 0)
        {
            kind = TokenKind.Number;
        }
        else
        {
            var keyword = word is "in" ? IsIn(ref line) : AtCommand(ref line) && IsKeyword(word);
            kind = keyword ? TokenKind.Keyword : TokenKind.Text;
        }
        line.Take(length, kind);
    }

    /// <summary>Whether an <c>in</c> here belongs to a case, or to a for or select after its one name.</summary>
    private static bool IsIn(ref CodeLine line)
    {
        if (line.Keyword is not ("for" or "select"))
        {
            return line.Keyword is "case";
        }
        var name = line.SinceKeyword.TrimStart();
        var blank = name.IndexOfAny(' ', '\t');
        return blank > 0 && name[blank..].IsWhiteSpace();
    }

    private static bool IsName(ReadOnlySpan<char> word)
    {
        foreach (var c in word)
        {
            if (!IsWord(c) && c is not ('[' or ']'))
            {
                return false;
            }
        }
        return word.Length > 0 && !char.IsAsciiDigit(word[0]);
    }

    /// <summary>A heredoc's lines up to its end word; a size of 1 lets tabs stand before it (<c>&lt;&lt;-</c>).</summary>
    private sealed class Heredoc : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var text = line.Rest.TrimEnd('\r');
            if (state!.Size == 1)
            {
                text = text.TrimStart('\t');
            }
            line.TakeRest(TokenKind.String);
            return text.SequenceEqual(state.End) ? state.Outer : state;
        }
    }
}

internal sealed class PowerShellLanguage : ScriptLanguage
{
    private static readonly HereString Document = new();

    /// <summary>The operators spelled as words, without the c or i that may stand before a comparison.</summary>
    private static readonly CodeLanguage Operators = new(
        """
        and as band bnot bor bxor contains eq ge gt in is isnot join le like lt match ne not notcontains notin notlike
        notmatch or replace shl shr split xor
        """,
        ignoreCase: true
    );

    public PowerShellLanguage()
        : base(
            """
            begin break catch class continue data do dynamicparam else elseif end enum exit filter finally for foreach
            function if param process return switch throw trap try until using while
            """,
            ";|&({})=!",
            ignoreCase: true
        )
    {
        Blocks =
        [
            new("<#", "#>", TokenKind.Comment),
            new("\"", "\"", TokenKind.String)
            {
                Escape = '`',
                Doubled = true,
                HoleMark = '$',
                Hole = ReadDollar,
            },
            new("'", "'", TokenKind.String) { Doubled = true },
        ];
    }

    protected override string SpecialVariables => "?$^";

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        switch (line.Current)
        {
            case '#' when ReadComment(ref line):
                return true;
            case '`':
                line.Take(2);
                return true;
            case '$':
                if (!ReadDollar(ref line, ref state))
                {
                    line.Take(1);
                }
                return true;
            case '(':
                return ReadBracket(ref line, ref state);
            case '@' when line.Peek(1) is '"' or '\'' && line.Rest[2..].IsWhiteSpace():
                CodeState.TryPush(ref state, Document, line.Peek(1) + "@");
                line.TakeRest(TokenKind.String);
                return true;
            case '-' when char.IsLetter(line.Peek(1)) || line.Peek(1) is '-':
                ReadOption(ref line);
                return true;
            case var c when char.IsLetter(c) || c is '_':
                ReadCommandWord(ref line);
                return true;
            default:
                return false;
        }
    }

    /// <summary>The name with its scope or drive: $env:PATH.</summary>
    protected override int NameLength(ref CodeLine line)
    {
        var length = line.Count(IsWord, 1);
        return line.Peek(1 + length) is ':' && IsWord(line.Peek(2 + length))
            ? length + 1 + line.Count(IsWord, 2 + length)
            : length;
    }

    private static void ReadOption(ref CodeLine line)
    {
        var length = 1 + line.Count(c => IsWord(c) || c is '-', 1);
        var word = line.Rest[1..length];
        var option = line.AfterBlank || line.Peek(-1) is '(' or ',' ? TokenKind.Key : TokenKind.Text;
        var keyword =
            Operators.IsKeyword(word) || (word[0] is 'c' or 'i' or 'C' or 'I' && Operators.IsKeyword(word[1..]));
        line.Take(length, keyword ? TokenKind.Keyword : option);
    }

    private void ReadCommandWord(ref CodeLine line)
    {
        var length = line.Count(c => IsWord(c) || c is '-' or '.' or ':' or '\\' or '/');
        var word = line.Rest[..length];
        var after = line.Rest[length..].TrimStart();
        var next = after.IsEmpty ? '\0' : after[0];
        var kind = TokenKind.Text;
        // a name in a hash table: @{ Name = 1 }
        if (next is '=' && AtCommand(ref line))
        {
            kind = TokenKind.Key;
        }
        else if (
            (IsKeyword(word) && AtCommand(ref line))
            || (
                word.Equals("in", StringComparison.OrdinalIgnoreCase)
                && line.Keyword.Equals("foreach", StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            kind = TokenKind.Keyword;
        }
        line.Take(length, kind);
    }

    /// <summary>A here-string's lines up to its closing mark, which starts a line.</summary>
    private sealed class HereString : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            if (line.StartsWith(state!.End))
            {
                line.Take(state.End.Length, TokenKind.String);
                return state.Outer;
            }
            line.TakeRest(TokenKind.String);
            return state;
        }
    }
}
