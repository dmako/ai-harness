using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Sprig's arithmetic: whole numbers unless the name ends in f, and 0 for what is no number.</summary>
internal static partial class HelmFunctions
{
    private static void AddNumbers(Dictionary<string, HelmFunction> table)
    {
        table.Add("int", "a", (_, given) => Whole64(given[0]));
        table.Add("int64", "a", (_, given) => new GoInt64(Whole64(given[0])));
        table.Add("float64", "a", (_, given) => Real(given[0]));
        table.Add("atoi", "s", (_, given) => Decimal10(given.Str(0)));
        table.Add("toDecimal", "a", (frame, given) => new GoInt64(Octal(GoFormat.Value(given[0], frame.Budget))));
        table.Add("add1", "a", (_, given) => new GoInt64(unchecked(Whole64(given[0]) + 1)));
        table.Add(
            "add",
            "a*",
            (_, given) => new GoInt64(given.Aggregate(0L, (sum, one) => unchecked(sum + Whole64(one))))
        );
        table.Add("sub", "aa", (_, given) => new GoInt64(unchecked(Whole64(given[0]) - Whole64(given[1]))));
        table.Add(
            "mul",
            "aa*",
            (_, given) => new GoInt64(given.Aggregate(1L, (product, one) => unchecked(product * Whole64(one))))
        );
        table.Add("div", "aa", (_, given) => new GoInt64(Divided(given, (left, right) => left / right)));
        table.Add("mod", "aa", (_, given) => new GoInt64(Divided(given, (left, right) => left % right)));
        table.Add("max", "aa*", (_, given) => new GoInt64(given.Max(Whole64)));
        table.Add("biggest", "aa*", (_, given) => new GoInt64(given.Max(Whole64)));
        table.Add("min", "aa*", (_, given) => new GoInt64(given.Min(Whole64)));
        table.Add("maxf", "aa*", (_, given) => given.Select(Real).Aggregate(Math.Max));
        table.Add("minf", "aa*", (_, given) => given.Select(Real).Aggregate(Math.Min));
        table.Add("add1f", "a", (frame, given) => GoDecimal.Fold([given[0], 1L], frame.Budget, GoDecimal.Add));
        table.Add("addf", "a*", (frame, given) => GoDecimal.Fold([0L, .. given], frame.Budget, GoDecimal.Add));
        table.Add("subf", "aa*", (frame, given) => GoDecimal.Fold(given, frame.Budget, GoDecimal.Subtract));
        table.Add("mulf", "aa*", (frame, given) => GoDecimal.Fold(given, frame.Budget, GoDecimal.Multiply));
        table.Add("divf", "aa*", (frame, given) => GoDecimal.Fold(given, frame.Budget, GoDecimal.Divide));
        table.Add("floor", "a", (_, given) => Math.Floor(Real(given[0])));
        table.Add("ceil", "a", (_, given) => Math.Ceiling(Real(given[0])));
        table.Add(
            "round",
            "aif*",
            (_, given) => Round(Real(given[0]), given.Int(1), given.Length > 2 ? (double)given[2]! : 0.5)
        );
        table.Add("until", "i", (frame, given) => Until(0, given.Int(0), given.Int(0) < 0 ? -1 : 1, frame.Budget));
        table.Add("untilStep", "iii", (frame, given) => Until(given.Int(0), given.Int(1), given.Int(2), frame.Budget));
        table.Add("seq", "i*", (frame, given) => Sequence([.. given.Select(one => (long)one!)], frame.Budget));
    }

    /// <summary>spf13/cast's ToInt64: text in Go's notation, so "010" is eight; "2.0" is two, "2.5" is nothing.</summary>
    internal static long Whole64(object? value)
    {
        switch (value)
        {
            case double number:
                // out of range Go gives what the processor does, on the usual ones the smallest number
                return number is >= -9.2233720368547758E18 and < 9.2233720368547758E18 ? (long)number : long.MinValue;
            case bool flag:
                return flag ? 1 : 0;
            case string text:
                return Based(ZeroDecimals().Replace(text, ""));
            default:
                return GoTypes.Integer(value, out var integer) ? integer : 0;
        }
    }

    [GeneratedRegex(@"\.0+\z")]
    private static partial Regex ZeroDecimals();

    private static long Based(string text)
    {
        var match = Notation().Match(text);
        if (!match.Success)
        {
            return 0;
        }

        var radix = match.Groups[2].Value.ToUpperInvariant() switch
        {
            "0X" => 16,
            "0B" => 2,
            "" => 10,
            _ => 8,
        };
        return Parsed64(match.Groups[1].Value, match.Groups[3].Value.Replace("_", "", StringComparison.Ordinal), radix)
            ?? 0;
    }

    [GeneratedRegex(
        @"^([-+]?)(0[xXbBoO](?=_?[0-9a-fA-F])|0(?=_?[0-9]))?((?<=0[xXbBoO]?)_?[0-9a-fA-F]+(?:_[0-9a-fA-F]+)*|[0-9]+(?:_[0-9]+)*)\z"
    )]
    private static partial Regex Notation();

    /// <summary>The number, or null when a digit is not one of the radix or it does not fit in 64 bits.</summary>
    private static long? Parsed64(string sign, string digits, int radix)
    {
        var value = BigInteger.Zero;
        foreach (var letter in digits)
        {
            var digit = char.IsAsciiHexDigit(letter) ? Convert.ToInt32(letter.ToString(), 16) : radix;
            if (digit >= radix)
            {
                return null;
            }

            value = value * radix + digit;
            if (value > ulong.MaxValue)
            {
                return null;
            }
        }

        value = sign is "-" ? -value : value;
        return value >= long.MinValue && value <= long.MaxValue ? (long)value : null;
    }

    /// <summary>strconv.Atoi with its error ignored: 0 for no number, the limit for one too large.</summary>
    private static long Decimal10(string text)
    {
        var digits = text.AsSpan(text is ['+' or '-', ..] ? 1 : 0);
        if (digits.IsEmpty || digits.ContainsAnyExceptInRange('0', '9'))
        {
            return 0;
        }

        return Parsed64(text[0] is '-' ? "-" : "", digits.ToString(), 10)
            ?? (text[0] is '-' ? long.MinValue : long.MaxValue);
    }

    /// <summary>toDecimal reads a number written in octal.</summary>
    private static long Octal(string text)
    {
        var digits = text.AsSpan(text is ['+' or '-', ..] ? 1 : 0);
        return digits.IsEmpty ? 0 : Parsed64(text[..1], digits.ToString(), 8) ?? 0;
    }

    /// <summary>spf13/cast's ToFloat64.</summary>
    internal static double Real(object? value)
    {
        switch (value)
        {
            case double number:
                return number;
            case bool flag:
                return flag ? 1 : 0;
            case ulong unsigned:
                return unsigned;
            case string text when RealText().IsMatch(text):
                var parsed = double.Parse(text, CultureInfo.InvariantCulture);
                return double.IsFinite(parsed) ? parsed : 0;
            case string text when RealName().IsMatch(text):
                throw HelmException.Unsupported("calculating with infinity or a hexadecimal fraction");
            default:
                return GoTypes.Integer(value, out var integer) ? integer : 0;
        }
    }

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")]
    private static partial Regex RealText();

    [GeneratedRegex(
        @"^[-+]?(inf|infinity|nan|0x[0-9a-f_.]*p[-+]?[0-9]+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex RealName();

    private static long Divided(object?[] given, Func<long, long, long> operation)
    {
        var (left, right) = (Whole64(given[0]), Whole64(given[1]));
        return right switch
        {
            0 => throw Bad("runtime error: integer divide by zero"),
            // the one division .NET refuses and Go lets overflow
            -1 => unchecked(operation(1, 1) is 1 ? -left : 0),
            _ => operation(left, right),
        };
    }

    private static double Round(double value, long places, double on)
    {
        var power = Math.Pow(10, places);
        var digit = power * value;
        var rounded = digit - Math.Truncate(digit) >= on ? Math.Ceiling(digit) : Math.Floor(digit);
        return rounded / power;
    }

    private static GoTypedList Until(long start, long stop, long step, HelmBudget budget)
    {
        if (stop < start ? step >= 0 : step <= 0)
        {
            return new("int", []);
        }

        var count = ((Int128)stop - start + step - Math.Sign(step)) / step;
        budget.Values(count > long.MaxValue ? long.MaxValue : (long)count);
        var list = new object?[(int)count];
        for (var at = 0; at < list.Length; at++)
        {
            list[at] = start + at * step;
        }

        return new("int", list);
    }

    private static string Sequence(long[] given, HelmBudget budget)
    {
        var (start, step, end) = given switch
        {
            [var last] => (1L, last < 1 ? -1L : 1L, last),
            [var first, var last] => (first, last < first ? -1L : 1L, last),
            [var first, var by, var last] => (first, by, last),
            _ => (0L, 0L, 0L),
        };
        if (step is 0 || (end < start && step > 0))
        {
            return "";
        }

        var numbers = Until(start, unchecked(end + (end < start ? -1 : 1)), step, budget);
        return string.Join(' ', numbers);
    }
}

/// <summary>shopspring/decimal: exact, except that a division stops at 16 decimals.</summary>
internal readonly record struct GoDecimal(BigInteger Value, int Exponent)
{
    private const int Precision = 16;

    public static double Fold(object?[] numbers, HelmBudget budget, Func<GoDecimal, GoDecimal, GoDecimal> operation)
    {
        var result = Of(HelmFunctions.Real(numbers[0]));
        foreach (var number in numbers.Skip(1))
        {
            result = operation(result, Of(HelmFunctions.Real(number)));
            budget.Charge(result.Value.GetByteCount());
        }

        return double.Parse(
            string.Create(CultureInfo.InvariantCulture, $"{result.Value}E{result.Exponent}"),
            CultureInfo.InvariantCulture
        );
    }

    private static GoDecimal Of(double number)
    {
        if (!double.IsFinite(number))
        {
            throw HelmException.Chart("Cannot create a Decimal from a number that is not finite");
        }

        var text = GoFormat.Shortest(number);
        var at = text.IndexOf('e', StringComparison.Ordinal);
        var exponent =
            at < 0 ? 0 : int.Parse(text.AsSpan(at + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var digits = at < 0 ? text : text[..at];
        var point = digits.IndexOf('.', StringComparison.Ordinal);
        return new(
            BigInteger.Parse(digits.Replace(".", "", StringComparison.Ordinal), CultureInfo.InvariantCulture),
            exponent - (point < 0 ? 0 : digits.Length - point - 1)
        );
    }

    private BigInteger At(int exponent) => Value * BigInteger.Pow(10, Exponent - exponent);

    public static GoDecimal Add(GoDecimal left, GoDecimal right)
    {
        var exponent = Math.Min(left.Exponent, right.Exponent);
        return new(left.At(exponent) + right.At(exponent), exponent);
    }

    public static GoDecimal Subtract(GoDecimal left, GoDecimal right) => Add(left, right with { Value = -right.Value });

    public static GoDecimal Multiply(GoDecimal left, GoDecimal right) =>
        new(left.Value * right.Value, left.Exponent + right.Exponent);

    public static GoDecimal Divide(GoDecimal left, GoDecimal right)
    {
        if (right.Value.IsZero)
        {
            throw HelmException.Chart("decimal division by 0");
        }

        var shift = left.Exponent - right.Exponent + Precision;
        var (above, below) = (left.Value, right.Value);
        above *= shift > 0 ? BigInteger.Pow(10, shift) : 1;
        below *= shift < 0 ? BigInteger.Pow(10, -shift) : 1;
        var quotient = BigInteger.DivRem(BigInteger.Abs(above), BigInteger.Abs(below), out var rest);
        quotient += rest * 2 >= BigInteger.Abs(below) ? 1 : 0;
        return new(above.Sign * below.Sign < 0 ? -quotient : quotient, -Precision);
    }
}
