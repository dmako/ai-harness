using System.Globalization;
using System.Numerics;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

internal abstract record GoNode(int Line);

internal sealed record GoTextNode(string Text, int Line) : GoNode(Line);

internal sealed record GoActionNode(GoPipe Pipe, int Line) : GoNode(Line);

internal sealed record GoIfNode(GoPipe Pipe, GoNode[] Then, GoNode[] Else, bool With, int Line) : GoNode(Line);

internal sealed record GoRangeNode(GoPipe Pipe, GoNode[] Body, GoNode[] Else, int Line) : GoNode(Line);

internal sealed record GoTemplateNode(string Name, GoPipe? Pipe, int Line) : GoNode(Line);

internal sealed record GoJumpNode(bool Break, int Line) : GoNode(Line);

/// <summary>An argument or the first word of a command.</summary>
internal abstract record GoTerm(int Line);

internal sealed record GoPipe(string[] Declared, bool Assigns, GoCommand[] Commands, int Line) : GoTerm(Line);

internal sealed record GoCommand(GoTerm[] Terms, int Line);

internal sealed record GoDot(int Line) : GoTerm(Line);

internal sealed record GoNil(int Line) : GoTerm(Line);

internal sealed record GoField(string[] Names, int Line) : GoTerm(Line);

internal sealed record GoVariable(string Name, string[] Names, int Line) : GoTerm(Line);

internal sealed record GoChain(GoTerm Term, string[] Names, int Line) : GoTerm(Line);

internal sealed record GoCall(string Name, int Line) : GoTerm(Line);

/// <param name="Value">string, bool, long or double.</param>
/// <param name="Integer">The number as an integer, if it is one, for a parameter that takes one.</param>
internal sealed record GoConstant(object Value, long? Integer, int Line) : GoTerm(Line);

/// <summary>A parsed template: its body and where it stands, for messages.</summary>
internal sealed record GoTemplate(string Name, string File, GoNode[] Body)
{
    /// <summary>Only white space and comments: Go lets such a definition not replace another.</summary>
    public bool Empty =>
        Array.TrueForAll(
            Body,
            node => node is GoTextNode { Text: var text } && text.Trim(" \t\r\n\v\f\u0085\u00A0").Length is 0
        );
}

/// <summary>Parses a Go template with everything it defines.</summary>
internal sealed class GoParser
{
    private readonly List<GoLexeme> _lexemes;
    private readonly string _file;
    private readonly Dictionary<string, GoTemplate> _templates = new(StringComparer.Ordinal);
    private List<string> _variables = ["$"];
    private int _at;
    private int _ranges;

    private GoParser(string file, List<GoLexeme> lexemes) => (_file, _lexemes) = (file, lexemes);

    /// <summary>The template under its own name, and the ones it defines.</summary>
    public static Dictionary<string, GoTemplate> Parse(string name, string file, string text, HelmBudget budget)
    {
        budget.Charge(text.Length);
        var parser = new GoParser(file, GoLexer.Read(text, budget));
        List<GoNode> body = [];
        while (parser.Peek().Kind is not GoToken.End)
        {
            if (parser.Define())
            {
                continue;
            }

            if (parser.Node() is { } node)
            {
                body.Add(node);
            }
            else
            {
                throw parser.Bad($"unexpected {{{{{parser.Previous()}}}}}");
            }
        }

        parser.Add(name, body);
        return parser._templates;
    }

    private GoLexeme Peek() => _lexemes[_at];

    private GoLexeme Next() => _lexemes[_at] is { Kind: GoToken.End } end ? end : _lexemes[_at++];

    private GoLexeme NextWord()
    {
        Skip();
        return Next();
    }

    private GoLexeme PeekWord()
    {
        Skip();
        return Peek();
    }

    private void Skip()
    {
        while (Peek().Kind is GoToken.Space)
        {
            _at++;
        }
    }

    private string Previous() => _at > 0 ? _lexemes[_at - 1].Text : "";

    private HelmException Bad(string what) => GoLexer.Bad(Peek().Line, what);

    private static HelmException Unexpected(GoLexeme found, string where) =>
        GoLexer.Bad(found.Line, found.Kind is GoToken.End ? "unexpected EOF" : $"unexpected '{found.Text}' in {where}");

    private void Add(string name, List<GoNode> body)
    {
        var template = new GoTemplate(name, _file, [.. body]);
        if (!_templates.TryGetValue(name, out var known) || known.Empty)
        {
            _templates[name] = template;
        }
        else if (!template.Empty)
        {
            throw Bad($"multiple definition of template \"{name}\"");
        }
    }

    /// <summary>A definition at the top of the file; false, with nothing read, for anything else.</summary>
    private bool Define()
    {
        var start = _at;
        if (Next().Kind is not GoToken.Open || NextWord() is not { Kind: GoToken.Keyword, Text: "define" })
        {
            _at = start;
            return false;
        }

        var name = Name("define clause");
        Close("define clause");
        Definition(name);
        return true;
    }

    private void Definition(string name)
    {
        var (variables, ranges) = (_variables, _ranges);
        (_variables, _ranges) = (["$"], 0);
        var body = List(out var end);
        if (end is not "end")
        {
            throw Bad("unexpected {{else}} in define clause");
        }

        (_variables, _ranges) = (variables, ranges);
        Add(name, body);
    }

    private string Name(string where)
    {
        var name = NextWord();
        return name.Kind is GoToken.String ? GoLexer.Unquote(name.Text, name.Line) : throw Unexpected(name, where);
    }

    private void Close(string where)
    {
        var close = NextWord();
        if (close.Kind is not GoToken.Close)
        {
            throw Unexpected(close, where);
        }
    }

    /// <summary>The nodes up to an end or an else, which it names.</summary>
    private List<GoNode> List(out string end)
    {
        List<GoNode> nodes = [];
        while (PeekWord().Kind is not GoToken.End)
        {
            if (Node() is not { } node)
            {
                // "end" with its closing delimiter read, or "else" with what follows it still to come
                end = Previous() is "else" ? "else" : "end";
                return nodes;
            }

            nodes.Add(node);
        }

        throw Bad("unexpected EOF");
    }

    /// <summary>One text or action; null for an end or an else.</summary>
    private GoNode? Node()
    {
        HelmBudget.Stack();
        var token = NextWord();
        if (token.Kind is GoToken.Text)
        {
            return new GoTextNode(token.Text, token.Line);
        }

        if (token.Kind is not GoToken.Open)
        {
            throw Unexpected(token, "input");
        }

        var word = PeekWord();
        if (word.Kind is not GoToken.Keyword)
        {
            return new GoActionNode(Pipeline("command", GoToken.Close), word.Line);
        }

        Next();
        switch (word.Text)
        {
            case "if" or "with" or "range":
                return Control(word);
            case "end":
                Close("end");
                return null;
            case "else":
                return null;
            case "break" or "continue":
                Close($"{{{{{word.Text}}}}}");
                return _ranges > 0
                    ? new GoJumpNode(word.Text is "break", word.Line)
                    : throw Bad($"{{{{{word.Text}}}}} outside {{{{range}}}}");
            case "template":
                var name = Name("template clause");
                if (PeekWord().Kind is GoToken.Close)
                {
                    Next();
                    return new GoTemplateNode(name, null, word.Line);
                }

                return new GoTemplateNode(name, Pipeline("template clause", GoToken.Close), word.Line);
            case "block":
                var block = Name("block clause");
                var pipe = Pipeline("block clause", GoToken.Close);
                Definition(block);
                return new GoTemplateNode(block, pipe, word.Line);
            default:
                throw Unexpected(word, "command");
        }
    }

    private GoNode Control(GoLexeme word)
    {
        HelmBudget.Stack();
        var count = _variables.Count;
        var pipe = Pipeline(word.Text, GoToken.Close);
        _ranges += word.Text is "range" ? 1 : 0;
        var then = List(out var end);
        _ranges -= word.Text is "range" ? 1 : 0;
        List<GoNode> otherwise = [];
        if (end is "else")
        {
            var next = PeekWord();
            if (next is { Kind: GoToken.Keyword, Text: "if" or "with" } && next.Text == word.Text)
            {
                Next();
                otherwise.Add(Control(next));
            }
            else
            {
                Close("else");
                otherwise = List(out end);
                if (end is not "end")
                {
                    throw Bad("expected end; found {{else}}");
                }
            }
        }

        _variables.RemoveRange(count, _variables.Count - count);
        return word.Text is "range"
            ? new GoRangeNode(pipe, [.. then], [.. otherwise], word.Line)
            : new GoIfNode(pipe, [.. then], [.. otherwise], word.Text is "with", word.Line);
    }

    private GoPipe Pipeline(string where, GoToken end)
    {
        HelmBudget.Stack();
        var line = PeekWord().Line;
        var declared = Declarations(where, out var assigns);
        List<GoCommand> commands = [];
        while (true)
        {
            var token = NextWord();
            if (token.Kind == end)
            {
                break;
            }

            if (
                token.Kind
                is GoToken.Bool
                    or GoToken.Character
                    or GoToken.Dot
                    or GoToken.Field
                    or GoToken.Identifier
                    or GoToken.Number
                    or GoToken.Nil
                    or GoToken.String
                    or GoToken.Variable
                    or GoToken.Left
            )
            {
                _at--;
                commands.Add(Command());
            }
            else
            {
                throw Unexpected(token, where);
            }
        }

        if (commands.Count is 0)
        {
            throw Bad($"missing value for {where}");
        }

        if (commands.Skip(1).Any(command => command.Terms[0] is GoDot or GoNil or GoConstant))
        {
            throw Bad("non executable command in pipeline");
        }

        return new([.. declared], assigns, [.. commands], line);
    }

    /// <summary>What stands before := or =; nothing is read when there is none.</summary>
    private List<string> Declarations(string where, out bool assigns)
    {
        assigns = false;
        List<string> declared = [];
        while (PeekWord().Kind is GoToken.Variable)
        {
            var start = _at;
            var variable = Next();
            var next = PeekWord();
            if (next.Kind is GoToken.Assign or GoToken.Declare)
            {
                Next();
                assigns = next.Kind is GoToken.Assign;
                Declare(variable);
                break;
            }

            if (next.Kind is not GoToken.Comma)
            {
                _at = start;
                break;
            }

            Next();
            Declare(variable);
            if (where is not "range" || declared.Count >= 2)
            {
                throw Bad($"too many declarations in {where}");
            }

            if (PeekWord().Kind is not (GoToken.Variable or GoToken.Close or GoToken.Right))
            {
                throw Bad("range can only initialize variables");
            }
        }

        return declared;

        void Declare(GoLexeme variable)
        {
            declared.Add(variable.Text);
            _variables.Add(variable.Text);
        }
    }

    private GoCommand Command()
    {
        var line = PeekWord().Line;
        List<GoTerm> terms = [];
        while (true)
        {
            Skip();
            if (Operand() is { } operand)
            {
                terms.Add(operand);
            }

            var token = Next();
            if (token.Kind is GoToken.Space)
            {
                continue;
            }

            if (token.Kind is GoToken.Close or GoToken.Right)
            {
                _at--;
            }
            else if (token.Kind is not GoToken.Pipe)
            {
                throw Unexpected(token, "operand");
            }

            break;
        }

        return terms.Count > 0 ? new([.. terms], line) : throw Bad("empty command");
    }

    private GoTerm? Operand()
    {
        if (Term() is not { } term)
        {
            return null;
        }

        List<string> names = [];
        while (Peek().Kind is GoToken.Field)
        {
            names.Add(Next().Text[1..]);
        }

        return names.Count is 0
            ? term
            : term switch
            {
                GoField field => field with { Names = [.. field.Names, .. names] },
                GoVariable variable => variable with { Names = [.. variable.Names, .. names] },
                GoConstant or GoNil or GoDot => throw Bad("unexpected . after a term"),
                _ => new GoChain(term, [.. names], term.Line),
            };
    }

    private GoTerm? Term()
    {
        var token = NextWord();
        switch (token.Kind)
        {
            case GoToken.Identifier:
                return HelmFunctions.IsKnown(token.Text)
                    ? new GoCall(token.Text, token.Line)
                    : throw HelmException.Unknown(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"line {token.Line}: function \"{token.Text}\" is not one harness knows of Helm"
                        )
                    );
            case GoToken.Dot:
                return new GoDot(token.Line);
            case GoToken.Nil:
                return new GoNil(token.Line);
            case GoToken.Variable:
                return _variables.Contains(token.Text)
                    ? new GoVariable(token.Text, [], token.Line)
                    : throw GoLexer.Bad(token.Line, $"undefined variable \"{token.Text}\"");
            case GoToken.Field:
                return new GoField([token.Text[1..]], token.Line);
            case GoToken.Bool:
                return new GoConstant(token.Text is "true", null, token.Line);
            case GoToken.Character:
                var letter = GoLexer.Unquote(token.Text, token.Line);
                return letter.EnumerateRunes().ToArray() is [var rune]
                    ? new GoConstant((long)rune.Value, rune.Value, token.Line)
                    : throw GoLexer.Bad(token.Line, "malformed character constant");
            case GoToken.Number:
                return Number(token);
            case GoToken.String:
                return new GoConstant(GoLexer.Unquote(token.Text, token.Line), null, token.Line);
            case GoToken.Left:
                return Pipeline("parenthesized pipeline", GoToken.Right);
            default:
                _at -= token.Kind is GoToken.End ? 0 : 1;
                return null;
        }
    }

    private static GoConstant Number(GoLexeme token)
    {
        var text = token.Text.Replace("_", "", StringComparison.Ordinal);
        if (Integer(text) is { } integer)
        {
            return integer >= long.MinValue && integer <= long.MaxValue
                ? new((long)integer, (long)integer, token.Line)
                : throw GoLexer.Bad(token.Line, $"{token.Text} overflows int");
        }

        if (text.AsSpan().ContainsAny('p', 'P'))
        {
            throw HelmException.Unsupported("a hexadecimal fraction");
        }

        if (
            text.AsSpan().IndexOfAny("xX") >= 0
            || text.AsSpan().IndexOfAny(".eE") < 0
            || !double.TryParse(
                text,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture,
                out var number
            )
            || !double.IsFinite(number)
        )
        {
            throw GoLexer.Bad(token.Line, $"bad number syntax: \"{token.Text}\"");
        }

        return new(number, double.IsInteger(number) && Math.Abs(number) < 1L << 62 ? (long)number : null, token.Line);
    }

    /// <summary>An integer in Go's notation: 0x, 0o, 0b, and octal for a leading zero.</summary>
    private static BigInteger? Integer(string text)
    {
        var digits = text.AsSpan(text[0] is '+' or '-' ? 1 : 0);
        var radix = 10;
        if (digits is ['0', var mark, ..] && digits.Length > 1)
        {
            (radix, var skip) = char.ToLowerInvariant(mark) switch
            {
                'x' => (16, 2),
                'o' => (8, 2),
                'b' => (2, 2),
                _ => (8, 1),
            };
            digits = digits[skip..];
        }

        if (digits.IsEmpty || digits.Length > 100)
        {
            return null;
        }

        var value = BigInteger.Zero;
        foreach (var letter in digits)
        {
            var digit = char.IsAsciiHexDigit(letter) ? Convert.ToInt32(letter.ToString(), 16) : radix;
            if (digit >= radix)
            {
                return null;
            }

            value = value * radix + digit;
        }

        return text[0] is '-' ? -value : value;
    }
}
