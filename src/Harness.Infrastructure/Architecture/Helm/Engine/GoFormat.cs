using System.Globalization;
using System.Numerics;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Go's fmt package, as far as template values reach it: print, println, printf and %v.</summary>
internal sealed class GoFormat(HelmBudget budget)
{
    /// <summary>Go refuses a larger width or precision.</summary>
    private const int MaxWidth = 1_000_000;

    private readonly StringBuilder _text = new();

    private record struct Spec(char Verb)
    {
        public bool Minus;
        public bool Plus;
        public bool Sharp;
        public bool Space;
        public bool Zero;
        public int? Width;
        public int? Precision;
    }

    /// <summary>What an action prints: <c>&lt;no value&gt;</c> for nothing, else %v.</summary>
    public static string Action(object? value, HelmBudget budget) =>
        value is null ? "<no value>" : Value(value, budget);

    /// <summary>%v.</summary>
    public static string Value(object? value, HelmBudget budget)
    {
        if (value is string text)
        {
            return text;
        }

        var format = new GoFormat(budget);
        format.Print(value, new('v'), top: true);
        return format._text.ToString();
    }

    /// <summary>Sprig's strval: text as it is, bytes as text, the rest as %v.</summary>
    public static string Text(object? value, HelmBudget budget) =>
        value is byte[] bytes ? GoText.Decode(bytes) : Value(value, budget);

    /// <summary>fmt.Sprint: a space only between two operands that are both no strings.</summary>
    public static string Print(object?[] values, HelmBudget budget)
    {
        var format = new GoFormat(budget);
        for (var at = 0; at < values.Length; at++)
        {
            if (at > 0 && values[at] is not string && values[at - 1] is not string)
            {
                format._text.Append(' ');
            }

            format.Print(values[at], new('v'), top: true);
        }

        return format._text.ToString();
    }

    public static string PrintLine(object?[] values, HelmBudget budget)
    {
        var format = new GoFormat(budget);
        for (var at = 0; at < values.Length; at++)
        {
            if (at > 0)
            {
                format._text.Append(' ');
            }

            format.Print(values[at], new('v'), top: true);
        }

        return format._text.Append('\n').ToString();
    }

    public static string Printf(string pattern, object?[] arguments, HelmBudget budget)
    {
        var format = new GoFormat(budget);
        format.Run(pattern, arguments);
        return format._text.ToString();
    }

    private void Run(string pattern, object?[] arguments)
    {
        var next = 0;
        var reordered = false;
        for (var at = 0; at < pattern.Length; )
        {
            var percent = pattern.IndexOf('%', at, StringComparison.Ordinal);
            if (percent < 0)
            {
                Append(pattern[at..]);
                break;
            }

            Append(pattern[at..percent]);
            at = percent + 1;
            var spec = Flags(pattern, ref at);
            var good = Index(pattern, ref at, ref next, arguments.Length, ref reordered);
            if (at < pattern.Length && pattern[at] is '*')
            {
                at++;
                spec.Width = Star(arguments, ref next, "%!(BADWIDTH)");
                if (spec.Width is < 0)
                {
                    spec.Width = -spec.Width;
                    spec.Minus = true;
                    spec.Zero = false;
                }

                good &= Index(pattern, ref at, ref next, arguments.Length, ref reordered);
            }
            else
            {
                spec.Width = Number(pattern, ref at);
            }

            if (at < pattern.Length && pattern[at] is '.')
            {
                at++;
                good &= Index(pattern, ref at, ref next, arguments.Length, ref reordered);
                if (at < pattern.Length && pattern[at] is '*')
                {
                    at++;
                    spec.Precision = Star(arguments, ref next, "%!(BADPREC)");
                    spec.Precision = spec.Precision is < 0 ? null : spec.Precision;
                }
                else
                {
                    spec.Precision = Number(pattern, ref at) ?? 0;
                }
            }

            good &= Index(pattern, ref at, ref next, arguments.Length, ref reordered);
            if (at >= pattern.Length)
            {
                Append("%!(NOVERB)");
                break;
            }

            var verb = pattern[at++];
            if (char.IsSurrogate(verb))
            {
                throw HelmException.Unsupported("printf with a verb outside the basic plane");
            }

            spec.Verb = verb;
            if (verb is '%')
            {
                _text.Append('%');
            }
            else if (!good)
            {
                Append($"%!{verb}(BADINDEX)");
            }
            else if (next >= arguments.Length)
            {
                Append($"%!{verb}(MISSING)");
            }
            else
            {
                Print(arguments[next++], spec, top: true);
            }
        }

        if (!reordered && next < arguments.Length)
        {
            Extra(arguments.AsSpan(next));
        }
    }

    private void Extra(ReadOnlySpan<object?> rest)
    {
        _text.Append("%!(EXTRA ");
        for (var at = 0; at < rest.Length; at++)
        {
            Append(at > 0 ? ", " : "");
            if (rest[at] is null)
            {
                _text.Append("<nil>");
                continue;
            }

            _text.Append(GoTypes.Name(rest[at])).Append('=');
            Print(rest[at], new('v'), top: true);
        }

        _text.Append(')');
    }

    private static Spec Flags(string pattern, ref int at)
    {
        var spec = new Spec('v');
        for (; at < pattern.Length; at++)
        {
            switch (pattern[at])
            {
                case '-':
                    spec.Minus = true;
                    break;
                case '+':
                    spec.Plus = true;
                    break;
                case '#':
                    spec.Sharp = true;
                    break;
                case ' ':
                    spec.Space = true;
                    break;
                case '0':
                    spec.Zero = true;
                    break;
                default:
                    return spec;
            }
        }

        return spec;
    }

    private static int? Number(string pattern, ref int at)
    {
        var start = at;
        var number = 0L;
        while (at < pattern.Length && char.IsAsciiDigit(pattern[at]))
        {
            number = Math.Min(number * 10 + pattern[at++] - '0', MaxWidth + 1L);
        }

        if (number > MaxWidth)
        {
            throw HelmException.Unsupported("printf with a width over a million");
        }

        return at > start ? (int)number : null;
    }

    private int? Star(object?[] arguments, ref int next, string bad)
    {
        if (
            next < arguments.Length
            && arguments[next++] is var value
            && GoTypes.Integer(value, out var number)
            && Math.Abs(number) <= MaxWidth
        )
        {
            return (int)number;
        }

        Append(bad);
        return null;
    }

    /// <summary>An explicit argument index, [2]; false when it names none.</summary>
    private static bool Index(string pattern, ref int at, ref int next, int count, ref bool reordered)
    {
        if (at >= pattern.Length || pattern[at] is not '[')
        {
            return true;
        }

        reordered = true;
        var end = pattern.IndexOf(']', at, StringComparison.Ordinal);
        if (end < 0)
        {
            at++;
            return false;
        }

        var good = int.TryParse(
            pattern.AsSpan(at + 1, end - at - 1),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var index
        );
        at = end + 1;
        if (!good || index < 1 || index > count)
        {
            return false;
        }

        next = index - 1;
        return true;
    }

    private void Append(string text)
    {
        budget.Charge(text.Length);
        _text.Append(text);
    }

    private void Print(object? value, Spec spec, bool top = false)
    {
        HelmBudget.Stack();
        budget.Step();
        // %+v asks for the names of fields, not for a sign
        spec.Plus &= spec.Verb is not 'v';
        if (spec.Verb is 'T' && top)
        {
            Pad(GoTypes.Name(value), spec);
            return;
        }

        RefuseAddresses(spec);
        switch (value)
        {
            case null:
                Nil(spec, top);
                break;
            case string text:
                Text(text, spec);
                break;
            case bool flag when spec.Verb is 't' or 'v':
                Pad(flag ? "true" : "false", spec);
                break;
            case double number:
                Float(number, spec);
                break;
            case long or GoInt64 or ulong or byte:
                Integer(value, spec);
                break;
            case byte[] bytes when spec.Verb is 's' or 'q' or 'x' or 'X':
                Text(GoText.Decode(bytes), spec);
                break;
            case byte[] or List<object?>:
                Elements(value, spec);
                break;
            case Dictionary<string, object?> table:
                Map(table, spec);
                break;
            case GoObject held:
                Object(held, spec);
                break;
            default:
                Bad(value, spec);
                break;
        }
    }

    /// <summary>%#v and %p show what Go alone knows: its types and addresses.</summary>
    private static void RefuseAddresses(Spec spec)
    {
        if (spec is { Verb: 'v', Sharp: true } or { Verb: 'p' })
        {
            throw HelmException.Unsupported($"printf with %{(spec.Sharp ? "#" : "")}{spec.Verb}");
        }
    }

    private void Nil(Spec spec, bool top)
    {
        if (spec.Verb is 'v' || !top)
        {
            Pad("<nil>", spec);
        }
        else
        {
            Append($"%!{spec.Verb}(<nil>)");
        }
    }

    private void Elements(object value, Spec spec)
    {
        _text.Append('[');
        var first = true;
        foreach (var item in GoTypes.Items(value)!)
        {
            if (!first)
            {
                _text.Append(' ');
            }

            first = false;
            Print(item, spec);
        }

        _text.Append(']');
    }

    private void Map(Dictionary<string, object?> table, Spec spec)
    {
        _text.Append("map[");
        var first = true;
        foreach (var key in table.Keys.Order(StringComparer.Ordinal))
        {
            if (!first)
            {
                _text.Append(' ');
            }

            first = false;
            Print(key, spec);
            _text.Append(':');
            Print(table[key], spec);
        }

        _text.Append(']');
    }

    private void Object(GoObject value, Spec spec)
    {
        switch (value)
        {
            case HelmKubeVersion { Prints: false } when spec != new Spec('v') && spec != new Spec('s'):
                throw HelmException.Unsupported("printing the fields of a struct with a format");
            case { Text: { } shown } when spec.Verb is 'v' or 's' or 'q' or 'x' or 'X':
                Text(shown, spec);
                break;
            default:
                throw HelmException.Unsupported($"printing a {value.TypeName}");
        }
    }

    private void Bad(object? value, Spec spec)
    {
        _text.Append("%!").Append(spec.Verb).Append('(').Append(GoTypes.Name(value)).Append('=');
        Print(value, spec with { Verb = 'v' });
        _text.Append(')');
    }

    private void Text(string text, Spec spec)
    {
        switch (spec.Verb)
        {
            case 'v' or 's':
                Pad(Cut(text, spec), spec);
                break;
            case 'q' when spec is { Sharp: true } or { Plus: true }:
                throw HelmException.Unsupported("printf with %#q or %+q");
            case 'q':
                Pad(Quote(Cut(text, spec), budget), spec);
                break;
            case 'x' or 'X' when !spec.Sharp && !spec.Space && spec.Precision is null:
                var bytes = GoText.Encode(text);
                Pad(spec.Verb is 'x' ? Convert.ToHexStringLower(bytes) : Convert.ToHexString(bytes), spec);
                break;
            case 'x' or 'X':
                throw HelmException.Unsupported("printf with flags for %x of a string");
            default:
                Bad(text, spec);
                break;
        }
    }

    /// <summary>The precision of %s counts letters.</summary>
    private static string Cut(string text, Spec spec)
    {
        if (spec.Precision is not { } count)
        {
            return text;
        }

        var at = 0;
        while (count-- > 0 && at < text.Length)
        {
            at += char.IsHighSurrogate(text[at]) ? 2 : 1;
        }

        return text[..at];
    }

    private void Pad(string text, Spec spec, bool zeros = false)
    {
        budget.Charge(text.Length + (spec.Width ?? 0));
        var missing = (spec.Width ?? 0) - text.EnumerateRunes().Count();
        if (missing > 0 && !spec.Minus)
        {
            _text.Append(zeros || (spec.Zero && !zeros && spec.Verb is not 'v') ? '0' : ' ', missing);
        }

        _text.Append(text);
        if (missing > 0 && spec.Minus)
        {
            _text.Append(' ', missing);
        }
    }

    private void Integer(object value, Spec spec)
    {
        GoTypes.Integer(value, out var plain);
        BigInteger number = value is ulong unsigned ? unsigned : plain;
        if (spec.Verb is 'c' or 'q' or 'U')
        {
            Letter(number, spec);
            return;
        }

        if (Written(BigInteger.Abs(number), spec) is not { } text)
        {
            Bad(value, spec);
            return;
        }

        if (spec.Precision is { } precision)
        {
            if (spec.Sharp || spec.Verb is 'O')
            {
                throw HelmException.Unsupported("printf with a precision and a prefix");
            }

            budget.Charge(precision);
            text = precision is 0 && number.IsZero ? "" : text.PadLeft(precision, '0');
        }

        Signed(number < 0 ? "-" : Sign(spec), text, spec with { Zero = spec.Zero && spec.Precision is null });
    }

    /// <summary>The digits in the base of the verb, with its prefix; null for a verb that is not of a number.</summary>
    private static string? Written(BigInteger digits, Spec spec) =>
        spec.Verb switch
        {
            'd' or 'v' => digits.ToString(CultureInfo.InvariantCulture),
            'b' => Prefix("0b", spec) + Digits(digits, 2),
            'o' => Prefix("0", spec) + Digits(digits, 8),
            'O' => "0o" + Digits(digits, 8),
            'x' => Prefix("0x", spec) + Digits(digits, 16),
            'X' => Prefix("0X", spec) + Digits(digits, 16).ToUpperInvariant(),
            _ => null,
        };

    private static string Prefix(string prefix, Spec spec) => spec.Sharp ? prefix : "";

    /// <summary>%c, %q and %U: the number as the code of a letter.</summary>
    private void Letter(BigInteger number, Spec spec)
    {
        var rune =
            number >= 0 && number <= 0x10FFFF && Rune.IsValid((int)number)
                ? new Rune((int)number)
                : Rune.ReplacementChar;
        Pad(
            spec.Verb switch
            {
                'c' => rune.ToString(),
                'U' => "U+" + ((long)number).ToString("X4", CultureInfo.InvariantCulture),
                _ => $"'{Escape(rune, '\'')}'",
            },
            spec with
            {
                Zero = false,
            }
        );
    }

    private static string Sign(Spec spec) =>
        spec switch
        {
            { Plus: true } => "+",
            { Space: true } => " ",
            _ => "",
        };

    /// <summary>Zeros go between the sign and the digits, spaces before the sign.</summary>
    private void Signed(string sign, string digits, Spec spec)
    {
        if (spec is { Zero: true, Minus: false, Width: { } width } && width > sign.Length + digits.Length)
        {
            budget.Charge(width);
            _text.Append(sign).Append('0', width - sign.Length - digits.Length).Append(digits);
        }
        else
        {
            Pad(sign + digits, spec with { Zero = false });
        }
    }

    private static string Digits(BigInteger number, int radix)
    {
        if (number.IsZero)
        {
            return "0";
        }

        var digits = new Stack<char>();
        for (; !number.IsZero; number /= radix)
        {
            digits.Push("0123456789abcdef"[(int)(number % radix)]);
        }

        return new([.. digits]);
    }

    private void Float(double number, Spec spec)
    {
        if (spec.Sharp || spec.Verb is 'b' or 'x' or 'X')
        {
            throw HelmException.Unsupported($"printf with %{(spec.Sharp ? "#" : "")}{spec.Verb} of a float");
        }

        if (!double.IsFinite(number))
        {
            Pad(Shortest(number), spec with { Zero = false });
            return;
        }

        var size = Math.Abs(number);
        string text;
        switch (spec.Verb)
        {
            case 'v' or 'g' or 'G':
                text = spec.Precision is { } digits ? General(size, digits) : Shortest(size);
                break;
            case 'e' or 'E':
                text = Exponent(size, spec.Precision ?? 6);
                break;
            case 'f' or 'F':
                text = Fixed(size, spec.Precision ?? 6);
                break;
            default:
                Bad(number, spec);
                return;
        }

        Signed(
            double.IsNegative(number) ? "-" : Sign(spec),
            spec.Verb is 'G' or 'E' ? text.ToUpperInvariant() : text,
            spec
        );
    }

    /// <summary>strconv's 'g' with the fewest digits: an exponent from a million on and below 0.0001.</summary>
    public static string Shortest(double number)
    {
        if (!double.IsFinite(number))
        {
            return number switch
            {
                double.PositiveInfinity => "+Inf",
                double.NegativeInfinity => "-Inf",
                _ => "NaN",
            };
        }

        var (digits, exponent) = Decompose(number);
        var sign = double.IsNegative(number) ? "-" : "";
        return sign
            + (number is not 0 && exponent is < -4 or >= 6 ? Scientific(digits, exponent) : Plain(digits, exponent));
    }

    /// <summary>The digits as JSON writes them: an exponent only from 1e21 on and below 1e-6.</summary>
    public static string Json(double number)
    {
        var (digits, exponent) = Decompose(number);
        var sign = double.IsNegative(number) ? "-" : "";
        if (number is 0 || exponent is >= -6 and < 21)
        {
            return sign + Plain(digits, exponent);
        }

        var text = Scientific(digits, exponent);
        return sign + (text is [.., '-', '0', var last] ? text[..^2] + last : text);
    }

    /// <summary>The shortest digits that read back as the number, d.ddd times ten to the exponent.</summary>
    private static (string Digits, int Exponent) Decompose(double number)
    {
        var size = Math.Abs(number);
        var text = Enumerable
            .Range(0, 17)
            .Select(precision => size.ToString($"E{precision}", CultureInfo.InvariantCulture))
            .First(candidate => double.Parse(candidate, CultureInfo.InvariantCulture).CompareTo(size) is 0);
        var at = text.IndexOf('E', StringComparison.Ordinal);
        var digits = text[..at].Replace(".", "", StringComparison.Ordinal).TrimEnd('0');
        return (
            digits.Length is 0 ? "0" : digits,
            int.Parse(text.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture)
        );
    }

    private static string Scientific(string digits, int exponent) =>
        digits[..1]
        + (digits.Length > 1 ? "." + digits[1..] : "")
        + (exponent < 0 ? "e-" : "e+")
        + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);

    private static string Plain(string digits, int exponent)
    {
        if (exponent < 0)
        {
            return "0." + new string('0', -exponent - 1) + digits;
        }

        return digits.Length <= exponent + 1
            ? digits.PadRight(exponent + 1, '0')
            : digits[..(exponent + 1)] + "." + digits[(exponent + 1)..];
    }

    private static string General(double number, int precision)
    {
        precision = Math.Max(precision, 1);
        var text = Exponent(number, precision - 1);
        var at = text.IndexOf('e', StringComparison.Ordinal);
        var exponent = int.Parse(text.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = text[..at].Replace(".", "", StringComparison.Ordinal).TrimEnd('0');
        digits = digits.Length is 0 ? "0" : digits;
        return number is not 0 && (exponent < -4 || exponent >= precision)
            ? Scientific(digits, exponent)
            : Plain(digits, exponent);
    }

    private static string Exponent(double number, int precision)
    {
        var text = number.ToString($"E{precision}", CultureInfo.InvariantCulture);
        var at = text.IndexOf('E', StringComparison.Ordinal);
        var exponent = int.Parse(text.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        return text[..at]
            + (exponent < 0 ? "e-" : "e+")
            + Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>A fixed number of decimals from the exact value, a tie to the even digit; .NET rounds ties away.</summary>
    private static string Fixed(double number, int precision)
    {
        if (precision > 400)
        {
            throw HelmException.Unsupported("printf with more than 400 decimals");
        }

        var bits = BitConverter.DoubleToInt64Bits(number);
        var raw = (int)((bits >> 52) & 0x7FF);
        var mantissa = (BigInteger)((bits & 0xFFFFFFFFFFFFF) | (raw is 0 ? 0 : 1L << 52));
        var power = Math.Max(raw, 1) - 1075;
        var scaled = mantissa * BigInteger.Pow(10, precision);
        BigInteger whole;
        if (power >= 0)
        {
            whole = scaled << power;
        }
        else
        {
            whole = BigInteger.DivRem(scaled, BigInteger.One << -power, out var rest);
            var half = BigInteger.One << (-power - 1);
            if (rest > half || (rest == half && !whole.IsEven))
            {
                whole++;
            }
        }

        var digits = whole.ToString(CultureInfo.InvariantCulture).PadLeft(precision + 1, '0');
        return precision is 0 ? digits : digits[..^precision] + "." + digits[^precision..];
    }

    /// <summary>strconv.Quote: what cannot be seen is escaped.</summary>
    public static string Quote(string text, HelmBudget budget)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        for (var at = 0; at < text.Length; )
        {
            if (Rune.TryGetRuneAt(text, at, out var rune))
            {
                quoted.Append(Escape(rune, '"'));
                at += rune.Utf16SequenceLength;
            }
            else
            {
                quoted.Append(CultureInfo.InvariantCulture, $"\\x{(byte)text[at++]:x2}");
            }
        }

        budget.Charge(quoted.Length);
        return quoted.Append('"').ToString();
    }

    private static string Escape(Rune rune, char quote) =>
        rune.Value switch
        {
            '\\' => @"\\",
            7 => @"\a",
            8 => @"\b",
            12 => @"\f",
            '\n' => @"\n",
            '\r' => @"\r",
            '\t' => @"\t",
            11 => @"\v",
            _ when rune.Value == quote => "\\" + quote,
            < ' ' or 0x7F => $"\\x{rune.Value.ToString("x2", CultureInfo.InvariantCulture)}",
            _ when Visible(rune) => rune.ToString(),
            < 0x10000 => $"\\u{rune.Value.ToString("x4", CultureInfo.InvariantCulture)}",
            _ => $"\\U{rune.Value.ToString("x8", CultureInfo.InvariantCulture)}",
        };

    /// <summary>unicode.IsPrint: letters, marks, numbers, punctuation, symbols and the plain space.</summary>
    public static bool Visible(Rune rune) =>
        rune.Value is ' '
        || Rune.GetUnicodeCategory(rune)
            is not (
                UnicodeCategory.Control
                or UnicodeCategory.Format
                or UnicodeCategory.Surrogate
                or UnicodeCategory.PrivateUse
                or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.SpaceSeparator
                or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator
            );
}
