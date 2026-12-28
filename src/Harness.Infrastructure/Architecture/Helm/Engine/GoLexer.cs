using System.Globalization;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

internal enum GoToken
{
    Text,
    Open,
    Close,
    Space,
    Pipe,
    Left,
    Right,
    Assign,
    Declare,
    Comma,
    Dot,
    Nil,
    Bool,
    Field,
    Variable,
    Identifier,
    Keyword,
    Number,
    Character,
    String,
    End,
}

internal readonly record struct GoLexeme(GoToken Kind, string Text, int Line);

/// <summary>Cuts a Go template into text and the tokens of its actions, trim markers and comments applied.</summary>
internal sealed class GoLexer(string input, HelmBudget budget)
{
    private readonly List<GoLexeme> _lexemes = [];
    private int _at;
    private int _line = 1;

    public static List<GoLexeme> Read(string input, HelmBudget budget)
    {
        var lexer = new GoLexer(input, budget);
        lexer.Run();
        return lexer._lexemes;
    }

    public static HelmException Bad(int line, string what) =>
        HelmException.Chart(string.Create(CultureInfo.InvariantCulture, $"line {line}: {what}"));

    private void Run()
    {
        var trimmed = false;
        while (_at < input.Length)
        {
            var open = input.IndexOf("{{", _at, StringComparison.Ordinal);
            var end = open < 0 ? input.Length : open;
            var trims = open >= 0 && input.AsSpan(open + 2) is ['-', var after, ..] && IsSpace(after);
            var text = input.AsSpan(_at..end);
            text = trimmed ? text.TrimStart(" \t\r\n") : text;
            text = trims ? text.TrimEnd(" \t\r\n") : text;
            if (!text.IsEmpty)
            {
                Add(GoToken.Text, text.ToString());
            }

            Move(end);
            if (open < 0)
            {
                break;
            }

            Move(open + (trims ? 4 : 2));
            trimmed = input.AsSpan(_at).StartsWith("/*") ? Comment() : Action();
        }

        Add(GoToken.End, "EOF");
    }

    private bool Comment()
    {
        var end = input.IndexOf("*/", _at + 2, StringComparison.Ordinal);
        if (end < 0)
        {
            throw Bad(_line, "unclosed comment");
        }

        Move(end + 2);
        if (Closes() is not { } trims)
        {
            throw Bad(_line, "comment ends before closing delimiter");
        }

        Move(_at + (trims ? 4 : 2));
        return trims;
    }

    /// <summary>Whether an action ends here, and if so whether it trims what follows.</summary>
    private bool? Closes()
    {
        var rest = input.AsSpan(_at);
        if (rest is [var space, '-', '}', '}', ..] && IsSpace(space))
        {
            return true;
        }

        return rest.StartsWith("}}") ? false : null;
    }

    private bool Action()
    {
        Add(GoToken.Open, "{{");
        var depth = 0;
        while (true)
        {
            budget.Step();
            if (Closes() is { } trims)
            {
                if (depth > 0)
                {
                    throw Bad(_line, "unclosed left paren");
                }

                Add(GoToken.Close, "}}");
                Move(_at + (trims ? 4 : 2));
                return trims;
            }

            if (_at >= input.Length)
            {
                throw Bad(_line, "unclosed action");
            }

            Next(ref depth);
        }
    }

    /// <summary>The token that stands here in an action: space or punctuation, else an operand.</summary>
    private void Next(ref int depth)
    {
        switch (input[_at])
        {
            case ' ' or '\t' or '\r' or '\n':
                Spaces();
                break;
            case '(':
                depth++;
                Take(GoToken.Left, 1);
                break;
            case ')':
                if (--depth < 0)
                {
                    throw Bad(_line, "unexpected right paren");
                }

                Take(GoToken.Right, 1);
                break;
            case '|':
                Take(GoToken.Pipe, 1);
                break;
            case ',':
                Take(GoToken.Comma, 1);
                break;
            case '=':
                Take(GoToken.Assign, 1);
                break;
            case ':':
                Declare();
                break;
            default:
                Operand(input[_at]);
                break;
        }
    }

    private void Declare()
    {
        if (Peek(1) is not '=')
        {
            throw Bad(_line, "expected :=");
        }

        Take(GoToken.Declare, 2);
    }

    private void Operand(char first)
    {
        switch (first)
        {
            case '"' or '\'':
                Quoted(first);
                break;
            case '`':
                Raw();
                break;
            case '$':
                Take(GoToken.Variable, 1 + Word(1));
                Terminated();
                break;
            case '.' when !char.IsAsciiDigit(Peek(1)):
                Field();
                break;
            case '.' or '+' or '-' or (>= '0' and <= '9'):
                Number();
                break;
            default:
                Identifier();
                break;
        }
    }

    /// <summary>A field of a value, or the dot alone.</summary>
    private void Field()
    {
        var length = Word(1);
        Take(length is 0 ? GoToken.Dot : GoToken.Field, 1 + length);
        Terminated();
    }

    private void Spaces()
    {
        var end = _at;
        while (end < input.Length && IsSpace(input[end]))
        {
            end++;
        }

        // the last one may belong to the trim marker of the end
        if (input.AsSpan(end).StartsWith("-}}"))
        {
            end--;
        }

        if (end > _at)
        {
            Take(GoToken.Space, end - _at);
        }
    }

    private void Quoted(char quote)
    {
        var end = _at + 1;
        while (end < input.Length && input[end] is not '\n')
        {
            if (input[end] == quote)
            {
                Take(quote is '"' ? GoToken.String : GoToken.Character, end + 1 - _at);
                return;
            }

            end += input[end] is '\\' && end + 1 < input.Length && input[end + 1] is not '\n' ? 2 : 1;
        }

        throw Bad(_line, quote is '"' ? "unterminated quoted string" : "unterminated character constant");
    }

    private void Raw()
    {
        var end = input.IndexOf('`', _at + 1, StringComparison.Ordinal);
        if (end < 0)
        {
            throw Bad(_line, "unterminated raw quoted string");
        }

        Take(GoToken.String, end + 1 - _at);
    }

    private void Number()
    {
        var end = Scan(_at);
        // a sign right behind a number can only be that of 1+2i
        end = end < input.Length && input[end] is '+' or '-' ? Complex(end) : end;
        if (input[end - 1] is 'i')
        {
            throw HelmException.Unsupported("a complex number");
        }

        Take(GoToken.Number, end - _at);
    }

    private int Complex(int sign)
    {
        var end = Scan(sign);
        return input[end - 1] is 'i' ? end : throw Bad(_line, "bad number syntax");
    }

    /// <summary>Where a number ends, by the letters it may have. The parser decides whether it is one.</summary>
    private int Scan(int at)
    {
        const string Tens = "0123456789_";
        at = One(at, "+-");
        var (digits, power) = input.AsSpan(at) switch
        {
            ['0', 'x' or 'X', ..] => ("0123456789abcdefABCDEF_", "pP"),
            ['0', 'o' or 'O', ..] => ("01234567_", ""),
            ['0', 'b' or 'B', ..] => ("01_", ""),
            _ => (Tens, "eE"),
        };
        at = Many(digits is Tens ? at : at + 2, digits);
        var point = One(at, ".");
        at = point > at ? Many(point, digits) : at;
        var exponent = One(at, power);
        at = exponent > at ? Many(One(exponent, "+-"), Tens) : at;
        at = One(at, "i");
        return at < input.Length && Letter(input[at]) ? throw Bad(_line, "bad number syntax") : at;
    }

    /// <summary>The place behind one of the letters if it stands here, else the same place.</summary>
    private int One(int at, string letters) =>
        at < input.Length && letters.Contains(input[at], StringComparison.Ordinal) ? at + 1 : at;

    private int Many(int at, string letters)
    {
        var length = input.AsSpan(at).IndexOfAnyExcept(letters);
        return length < 0 ? input.Length : at + length;
    }

    private void Identifier()
    {
        var length = Word(0);
        if (length is 0)
        {
            throw Bad(_line, $"unexpected '{input[_at]}' in an action");
        }

        var word = input.Substring(_at, length);
        Take(
            word switch
            {
                "true" or "false" => GoToken.Bool,
                "nil" => GoToken.Nil,
                "block" or "break" or "continue" or "define" or "else" or "end" => GoToken.Keyword,
                "if" or "range" or "template" or "with" => GoToken.Keyword,
                _ => GoToken.Identifier,
            },
            length
        );
        Terminated();
    }

    private int Word(int from)
    {
        var end = _at + from;
        while (end < input.Length && Letter(input[end]))
        {
            end++;
        }

        return end - _at - from;
    }

    private static bool Letter(char letter) =>
        char.IsSurrogate(letter)
            ? throw HelmException.Unsupported("a name with letters outside the basic plane")
            : letter is '_' || char.IsLetter(letter) || char.IsDigit(letter);

    private void Terminated()
    {
        var next = Peek(0);
        if (!IsSpace(next) && next is not ('\0' or '.' or ',' or '|' or ':' or ')' or '(') && Closes() is null)
        {
            throw Bad(_line, $"bad character '{next}'");
        }
    }

    private char Peek(int ahead) => _at + ahead < input.Length ? input[_at + ahead] : '\0';

    private static bool IsSpace(char letter) => letter is ' ' or '\t' or '\r' or '\n';

    private void Take(GoToken kind, int length)
    {
        Add(kind, input.Substring(_at, length));
        Move(_at + length);
    }

    private void Move(int end)
    {
        _line += input.AsSpan(_at..end).Count('\n');
        _at = end;
    }

    private void Add(GoToken kind, string text)
    {
        budget.Value();
        _lexemes.Add(new(kind, text, _line));
    }

    /// <summary>The value of a string or character in Go's notation, its quotes included.</summary>
    public static string Unquote(string quoted, int line)
    {
        var inner = quoted[1..^1];
        if (quoted[0] is '`')
        {
            return inner.Replace("\r", "", StringComparison.Ordinal);
        }

        if (!inner.Contains('\\', StringComparison.Ordinal))
        {
            return inner;
        }

        using var bytes = new MemoryStream(inner.Length);
        for (var at = 0; at < inner.Length; )
        {
            var slash = inner.IndexOf('\\', at, StringComparison.Ordinal);
            var end = slash < 0 ? inner.Length : slash;
            bytes.Write(GoText.Encode(inner[at..end]));
            at = end;
            if (slash >= 0)
            {
                bytes.Write(Escape(inner, ref at, quoted[0], line));
            }
        }

        return GoText.Decode(bytes.ToArray());
    }

    private static byte[] Escape(string text, ref int at, char quote, int line)
    {
        var letter = text[at + 1];
        at += 2;
        switch (letter)
        {
            case 'x':
                return [(byte)Code(text, ref at, 2, 16, line)];
            case >= '0' and <= '7':
                at--;
                return Code(text, ref at, 3, 8, line) is <= 255 and var octal
                    ? [(byte)octal]
                    : throw Bad(line, "invalid syntax in a string");
            case 'u' or 'U':
                var length = letter is 'u' ? 4 : 8;
                return Rune.TryCreate(Code(text, ref at, length, 16, line), out var rune)
                    ? Encoding.UTF8.GetBytes(rune.ToString())
                    : throw Bad(line, "invalid syntax in a string");
        }

        var value = letter switch
        {
            'a' => '\a',
            'b' => '\b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            '\\' => '\\',
            _ when letter == quote => letter,
            _ => throw Bad(line, "invalid syntax in a string"),
        };
        return [(byte)value];
    }

    private static int Code(string text, ref int at, int length, int radix, int line)
    {
        var code = 0L;
        for (var count = 0; count < length; count++, at++)
        {
            if (
                at >= text.Length
                || !char.IsAsciiHexDigit(text[at])
                || (radix is 8 && text[at] is < '0' or > '7' and < 'A')
            )
            {
                throw Bad(line, "invalid syntax in a string");
            }

            code = code * radix + Convert.ToInt32(text[at].ToString(), 16);
        }

        return code <= int.MaxValue ? (int)code : -1;
    }
}
