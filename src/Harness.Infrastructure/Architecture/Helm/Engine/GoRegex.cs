using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>
/// Go's regular expressions (RE2), run by .NET's engine that does not backtrack, with the time that is left as its
/// limit. The pattern is parsed here and written anew, because the same text means different things to both: digits
/// and letters are ASCII in Go, <c>$</c> is the end of the text, look-around does not exist.
/// </summary>
internal sealed class GoRegex
{
    private const int MaxPattern = 10_000;
    private const long MaxSize = 100_000;

    private readonly Regex _regex;
    private readonly List<string> _names;
    private readonly HelmBudget _budget;

    private GoRegex(Regex regex, List<string> names, HelmBudget budget) =>
        (_regex, _names, _budget) = (regex, names, budget);

    /// <summary>Compiles for use on one text; throws <see cref="HelmException"/> of kind chart for a bad pattern.</summary>
    public static GoRegex Compile(string pattern, string text, HelmBudget budget)
    {
        if (pattern.Length > MaxPattern)
        {
            throw HelmException.Unsupported("a regular expression this long");
        }

        if (
            pattern.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF')
            || text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF')
        )
        {
            throw HelmException.Unsupported("a regular expression on text outside the basic plane or not UTF-8");
        }

        var parser = new GoRegexParser(pattern);
        var translated = parser.Parse();
        if (translated.Size > MaxSize)
        {
            throw HelmException.Unsupported("a regular expression this large");
        }

        if ((parser.Boundaries || parser.IgnoresCase) && !Ascii.IsValid(text))
        {
            throw HelmException.Unsupported(@"a regular expression with \b or (?i) on text that is not ASCII");
        }

        try
        {
            return new(
                new(translated.Text, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, budget.Left()),
                parser.Names,
                budget
            );
        }
        catch (Exception error) when (error is NotSupportedException or ArgumentException)
        {
            throw HelmException.Unsupported("this regular expression");
        }
    }

    public bool IsMatch(string text) => Run(() => _regex.IsMatch(text));

    /// <summary>The first matches, at most <paramref name="count"/> unless negative; an empty one right after another is skipped.</summary>
    public List<Match> All(string text, long count)
    {
        List<Match> matches = [];
        var end = -1;
        for (var at = 0; at <= text.Length && (count < 0 || matches.Count < count); )
        {
            var match = Next(text, at);
            if (!match.Success)
            {
                break;
            }

            var stop = match.Index + match.Length;
            if (stop > at)
            {
                at = stop;
            }
            else
            {
                at++;
                if (match.Index == end)
                {
                    end = stop;
                    continue;
                }
            }

            end = stop;
            _budget.Value();
            matches.Add(match);
        }

        return matches;
    }

    public string Replace(string text, string replacement, bool literal)
    {
        var result = new StringBuilder();
        var end = 0;
        for (var at = 0; at <= text.Length; )
        {
            var match = Next(text, at);
            if (!match.Success)
            {
                break;
            }

            Append(result, text[end..match.Index]);
            var stop = match.Index + match.Length;
            if (stop > end || match.Index is 0)
            {
                Append(result, literal ? replacement : Expand(replacement, match));
            }

            end = stop;
            at = Math.Max(at + 1, stop);
        }

        Append(result, text[end..]);
        return result.ToString();
    }

    private void Append(StringBuilder result, string text)
    {
        _budget.Charge(text.Length);
        result.Append(text);
    }

    public List<string> Split(string text, long count)
    {
        if (count is 0)
        {
            return [];
        }

        if (text.Length is 0 && _regex.ToString().Length > 0)
        {
            return [""];
        }

        List<string> parts = [];
        var (start, end) = (0, 0);
        foreach (var match in All(text, count))
        {
            if (count > 0 && parts.Count == count - 1)
            {
                break;
            }

            end = match.Index;
            if (match.Index + match.Length is not 0)
            {
                parts.Add(text[start..end]);
            }

            start = match.Index + match.Length;
        }

        if (end != text.Length)
        {
            parts.Add(text[start..]);
        }

        return parts;
    }

    /// <summary>$1, ${1}, $name and $$; <c>$1W</c> is the group named 1W, which there is not.</summary>
    private string Expand(string template, Match match)
    {
        var result = new StringBuilder();
        for (var at = 0; at < template.Length; )
        {
            if (template[at] is not '$' || at + 1 == template.Length)
            {
                result.Append(template[at++]);
                continue;
            }

            if (template[at + 1] is '$')
            {
                result.Append('$');
                at += 2;
                continue;
            }

            var brace = template[at + 1] is '{';
            var start = at + (brace ? 2 : 1);
            var stop = start;
            while (stop < template.Length && (char.IsLetterOrDigit(template[stop]) || template[stop] is '_'))
            {
                stop++;
            }

            if (stop == start || (brace && (stop == template.Length || template[stop] is not '}')))
            {
                result.Append(template[at++]);
                continue;
            }

            result.Append(Group(template[start..stop], match));
            at = brace ? stop + 1 : stop;
        }

        return result.ToString();
    }

    private string Group(string name, Match match)
    {
        if (!name.All(char.IsAsciiDigit) || (name[0] is '0' && name.Length > 1))
        {
            var at = _names.IndexOf(name);
            return at < 0 ? "" : match.Groups[at + 1].Value;
        }

        return int.TryParse(name, CultureInfo.InvariantCulture, out var number) ? match.Groups[number].Value : "";
    }

    private Match Next(string text, int at)
    {
        _budget.Step();
        return Run(() => _regex.Match(text, at));
    }

    private T Run<T>(Func<T> match)
    {
        try
        {
            return match();
        }
        catch (RegexMatchTimeoutException)
        {
            _budget.Check();
            throw HelmException.Limit("a regular expression took too long");
        }
        catch (Exception error) when (error is NotSupportedException or InsufficientExecutionStackException)
        {
            throw HelmException.Unsupported("this regular expression");
        }
    }

    public static string Quote(string text)
    {
        var quoted = new StringBuilder(text.Length);
        foreach (var letter in text)
        {
            if (@"\.+*?()|[]{}^$".Contains(letter, StringComparison.Ordinal))
            {
                quoted.Append('\\');
            }

            quoted.Append(letter);
        }

        return quoted.ToString();
    }
}

/// <summary>Reads RE2's syntax and writes the same expression for .NET, in which every element stands for itself.</summary>
internal sealed class GoRegexParser(string pattern)
{
    private const int MaxRepeat = 1000;
    private const string Everything = @"\u0000-\uFFFF";

    private static readonly Dictionary<string, string> Posix = new(StringComparer.Ordinal)
    {
        ["alnum"] = "09AZaz",
        ["alpha"] = "AZaz",
        ["ascii"] = "\0\x7F",
        ["blank"] = "\t\t  ",
        ["cntrl"] = "\0\x1F\x7F\x7F",
        ["digit"] = "09",
        ["graph"] = "!~",
        ["lower"] = "az",
        ["print"] = " ~",
        ["punct"] = "!/:@[`{~",
        ["space"] = "\t\r  ",
        ["upper"] = "AZ",
        ["word"] = "09AZaz__",
        ["xdigit"] = "09AFaf",
    };

    private int _at;
    private Modes _flags;

    [Flags]
    private enum Modes
    {
        None = 0,
        Case = 1,
        Lines = 2,
        Dot = 4,
        Lazy = 8,
    }

    /// <param name="Size">The elements it takes with every repeat written out.</param>
    /// <param name="Repeat">The product of the nested repeat counts, which Go limits.</param>
    /// <param name="Empty">Whether it can match nothing.</param>
    internal readonly record struct Part(string Text, long Size, long Repeat, bool Empty);

    /// <summary>The groups' names in order, "" for one without.</summary>
    public List<string> Names { get; } = [];

    public bool Boundaries { get; private set; }

    public bool IgnoresCase { get; private set; }

    public Part Parse()
    {
        var part = Alternatives();
        return _at == pattern.Length ? part : throw Bad("unexpected )");
    }

    private static HelmException Bad(string what) => HelmException.Chart($"error parsing regexp: {what}");

    private Part Alternatives()
    {
        HelmBudget.Stack();
        var text = new StringBuilder();
        var (size, repeat, empty) = (0L, 1L, false);
        while (true)
        {
            var part = Sequence();
            text.Append(part.Text);
            size += part.Size;
            repeat = Math.Max(repeat, part.Repeat);
            empty |= part.Empty;
            if (_at == pattern.Length || pattern[_at] is not '|')
            {
                return new(text.ToString(), size, repeat, empty);
            }

            _at++;
            text.Append('|');
        }
    }

    private Part Sequence()
    {
        var text = new StringBuilder();
        var (size, repeat, empty) = (0L, 1L, true);
        while (_at < pattern.Length && pattern[_at] is not ('|' or ')'))
        {
            if (Element() is not { } element)
            {
                continue;
            }

            element = Repeated(element);
            text.Append(element.Text);
            size += element.Size;
            repeat = Math.Max(repeat, element.Repeat);
            empty &= element.Empty;
        }

        return new(text.ToString(), size, repeat, empty);
    }

    private Part Repeated(Part element)
    {
        var first = true;
        while (_at < pattern.Length && Quantifier() is var (low, high))
        {
            if (!first)
            {
                throw Bad("invalid nested repetition operator");
            }

            first = false;
            var lazy = _at < pattern.Length && pattern[_at] is '?';
            _at += lazy ? 1 : 0;
            lazy ^= _flags.HasFlag(Modes.Lazy);
            var times = Math.Max(high ?? low, Math.Max(low, 1));
            var repeat = element.Repeat * (high is null && low <= 1 || high is 0 or 1 ? 1 : times);
            if (repeat > MaxRepeat)
            {
                throw Bad("invalid repeat count");
            }

            if (element.Empty && high is not (0 or 1))
            {
                throw HelmException.Unsupported("a regular expression that repeats something that can be empty");
            }

            var count = (low, high) switch
            {
                (0, null) => "*",
                (1, null) => "+",
                (0, 1) => "?",
                _ => string.Create(CultureInfo.InvariantCulture, $"{{{low},{high}}}"),
            };
            element = new(
                $"(?:{element.Text}){count}{(lazy ? "?" : "")}",
                (element.Size + 1) * times,
                repeat,
                element.Empty || low is 0
            );
        }

        return element;
    }

    private (int Low, int? High)? Quantifier()
    {
        switch (pattern[_at])
        {
            case '*':
                _at++;
                return (0, null);
            case '+':
                _at++;
                return (1, null);
            case '?':
                _at++;
                return (0, 1);
            case '{':
                break;
            default:
                return null;
        }

        var end = pattern.IndexOf('}', _at, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        var bounds = pattern[(_at + 1)..end].Split(',');
        if (bounds.Length > 2 || !Count(bounds[0], out var low))
        {
            return null;
        }

        int? high = low;
        if (bounds.Length is 2)
        {
            if (bounds[1].Length is 0)
            {
                high = null;
            }
            else if (Count(bounds[1], out var number))
            {
                high = number;
            }
            else
            {
                return null;
            }
        }

        if (low > MaxRepeat || high > MaxRepeat || high < low)
        {
            throw Bad("invalid repeat count");
        }

        _at = end + 1;
        return (low, high);

        static bool Count(string text, out int number)
        {
            number = 0;
            if (text.Length is 0 || !text.All(char.IsAsciiDigit) || (text.Length > 1 && text[0] is '0'))
            {
                return false;
            }

            number = text.Length > 6 ? int.MaxValue : int.Parse(text, CultureInfo.InvariantCulture);
            return true;
        }
    }

    /// <summary>One element, or null for what only sets flags.</summary>
    private Part? Element()
    {
        var letter = pattern[_at++];
        switch (letter)
        {
            case '(':
                return Group();
            case '[':
                return Class();
            case '.':
                return One(_flags.HasFlag(Modes.Dot) ? $"[{Everything}]" : @"[^\n]");
            case '^':
                return Anchor(_flags.HasFlag(Modes.Lines) ? "(?m:^)" : @"\A");
            case '$':
                return Anchor(_flags.HasFlag(Modes.Lines) ? "(?m:$)" : @"\z");
            case '*' or '+' or '?':
                throw Bad("missing argument to repetition operator");
            case '\\':
                return Escaped();
            default:
                return Literal(letter);
        }
    }

    private static Part One(string text) => new(text, 1, 1, false);

    private static Part Anchor(string text) => new(text, 1, 1, true);

    private Part Literal(char letter) => One(Cased(Code(letter), char.IsAscii(letter)));

    private string Cased(string text, bool ascii)
    {
        if (!_flags.HasFlag(Modes.Case))
        {
            return text;
        }

        IgnoresCase = true;
        return ascii ? $"(?i:{text})" : throw HelmException.Unsupported("(?i) with letters that are not ASCII");
    }

    private static string Code(char letter) =>
        char.IsAsciiLetterOrDigit(letter)
            ? letter.ToString()
            : string.Create(CultureInfo.InvariantCulture, $"\\u{(int)letter:X4}");

    private Part? Group()
    {
        var before = _flags;
        if (_at >= pattern.Length || pattern[_at] is not '?')
        {
            Names.Add("");
            return Close("(", before);
        }

        _at++;
        var rest = pattern.AsSpan(_at);
        return rest.StartsWith("P<") || (rest.StartsWith("<") && !rest.StartsWith("<=") && !rest.StartsWith("<!"))
            ? NamedCapture(before)
            : Flagged(before);
    }

    /// <summary>(?P&lt;name&gt;...) or (?&lt;name&gt;...), from after the question mark.</summary>
    private Part NamedCapture(Modes before)
    {
        var start = _at + (pattern[_at] is 'P' ? 2 : 1);
        var end = pattern.IndexOf('>', start, StringComparison.Ordinal);
        var name = end < 0 ? "" : pattern[start..end];
        if (name.Length is 0 || !name.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_'))
        {
            throw Bad("invalid named capture");
        }

        if (Names.Contains(name))
        {
            throw Bad("duplicate capture group name");
        }

        Names.Add(name);
        _at = end + 1;
        return Close("(", before);
    }

    /// <summary>(?i) or (?i:...), from after the question mark; null for one that only sets flags.</summary>
    private Part? Flagged(Modes before)
    {
        var (negative, any) = (false, false);
        for (; _at < pattern.Length; _at++)
        {
            var flag = Flag(pattern[_at]);
            if (flag is not Modes.None)
            {
                any = true;
                _flags = negative ? _flags & ~flag : _flags | flag;
                continue;
            }

            switch (pattern[_at])
            {
                case '-' when !negative:
                    (negative, any) = (true, false);
                    continue;
                case ':' when !negative || any:
                    _at++;
                    return Close("(?:", before);
                case ')' when any:
                    _at++;
                    return null;
            }

            break;
        }

        throw Bad("invalid or unsupported Perl syntax");
    }

    private static Modes Flag(char letter) =>
        letter switch
        {
            'i' => Modes.Case,
            'm' => Modes.Lines,
            's' => Modes.Dot,
            'U' => Modes.Lazy,
            _ => Modes.None,
        };

    private Part Close(string open, Modes before)
    {
        var inner = Alternatives();
        if (_at >= pattern.Length)
        {
            throw Bad("missing closing )");
        }

        _at++;
        _flags = before;
        return inner with { Text = open + inner.Text + ")", Size = inner.Size + 1 };
    }

    private Part Escaped()
    {
        if (_at >= pattern.Length)
        {
            throw Bad("trailing backslash at end of expression");
        }

        switch (pattern[_at])
        {
            case 'A':
                _at++;
                return Anchor(@"\A");
            case 'z':
                _at++;
                return Anchor(@"\z");
            case 'b' or 'B':
                Boundaries = true;
                return Anchor($"\\{pattern[_at++]}");
            case 'Q':
                return Quoted();
            case 'C':
                throw Bad("invalid escape sequence");
        }

        return Set() is { } set ? One($"[{set}]") : Literal(Character());
    }

    private Part Quoted()
    {
        var end = pattern.IndexOf(@"\E", _at + 1, StringComparison.Ordinal);
        var text = end < 0 ? pattern[(_at + 1)..] : pattern[(_at + 1)..end];
        _at = end < 0 ? pattern.Length : end + 2;
        if (text.Length > 0 && _at < pattern.Length && pattern[_at] is '*' or '+' or '?' or '{')
        {
            throw HelmException.Unsupported(@"a regular expression that repeats \Q...\E");
        }

        return new(string.Concat(text.Select(letter => Literal(letter).Text)), text.Length, 1, text.Length is 0);
    }

    /// <summary>\d, \w, \s and \p{L}, after the backslash, as the inside of a class; null for anything else.</summary>
    private string? Set()
    {
        var letter = pattern[_at];
        var ranges = letter switch
        {
            'd' or 'D' => "09",
            'w' or 'W' => "09AZ__az",
            's' or 'S' => "\t\n\f\r  ",
            _ => null,
        };
        if (ranges is not null)
        {
            _at++;
            return Ranges(ranges, char.IsUpper(letter));
        }

        if (letter is not ('p' or 'P'))
        {
            return null;
        }

        var (name, next) = ("", _at + 2);
        if (_at + 1 < pattern.Length)
        {
            var end = pattern[_at + 1] is '{' ? pattern.IndexOf('}', _at, StringComparison.Ordinal) : _at + 1;
            if (end < 0)
            {
                throw Bad("invalid character class range");
            }

            (name, next) = pattern[_at + 1] is '{'
                ? (pattern[(_at + 2)..end], end + 1)
                : (pattern[(_at + 1)..next], next);
        }

        var negative = letter is 'P';
        if (name is ['^', ..])
        {
            negative = !negative;
            name = name[1..];
        }

        if (
            name
                is not (
                    "L"
                    or "Lu"
                    or "Ll"
                    or "Lt"
                    or "Lm"
                    or "Lo"
                    or "M"
                    or "Mn"
                    or "Mc"
                    or "Me"
                    or "N"
                    or "Nd"
                    or "Nl"
                    or "No"
                    or "P"
                    or "Pc"
                    or "Pd"
                    or "Ps"
                    or "Pe"
                    or "Pi"
                    or "Pf"
                    or "Po"
                    or "S"
                    or "Sm"
                    or "Sc"
                    or "Sk"
                    or "So"
                    or "Z"
                    or "Zs"
                    or "Zl"
                    or "Zp"
                    or "Cc"
                    or "Cf"
                )
            || _flags.HasFlag(Modes.Case)
        )
        {
            throw HelmException.Unsupported($"a regular expression with \\p{{{name}}}");
        }

        _at = next;
        return $"\\{(negative ? 'P' : 'p')}{{{name}}}";
    }

    /// <summary>Pairs of letters in rising order as ranges, or what lies between them.</summary>
    private static string Ranges(string pairs, bool negative)
    {
        var text = new StringBuilder();
        var from = '\0';
        for (var at = 0; at < pairs.Length; at += 2)
        {
            if (!negative)
            {
                text.Append(Code(pairs[at])).Append('-').Append(Code(pairs[at + 1]));
                continue;
            }

            if (pairs[at] > from)
            {
                text.Append(Code(from)).Append('-').Append(Code((char)(pairs[at] - 1)));
            }

            from = (char)(pairs[at + 1] + 1);
        }

        return negative ? text.Append(Code(from)).Append(@"-\uFFFF").ToString() : text.ToString();
    }

    private Part Class()
    {
        var negative = _at < pattern.Length && pattern[_at] is '^';
        _at += negative ? 1 : 0;
        var text = new StringBuilder();
        var ascii = true;
        var start = _at;
        while (true)
        {
            if (_at >= pattern.Length)
            {
                throw Bad("missing closing ]");
            }

            if (pattern[_at] is ']' && _at > start)
            {
                _at++;
                return One(Cased($"[{(negative ? "^" : "")}{text}]", ascii));
            }

            if (Named() is { } named)
            {
                text.Append(named);
                continue;
            }

            if (pattern[_at] is '\\' && _at + 1 < pattern.Length)
            {
                _at++;
                if (Set() is { } set)
                {
                    text.Append(set);
                    continue;
                }

                _at--;
            }

            var low = Member();
            var high = low;
            if (_at + 1 < pattern.Length && pattern[_at] is '-' && pattern[_at + 1] is not ']')
            {
                _at++;
                high = Member();
                if (high < low)
                {
                    throw Bad("invalid character class range");
                }
            }

            ascii &= char.IsAscii(high);
            text.Append(Code(low)).Append('-').Append(Code(high));
        }
    }

    private string? Named()
    {
        if (!pattern.AsSpan(_at).StartsWith("[:"))
        {
            return null;
        }

        var end = pattern.IndexOf(":]", _at + 2, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        var name = pattern[(_at + 2)..end];
        var negative = name is ['^', ..];
        if (!Posix.TryGetValue(negative ? name[1..] : name, out var ranges))
        {
            throw Bad("invalid character class range");
        }

        _at = end + 2;
        return Ranges(ranges, negative);
    }

    private char Member()
    {
        if (_at >= pattern.Length)
        {
            throw Bad("missing closing ]");
        }

        var letter = pattern[_at++];
        if (letter is not '\\')
        {
            return letter;
        }

        return _at < pattern.Length ? Character() : throw Bad("trailing backslash at end of expression");
    }

    /// <summary>The letter an escape stands for, after its backslash.</summary>
    private char Character()
    {
        var letter = pattern[_at++];
        switch (letter)
        {
            case >= '1' and <= '7' when _at >= pattern.Length || pattern[_at] is < '0' or > '7':
                throw Bad("invalid escape sequence");
            case >= '0' and <= '7':
                var octal = letter - '0';
                for (var count = 1; count < 3 && _at < pattern.Length && pattern[_at] is >= '0' and <= '7'; count++)
                {
                    octal = octal * 8 + pattern[_at++] - '0';
                }

                return (char)octal;
            case 'x':
                return Hexadecimal();
            case 'a':
                return '\a';
            case 'f':
                return '\f';
            case 'n':
                return '\n';
            case 'r':
                return '\r';
            case 't':
                return '\t';
            case 'v':
                return '\v';
            default:
                return char.IsAscii(letter) && !char.IsAsciiLetterOrDigit(letter)
                    ? letter
                    : throw Bad("invalid escape sequence");
        }
    }

    private char Hexadecimal()
    {
        var brace = _at < pattern.Length && pattern[_at] is '{';
        var start = _at + (brace ? 1 : 0);
        var end = brace ? pattern.IndexOf('}', start, StringComparison.Ordinal) : start + 2;
        if (
            end < 0
            || end > pattern.Length
            || !int.TryParse(
                pattern.AsSpan(start, end - start),
                NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture,
                out var code
            )
            || code is < 0 or > 0x10FFFF
        )
        {
            throw Bad("invalid escape sequence");
        }

        _at = brace ? end + 1 : end;
        return code <= 0xFFFF
            ? (char)code
            : throw HelmException.Unsupported("a regular expression with letters outside the basic plane");
    }
}
