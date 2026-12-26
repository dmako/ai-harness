using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>
/// YAML as go-yaml writes it, which decides how a manifest looks: keys in natural order, text plain where it may be,
/// long text folded at 80 columns, lists not indented under their key.
/// </summary>
internal sealed partial class GoYaml
{
    private const int Width = 80;
    private const int Indentation = 2;

    private readonly StringBuilder _text = new();
    private readonly HelmBudget _budget;
    private readonly bool _pretty;
    private int _column;
    private int _indent = -1;

    /// <summary>What was written last was white space, or only indentation on its line.</summary>
    private bool _space = true;
    private bool _indented = true;

    /// <summary>A block text that keeps its trailing lines leaves the document without a clear end.</summary>
    private GoYaml(HelmBudget budget, bool pretty) => (_budget, _pretty) = (budget, pretty);

    private enum Style
    {
        Plain,
        Single,
        Double,
        Literal,
    }

    /// <summary>
    /// toYaml, which goes through JSON; null where Go gives an error. <paramref name="pretty"/> is toYamlPretty: from
    /// the values themselves, lists indented, nothing folded.
    /// </summary>
    public static string? Write(object? value, HelmBudget budget, bool pretty = false)
    {
        // what JSON refuses, YAML never sees
        if (!pretty && GoJson.Write(value, budget) is null)
        {
            return null;
        }

        var yaml = new GoYaml(budget, pretty);
        yaml.Node(value, inMap: false);
        yaml.Line();
        return yaml._text.ToString().TrimSuffix("\n");
    }

    private void Node(object? value, bool inMap)
    {
        HelmBudget.Stack();
        _budget.Step();
        switch (value)
        {
            case null or GoTypedList { Nil: true } when !_pretty || value is null:
                Plain("null", breaks: true);
                break;
            case string text:
                Text(_pretty ? text : GoText.Clean(text), key: false);
                break;
            case bool flag:
                Plain(flag ? "true" : "false", breaks: true);
                break;
            case double number:
                Plain(_pretty ? Float(number) : GoJson.Number(number), breaks: true);
                break;
            case byte[] bytes:
                if (_pretty)
                {
                    throw HelmException.Unsupported("toYamlPretty of bytes");
                }

                Text(Convert.ToBase64String(bytes), key: false);
                break;
            case List<object?> list:
                List(list, inMap);
                break;
            case Dictionary<string, object?> table:
                Table(table);
                break;
            case GoObject other:
                if (_pretty)
                {
                    throw HelmException.Unsupported($"toYamlPretty of a {other.TypeName}");
                }

                Node(other.Plain, inMap);
                break;
            default:
                Plain(GoJson.Number(value), breaks: true);
                break;
        }
    }

    private static string Float(double number) =>
        number switch
        {
            double.PositiveInfinity => ".inf",
            double.NegativeInfinity => "-.inf",
            double.NaN => ".nan",
            _ => GoFormat.Shortest(number),
        };

    private void List(List<object?> list, bool inMap)
    {
        if (list.Count is 0)
        {
            Indicator("[", spaced: true, space: true, indentation: false);
            Indicator("]", spaced: false, space: false, indentation: false);
            return;
        }

        var before = Deeper(indentless: inMap && !_indented && !_pretty);
        foreach (var item in list)
        {
            Line();
            Indicator("-", spaced: true, space: false, indentation: true);
            Node(item, inMap: false);
        }

        _indent = before;
    }

    private void Table(Dictionary<string, object?> table)
    {
        if (table.Count is 0)
        {
            Indicator("{", spaced: true, space: true, indentation: false);
            Indicator("}", spaced: false, space: false, indentation: false);
            return;
        }

        var before = Deeper(indentless: false);
        List<string> keys = [.. table.Keys];
        keys.Sort(Natural);
        foreach (var key in keys)
        {
            var name = _pretty ? key : GoText.Clean(key);
            Line();
            if (Encoding.UTF8.GetByteCount(name) <= 128 && !name.AsSpan().ContainsAny(Breaks))
            {
                Text(name, key: true);
                Indicator(":", spaced: false, space: false, indentation: false);
            }
            else
            {
                Indicator("?", spaced: true, space: false, indentation: true);
                Text(name, key: false);
                Line();
                Indicator(":", spaced: true, space: false, indentation: true);
            }

            Node(table[key], inMap: true);
        }

        _indent = before;
    }

    private int Deeper(bool indentless)
    {
        var before = _indent;
        _indent = _indent switch
        {
            < 0 => 0,
            _ when indentless => _indent,
            _ => _indent + Indentation,
        };
        return before;
    }

    private void Indicator(string text, bool spaced, bool space, bool indentation)
    {
        if (spaced && !_space)
        {
            Put(" ");
        }

        Put(text);
        _space = space;
        _indented &= indentation;
    }

    /// <summary>Starts the next line at the indentation, unless this one holds nothing else yet.</summary>
    private void Line()
    {
        var indent = Math.Max(_indent, 0);
        if (!_indented || _column > indent || (_column == indent && !_space))
        {
            Break("\n");
        }

        if (_column < indent)
        {
            _budget.Charge(indent);
            _text.Append(' ', indent - _column);
            _column = indent;
        }

        _space = true;
        _indented = true;
    }

    private void Break(string text)
    {
        _budget.Charge(text.Length);
        _text.Append(text);
        _column = 0;
    }

    private void Put(string text)
    {
        _budget.Charge(text.Length);
        _text.Append(text);
        _column += text.Length;
    }

    private void Text(string text, bool key)
    {
        if (!GoText.Valid(text))
        {
            throw HelmException.Unsupported("toYamlPretty of text that is not UTF-8");
        }

        var shape = Shape.Of(text);
        var style = Choose(text, shape, key);
        // lines that follow in a scalar go one step deeper, also at the root
        var before = _indent;
        _indent = Math.Max(_indent, 0) + Indentation;
        switch (style)
        {
            case Style.Plain:
                Plain(text, breaks: !key);
                break;
            case Style.Single:
                Quoted(text, breaks: !key);
                break;
            case Style.Double:
                Escaped(text, breaks: !key);
                break;
            default:
                Literal(text);
                break;
        }

        _indent = before;
    }

    private static Style Choose(string text, Shape shape, bool key)
    {
        if (text.Contains('\n', StringComparison.Ordinal))
        {
            return !shape.Block || key ? Style.Double : Style.Literal;
        }

        if (!StaysText(text))
        {
            return Style.Double;
        }

        if (shape.Plain && !(text.Length is 0 && key))
        {
            return Style.Plain;
        }

        return shape.Single ? Style.Single : Style.Double;
    }

    /// <summary>What a text allows, as the emitter of libyaml analyses it.</summary>
    private readonly record struct Shape(bool Plain, bool Single, bool Block)
    {
        public static Shape Of(string text)
        {
            if (text.Length is 0)
            {
                return new(true, true, false);
            }

            var indicators =
                text.StartsWith("---", StringComparison.Ordinal) || text.StartsWith("...", StringComparison.Ordinal);
            var special = false;
            var spacing = new Spacing();
            for (var at = 0; at < text.Length; at++)
            {
                indicators |= Indicates(text, at);
                special |= !Printable(text[at]);
                spacing.Read(text[at]);
            }

            var edges = text[0] is ' ' || text[^1] is ' ' || IsBreak(text[0]) || IsBreak(text[^1]);
            var unsafely = spacing.SpaceBreak || special;
            return new(
                !indicators && !spacing.Lines && !edges && !spacing.BreakSpace && !unsafely,
                !spacing.BreakSpace && !unsafely,
                !unsafely && text[^1] is not ' '
            );
        }

        /// <summary>Whether the letter there would be read as YAML's own.</summary>
        private static bool Indicates(string text, int at)
        {
            var ends = at + 1 >= text.Length || IsBlank(text[at + 1]);
            return text[at] switch
            {
                '#' => at is 0 || IsBlank(text[at - 1]),
                ':' => ends,
                '?' or '-' => at is 0 && ends,
                ',' or '[' or ']' or '{' or '}' or '&' or '*' or '!' or '|' or '>' => at is 0,
                '\'' or '"' or '%' or '@' or '`' => at is 0,
                _ => false,
            };
        }

        private static bool IsBlank(char letter) => letter is ' ' or '\t' || IsBreak(letter);
    }

    /// <summary>The line breaks of a text and the spaces beside them.</summary>
    private struct Spacing
    {
        private bool _afterSpace;
        private bool _afterBreak;

        public bool Lines { get; private set; }

        /// <summary>A space that follows a break.</summary>
        public bool BreakSpace { get; private set; }

        /// <summary>A break that follows a space.</summary>
        public bool SpaceBreak { get; private set; }

        public void Read(char letter)
        {
            if (letter is ' ')
            {
                BreakSpace |= _afterBreak;
                (_afterSpace, _afterBreak) = (true, false);
            }
            else if (IsBreak(letter))
            {
                Lines = true;
                SpaceBreak |= _afterSpace;
                (_afterSpace, _afterBreak) = (false, true);
            }
            else
            {
                (_afterSpace, _afterBreak) = (false, false);
            }
        }
    }

    private static readonly SearchValues<char> Breaks = SearchValues.Create("\r\n\u0085\u2028\u2029");

    private static bool IsBreak(char letter) => Breaks.Contains(letter);

    /// <summary>Half of a pair is outside the basic plane, which go-yaml escapes.</summary>
    private static bool Printable(char letter) =>
        letter is '\n' or (>= ' ' and <= '~') or >= '\u00A0' and not ('\uFEFF' or '\uFFFE' or '\uFFFF')
        && !char.IsSurrogate(letter);

    private void Plain(string text, bool breaks)
    {
        if (!_space)
        {
            Put(" ");
        }

        Folded(text, breaks, quoted: false);
        _space = false;
        _indented = false;
    }

    private void Quoted(string text, bool breaks)
    {
        Indicator("'", spaced: true, space: false, indentation: false);
        Folded(text, breaks, quoted: true);
        Indicator("'", spaced: false, space: false, indentation: false);
        _space = false;
        _indented = false;
    }

    private void Folded(string text, bool breaks, bool quoted)
    {
        var (spaces, lines) = (false, false);
        for (var at = 0; at < text.Length; at++)
        {
            var letter = text[at];
            if (letter is ' ')
            {
                var next = at + 1 < text.Length ? text[at + 1] : '\0';
                if (Folds(breaks && !spaces && next is not ' ') && (!quoted || (at > 0 && at < text.Length - 1)))
                {
                    Line();
                }
                else
                {
                    Put(" ");
                }

                spaces = true;
                continue;
            }

            if (IsBreak(letter))
            {
                if (!lines && letter is '\n')
                {
                    Break("\n");
                }

                Break(letter.ToString());
                _indented = true;
                lines = true;
                continue;
            }

            if (lines)
            {
                Line();
            }

            Put(quoted && letter is '\'' ? "''" : letter.ToString());
            _indented = false;
            (spaces, lines) = (false, false);
        }
    }

    private bool Folds(bool allowed) => allowed && !_pretty && _column > Width;

    private void Escaped(string text, bool breaks)
    {
        Indicator("\"", spaced: true, space: false, indentation: false);
        var spaces = false;
        var at = 0;
        while (at < text.Length)
        {
            var letter = text[at++];
            if (letter is ' ')
            {
                if (Folds(breaks && !spaces && at > 1 && at < text.Length))
                {
                    Line();
                    if (text[at] is ' ')
                    {
                        Put("\\");
                    }
                }
                else
                {
                    Put(" ");
                }

                spaces = true;
                continue;
            }

            spaces = false;
            if (Printable(letter) && !IsBreak(letter) && letter is not ('"' or '\\'))
            {
                Put(letter.ToString());
                continue;
            }

            Rune.TryGetRuneAt(text, at - 1, out var rune);
            at += rune.Utf16SequenceLength - 1;
            Put(Escape(rune.Value));
        }

        Indicator("\"", spaced: false, space: false, indentation: false);
        _space = false;
        _indented = false;
    }

    private static string Escape(int rune) =>
        rune switch
        {
            0 => @"\0",
            7 => @"\a",
            8 => @"\b",
            9 => @"\t",
            10 => @"\n",
            11 => @"\v",
            12 => @"\f",
            13 => @"\r",
            27 => @"\e",
            '"' => "\\\"",
            '\\' => @"\\",
            0x85 => @"\N",
            0xA0 => @"\_",
            0x2028 => @"\L",
            0x2029 => @"\P",
            <= 0xFF => "\\x" + rune.ToString("X2", CultureInfo.InvariantCulture),
            <= 0xFFFF => "\\u" + rune.ToString("X4", CultureInfo.InvariantCulture),
            _ => "\\U" + rune.ToString("X8", CultureInfo.InvariantCulture),
        };

    private void Literal(string text)
    {
        Indicator("|", spaced: true, space: false, indentation: false);
        if (text[0] is ' ' || IsBreak(text[0]))
        {
            Indicator("2", spaced: false, space: false, indentation: false);
        }

        var keeps = IsBreak(text[^1]) && (text.Length is 1 || IsBreak(text[^2]));
        if (keeps || !IsBreak(text[^1]))
        {
            Indicator(keeps ? "+" : "-", spaced: false, space: false, indentation: false);
        }

        Break("\n");
        _indented = true;
        _space = true;
        var lines = true;
        foreach (var letter in text)
        {
            if (IsBreak(letter))
            {
                Break(letter.ToString());
                _indented = true;
                lines = true;
                continue;
            }

            if (lines)
            {
                Line();
            }

            Put(letter.ToString());
            _indented = false;
            lines = false;
        }
    }

    /// <summary>Whether a text written plain would be read as text again, and not as a number, a date or a boolean.</summary>
    private static bool StaysText(string text)
    {
        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL":
            case "y" or "Y" or "yes" or "Yes" or "YES" or "true" or "True" or "TRUE" or "on" or "On" or "ON":
            case "n" or "N" or "no" or "No" or "NO" or "false" or "False" or "FALSE" or "off" or "Off" or "OFF":
            case ".nan" or ".NaN" or ".NAN" or ".inf" or ".Inf" or ".INF":
            case "+.inf" or "+.Inf" or "+.INF" or "-.inf" or "-.Inf" or "-.INF":
                return false;
        }

        return text[0] switch
        {
            '.' => !DotFloat().IsMatch(text),
            '+' or '-' or (>= '0' and <= '9') => !(
                IsNumber(text.Replace("_", "", StringComparison.Ordinal))
                || Integer(text.Replace("_", "", StringComparison.Ordinal))
                || Sexagesimal().IsMatch(text)
                || IsTimestamp(text)
            ),
            _ => true,
        };
    }

    /// <summary>A number too large for a float64 stays text.</summary>
    private static bool IsNumber(string text) =>
        Number().IsMatch(text) && double.IsFinite(double.Parse(text, CultureInfo.InvariantCulture));

    /// <summary>strconv.ParseInt with base 0, of 64 bits with or without a sign; 0b also with one after it.</summary>
    private static bool Integer(string text)
    {
        var match = Based().Match(text);
        if (!match.Success)
        {
            return false;
        }

        var radix = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "0X" => 16,
            "0B" => 2,
            "" => 10,
            _ => 8,
        };
        var value = BigInteger.Zero;
        foreach (var letter in match.Groups[3].ValueSpan)
        {
            var digit = Convert.ToInt32(letter.ToString(), 16);
            if (digit >= radix)
            {
                return false;
            }

            value = value * radix + digit;
            if (value > ulong.MaxValue)
            {
                return false;
            }
        }

        return match.Groups[1].Value switch
        {
            "-" => value <= (BigInteger)long.MaxValue + 1,
            "+" => value <= long.MaxValue,
            _ => true,
        };
    }

    private static bool IsTimestamp(string text)
    {
        var match = Timestamp().Match(text);
        if (!match.Success)
        {
            return false;
        }

        // the time is in one of two places: with a zone, or after a space without one
        var (year, month, day) = (Part(1), Part(2), Part(3));
        return month is >= 1 and <= 12
            && day >= 1
            && day <= (year is 0 ? DateTime.DaysInMonth(4, month) : DateTime.DaysInMonth(year, month))
            && Part(4) + Part(9) < 24
            && Part(5) + Part(10) < 60
            && Part(6) + Part(11) < 60
            && Part(7) <= 24
            && Part(8) < 60;

        int Part(int group) =>
            match.Groups[group].Success ? int.Parse(match.Groups[group].ValueSpan, CultureInfo.InvariantCulture) : 0;
    }

    /// <summary>go-yaml's order of keys: numbers in them by value, letters after everything else.</summary>
    internal static int Natural(string left, string right)
    {
        var one = left.EnumerateRunes().ToArray();
        var two = right.EnumerateRunes().ToArray();
        for (var at = 0; at < one.Length && at < two.Length; at++)
        {
            if (one[at] == two[at])
            {
                continue;
            }

            var (first, second) = (Rune.IsLetter(one[at]), Rune.IsLetter(two[at]));
            if (first && second)
            {
                return one[at].CompareTo(two[at]);
            }

            if (first || second)
            {
                return first ? 1 : -1;
            }

            var lead = 0L;
            if (one[at].Value is '0' || two[at].Value is '0')
            {
                for (var back = at - 1; back >= 0 && Rune.IsDigit(one[back]); back--)
                {
                    if (one[back].Value is not '0')
                    {
                        lead = 1;
                        break;
                    }
                }
            }

            var (firstNumber, firstEnd) = Digits(one, at, lead);
            var (secondNumber, secondEnd) = Digits(two, at, lead);
            if (firstNumber != secondNumber)
            {
                return firstNumber.CompareTo(secondNumber);
            }

            return firstEnd != secondEnd ? firstEnd.CompareTo(secondEnd) : one[at].CompareTo(two[at]);
        }

        return one.Length.CompareTo(two.Length);
    }

    private static (long Number, int End) Digits(Rune[] text, int at, long number)
    {
        for (; at < text.Length && Rune.IsDigit(text[at]); at++)
        {
            number = unchecked(number * 10 + (text[at].Value - '0'));
        }

        return (number, at);
    }

    [GeneratedRegex(@"^\.[0-9]+([eE][-+]?[0-9]+)?\z")]
    private static partial Regex DotFloat();

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")]
    private static partial Regex Number();

    [GeneratedRegex(@"^([-+]?)(0[xXbBoO]|0(?=[0-9]))?([0-9a-fA-F]+)\z")]
    private static partial Regex Based();

    [GeneratedRegex(@"^[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+(?:\.[0-9_]*)?\z")]
    private static partial Regex Sexagesimal();

    [GeneratedRegex(
        @"^([0-9]{4})-([0-9]{1,2})-([0-9]{1,2})(?:[Tt]([0-9]{1,2}):([0-9]{1,2}):([0-9]{1,2})(?:[.,][0-9]+)?(?:Z|[-+]([0-9]{2}):([0-9]{2}))| ([0-9]{1,2}):([0-9]{1,2}):([0-9]{1,2})(?:[.,][0-9]+)?)?\z"
    )]
    private static partial Regex Timestamp();
}

internal static class GoSuffix
{
    public static string TrimSuffix(this string text, string suffix) =>
        suffix.Length > 0 && text.EndsWith(suffix, StringComparison.Ordinal) ? text[..^suffix.Length] : text;
}
