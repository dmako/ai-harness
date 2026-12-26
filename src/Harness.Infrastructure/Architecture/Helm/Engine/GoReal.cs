using System.Globalization;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>strconv.ParseFloat: decimal numbers and hexadecimal ones such as 0x1.8p-3.</summary>
internal static partial class GoReal
{
    private const int Precision = 53;
    private const int MaxExponent = 1023;
    private const int MinExponent = -1022;

    /// <summary>The nearest number; null for what is no number or too large. Infinity and NaN are not read.</summary>
    public static double? Parse(string text)
    {
        if (!Separated(text))
        {
            return null;
        }

        text = text.Replace("_", "", StringComparison.Ordinal);
        double number;
        if (Decimal().IsMatch(text))
        {
            number = double.Parse(text, CultureInfo.InvariantCulture);
        }
        else if (Hexadecimal().Match(text) is { Success: true } match)
        {
            number = Read(match.Groups[2].ValueSpan, match.Groups[3].ValueSpan, match.Groups[4].ValueSpan);
            number = match.Groups[1].Value is "-" ? -number : number;
        }
        else
        {
            return null;
        }

        return double.IsFinite(number) ? number : null;
    }

    /// <summary>Whether every underscore stands between two digits, or between 0x, 0o or 0b and a digit.</summary>
    public static bool Separated(string text)
    {
        var rest = text.AsSpan(text is ['+' or '-', ..] ? 1 : 0);
        var hexadecimal = rest is ['0', 'x' or 'X', ..];
        var based = hexadecimal || rest is ['0', 'o' or 'O' or 'b' or 'B', ..];
        var (digit, underscore) = (based, false);
        foreach (var letter in rest[(based ? 2 : 0)..])
        {
            var next = hexadecimal ? char.IsAsciiHexDigit(letter) : char.IsAsciiDigit(letter);
            if ((underscore && !next) || (letter is '_' && !digit))
            {
                return false;
            }

            (digit, underscore) = (next, letter is '_');
        }

        return !underscore;
    }

    private static double Read(ReadOnlySpan<char> whole, ReadOnlySpan<char> fraction, ReadOnlySpan<char> power)
    {
        var (mantissa, exponent) = (0UL, 0);
        foreach (var letter in whole)
        {
            Append(letter);
        }

        foreach (var letter in fraction)
        {
            Append(letter);
            exponent -= 4;
        }

        return Nearest(mantissa, exponent + Power(power));

        // digits beyond 57 bits cannot change the result, only that one of them is not zero can
        void Append(char letter)
        {
            var digit = (ulong)Convert.ToInt32(letter.ToString(), 16);
            if (mantissa >> 56 is 0)
            {
                mantissa = mantissa * 16 + digit;
                return;
            }

            mantissa |= digit is 0 ? 0UL : 1UL;
            exponent += 4;
        }
    }

    private static int Power(ReadOnlySpan<char> text)
    {
        var power = 0;
        foreach (var letter in text.TrimStart("+-"))
        {
            // Go stops counting here too: it is far out of range
            power = power < 10000 ? power * 10 + (letter - '0') : power;
        }

        return text is ['-', ..] ? -power : power;
    }

    /// <summary>mantissa * 2^exponent, a half rounded to even; below the normal numbers fewer bits are kept.</summary>
    private static double Nearest(ulong mantissa, int exponent)
    {
        var bits = 64 - (int)ulong.LeadingZeroCount(mantissa);
        var first = exponent + bits - 1;
        if (mantissa is 0 || first > MaxExponent)
        {
            return mantissa is 0 ? 0 : double.PositiveInfinity;
        }

        var dropped = bits - Precision + Math.Max(MinExponent - first, 0);
        if (dropped > bits)
        {
            return 0;
        }

        if (dropped > 0)
        {
            var (kept, rest) = (mantissa >> dropped, mantissa & ((1UL << dropped) - 1));
            var half = 1UL << (dropped - 1);
            mantissa = rest > half || (rest == half && kept % 2 is 1) ? kept + 1 : kept;
            exponent += dropped;
        }

        return Math.ScaleB(mantissa, exponent);
    }

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?\z")]
    private static partial Regex Decimal();

    [GeneratedRegex(@"^([-+]?)0[xX](?=\.?[0-9a-fA-F])([0-9a-fA-F]*)(?:\.([0-9a-fA-F]*))?[pP]([-+]?[0-9]+)\z")]
    private static partial Regex Hexadecimal();
}
