using System.Buffers.Text;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Reads YAML as Helm does, which is not YAML 1.2: <c>yes</c> and <c>on</c> are booleans, <c>0644</c> is octal, keys
/// keep their case, the last of two equal keys wins, and every number becomes a double (Helm goes through JSON).
/// The result holds only string, double, bool, null, <see cref="List{T}"/> and ordinal dictionaries.
/// </summary>
internal sealed partial class HelmYamlReader
{
    private const string CoreTag = "tag:yaml.org,2002:";

    private readonly Parser _parser;
    private readonly HelmBudget _budget;
    private readonly Dictionary<string, object?> _anchors = new(StringComparer.Ordinal);

    private HelmYamlReader(string text, HelmBudget budget)
    {
        _parser = new(new StringReader(text));
        _budget = budget;
    }

    /// <summary>The first document's table; empty for an empty file. Throws <see cref="HelmException"/>.</summary>
    public static Dictionary<string, object?> Table(byte[] content, HelmBudget budget) =>
        Read(Encoding.UTF8.GetString(content), budget) switch
        {
            null => new(StringComparer.Ordinal),
            Dictionary<string, object?> table => table,
            _ => throw HelmException.Chart("the file is not a table of keys and values"),
        };

    public static object? Read(string text, HelmBudget budget)
    {
        try
        {
            var reader = new HelmYamlReader(text, budget);
            reader._parser.Consume<StreamStart>();
            return reader._parser.TryConsume<DocumentStart>(out _) ? reader.Node() : null;
        }
        catch (YamlException error)
        {
            // Helm's parser and this one do not refuse exactly the same files, so the chart is not blamed.
            throw new HelmException(
                HelmFailureKinds.Unknown,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"harness cannot read the YAML at line {error.Start.Line}: {error.Message.Split('\n')[0]}"
                )
            )
            {
                Unfinished = error.End.Index >= text.TrimEnd().Length,
            };
        }
    }

    private object? Node()
    {
        HelmBudget.Stack();
        _budget.Value();
        if (_parser.TryConsume<AnchorAlias>(out var alias))
        {
            return _anchors.TryGetValue(alias.Value.Value, out var known)
                ? known
                : throw HelmException.Chart(
                    // its name is not given: it may be a password that starts with an asterisk and lacks its quotes
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"the YAML uses an anchor at line {alias.Start.Line} without defining it; text that starts with * needs quotes"
                    )
                );
        }

        if (_parser.TryConsume<Scalar>(out var scalar))
        {
            return Keep(scalar.Anchor, Scalar(scalar));
        }

        if (_parser.TryConsume<SequenceStart>(out var sequence))
        {
            List<object?> list = [];
            while (!_parser.TryConsume<SequenceEnd>(out _))
            {
                list.Add(Node());
            }

            return Keep(sequence.Anchor, list);
        }

        var start = _parser.Consume<MappingStart>();
        Dictionary<string, object?> table = new(StringComparer.Ordinal);
        while (!_parser.TryConsume<MappingEnd>(out _))
        {
            if (
                _parser.Accept<Scalar>(out var key)
                && key is { Value: "<<", Style: ScalarStyle.Plain, Tag.IsEmpty: true }
            )
            {
                _parser.MoveNext();
                Merge(table, Node());
            }
            else
            {
                table[Key(Node())] = Node();
            }
        }

        return Keep(start.Anchor, table);
    }

    private object? Keep(AnchorName anchor, object? value)
    {
        if (!anchor.IsEmpty)
        {
            _anchors[anchor.Value] = value;
        }

        return value;
    }

    /// <summary>A merge key overwrites what stands before it; of several tables the first wins.</summary>
    private void Merge(Dictionary<string, object?> table, object? merged)
    {
        switch (merged)
        {
            case Dictionary<string, object?> one:
                foreach (var (key, value) in one)
                {
                    _budget.Value();
                    table[key] = value;
                }

                break;
            case List<object?> several when several.TrueForAll(item => item is Dictionary<string, object?>):
                for (var at = several.Count - 1; at >= 0; at--)
                {
                    Merge(table, several[at]);
                }

                break;
            default:
                throw HelmException.Chart("the YAML merges (<<) something that is not a table");
        }
    }

    private static string Key(object? key) =>
        key switch
        {
            string text => text,
            bool flag => flag ? "true" : "false",
            double number => Number(number),
            _ => throw HelmException.Chart("the YAML has a key that is not text, a number or a boolean"),
        };

    /// <summary>A number as Go prints it: 1000 and 1.5, not 1E+3.</summary>
    public static string Number(double number) =>
        Math.Abs(number) < 1e21 && double.IsInteger(number)
            ? ((BigInteger)number).ToString(CultureInfo.InvariantCulture)
            : number.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e');

    private static object? Scalar(Scalar scalar)
    {
        var tag = scalar.Tag.IsEmpty || scalar.Tag.IsNonSpecific ? "" : scalar.Tag.Value;
        if (!tag.StartsWith(CoreTag, StringComparison.Ordinal))
        {
            return tag.Length is 0 && scalar is { Style: ScalarStyle.Plain, Tag.IsEmpty: true }
                ? Resolve(scalar.Value)
                : scalar.Value;
        }

        var value = tag[CoreTag.Length..] is "str" or "binary" ? null : Resolve(scalar.Value);
        return tag[CoreTag.Length..] switch
        {
            "binary" => Binary(scalar.Value),
            "int" or "float" => value as double? ?? throw Mismatch(),
            "bool" => value as bool? ?? throw Mismatch(),
            "null" => value is null ? null : throw Mismatch(),
            _ => scalar.Value,
        };

        static HelmException Mismatch() => HelmException.Chart("the YAML has a value that does not fit its tag");
    }

    private static string Binary(string text)
    {
        var bytes = new byte[Base64.GetMaxDecodedFromUtf8Length(text.Length)];
        return Convert.TryFromBase64String(text, bytes, out var count)
            ? Encoding.UTF8.GetString(bytes, 0, count)
            : throw HelmException.Chart("the YAML has a !!binary value that is not base64");
    }

    private static object? Resolve(string text)
    {
        switch (text)
        {
            case "" or "~" or "null" or "Null" or "NULL":
                return null;
            case "y" or "Y" or "yes" or "Yes" or "YES" or "true" or "True" or "TRUE" or "on" or "On" or "ON":
                return true;
            case "n" or "N" or "no" or "No" or "NO" or "false" or "False" or "FALSE" or "off" or "Off" or "OFF":
                return false;
            case ".nan" or ".NaN" or ".NAN" or ".inf" or ".Inf" or ".INF":
            case "+.inf" or "+.Inf" or "+.INF" or "-.inf" or "-.Inf" or "-.INF":
                throw HelmException.Chart("the YAML has a number that is not finite, which Helm refuses");
        }

        if (!char.IsAsciiDigit(text[0]) && text[0] is not ('+' or '-' or '.'))
        {
            return text;
        }

        var plain = text.Replace("_", "", StringComparison.Ordinal);
        if (Integer(plain) is { } integer)
        {
            return integer;
        }

        return Float().IsMatch(plain) ? Finite(double.Parse(plain, CultureInfo.InvariantCulture)) : text;
    }

    private static double Finite(double number) =>
        double.IsFinite(number)
            ? number
            : throw HelmException.Chart("the YAML has a number that is not finite, which Helm refuses");

    /// <summary>A 64-bit integer in Go's notation: 0x, 0o, 0b, and octal for a leading zero.</summary>
    private static double? Integer(string text)
    {
        var digits = text.AsSpan(text.Length > 0 && text[0] is '+' or '-' ? 1 : 0);
        var radix = 10;
        if (digits is ['0', _, ..])
        {
            (radix, var skip) = digits[1] switch
            {
                'x' or 'X' => (16, 2),
                'o' or 'O' => (8, 2),
                'b' or 'B' => (2, 2),
                _ => (8, 1),
            };
            digits = digits[skip..];
        }

        if (digits.IsEmpty || digits.Length > 64)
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

        if (value > ulong.MaxValue)
        {
            return null;
        }

        return text[0] is '-' ? -(double)value : (double)value;
    }

    [GeneratedRegex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$")]
    private static partial Regex Float();
}
