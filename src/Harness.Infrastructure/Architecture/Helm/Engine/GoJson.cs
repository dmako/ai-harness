using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>JSON as Go's encoding/json writes it: sorted keys, and &lt;, &gt; and &amp; escaped unless raw.</summary>
internal sealed class GoJson
{
    private readonly StringBuilder _text = new();
    private readonly HelmBudget _budget;
    private readonly bool _raw;
    private readonly string? _indent;

    private GoJson(HelmBudget budget, bool raw, string? indent) => (_budget, _raw, _indent) = (budget, raw, indent);

    /// <summary>The text, or null where Go gives an error: a number that is not finite.</summary>
    public static string? Write(object? value, HelmBudget budget, bool raw = false, string? indent = null)
    {
        var json = new GoJson(budget, raw, indent);
        return json.Value(value, 0) ? json._text.ToString() : null;
    }

    /// <summary>Keys as Go orders them: by their bytes.</summary>
    public static IEnumerable<string> Keys(Dictionary<string, object?> table) =>
        table is GoFields ? table.Keys : table.Keys.Order(Bytes.Order);

    private bool Value(object? value, int depth)
    {
        HelmBudget.Stack();
        _budget.Step();
        switch (value)
        {
            case null or GoTypedList { Nil: true }:
                return Add("null");
            case string text:
                Text(text);
                return true;
            case bool flag:
                return Add(flag ? "true" : "false");
            case double number:
                return double.IsFinite(number) && Add(GoFormat.Json(number));
            case ulong unsigned:
                return Add(unsigned.ToString(CultureInfo.InvariantCulture));
            case byte[] bytes:
                return Add($"\"{Convert.ToBase64String(bytes)}\"");
            case List<object?> list:
                return Items(list, depth);
            case Dictionary<string, object?> table:
                return Table(table, depth);
            case GoObject other:
                return Value(other.Plain, depth);
            default:
                return GoTypes.Integer(value, out var integer) && Add(integer.ToString(CultureInfo.InvariantCulture));
        }
    }

    private bool Items(List<object?> list, int depth)
    {
        Add("[");
        for (var at = 0; at < list.Count; at++)
        {
            Add(at > 0 ? "," : "");
            Line(depth + 1);
            if (!Value(list[at], depth + 1))
            {
                return false;
            }
        }

        if (list.Count > 0)
        {
            Line(depth);
        }

        return Add("]");
    }

    private bool Table(Dictionary<string, object?> table, int depth)
    {
        Add("{");
        var first = true;
        foreach (var key in Keys(table))
        {
            Add(first ? "" : ",");
            first = false;
            Line(depth + 1);
            Text(key);
            Add(_indent is null ? ":" : ": ");
            if (!Value(table[key], depth + 1))
            {
                return false;
            }
        }

        if (!first)
        {
            Line(depth);
        }

        return Add("}");
    }

    private void Line(int depth)
    {
        if (_indent is null)
        {
            return;
        }

        _budget.Charge(1L + (long)depth * _indent.Length);
        _text.Append('\n').Insert(_text.Length, _indent, depth);
    }

    private bool Add(string text)
    {
        _budget.Charge(text.Length);
        _text.Append(text);
        return true;
    }

    private void Text(string text)
    {
        _budget.Charge(text.Length + 2);
        _text.Append('"');
        var at = 0;
        while (at < text.Length)
        {
            var letter = text[at++];
            switch (letter)
            {
                case '"' or '\\':
                    _text.Append('\\').Append(letter);
                    break;
                case '\b':
                    _text.Append(@"\b");
                    break;
                case '\f':
                    _text.Append(@"\f");
                    break;
                case '\n':
                    _text.Append(@"\n");
                    break;
                case '\r':
                    _text.Append(@"\r");
                    break;
                case '\t':
                    _text.Append(@"\t");
                    break;
                case < ' ' or '\u2028' or '\u2029':
                case '<' or '>' or '&' when !_raw:
                    _text.Append(CultureInfo.InvariantCulture, $"\\u{(int)letter:x4}");
                    break;
                case >= '\uD800' and <= '\uDFFF':
                    if (Rune.TryGetRuneAt(text, at - 1, out var rune))
                    {
                        _text.Append(rune);
                        at++;
                    }
                    else
                    {
                        _text.Append(@"\ufffd");
                    }

                    break;
                default:
                    _text.Append(letter);
                    break;
            }
        }

        _text.Append('"');
    }

    /// <summary>The value of a JSON text, every number a double; false when it is no JSON.</summary>
    public static bool TryRead(string text, HelmBudget budget, out object? value)
    {
        value = null;
        budget.Charge(text.Length);
        var reader = new Utf8JsonReader(GoText.Encode(text), new JsonReaderOptions { MaxDepth = 1000 });
        try
        {
            if (!reader.Read())
            {
                return false;
            }

            value = Read(ref reader, budget);
            return !reader.Read();
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            throw HelmException.Unsupported("JSON text with half a surrogate pair or invalid UTF-8");
        }
    }

    private static object? Read(ref Utf8JsonReader reader, HelmBudget budget)
    {
        HelmBudget.Stack();
        budget.Value();
        switch (reader.TokenType)
        {
            case JsonTokenType.StartArray:
                List<object?> list = [];
                while (reader.Read() && reader.TokenType is not JsonTokenType.EndArray)
                {
                    list.Add(Read(ref reader, budget));
                }

                return list;
            case JsonTokenType.StartObject:
                Dictionary<string, object?> table = new(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType is not JsonTokenType.EndObject)
                {
                    var key = reader.GetString()!;
                    reader.Read();
                    table[key] = Read(ref reader, budget);
                }

                return table;
            case JsonTokenType.String:
                return reader.GetString();
            case JsonTokenType.Number:
                var number = double.Parse(
                    Encoding.ASCII.GetString(
                        reader.ValueSpan.IsEmpty ? reader.ValueSequence.ToArray() : reader.ValueSpan
                    ),
                    CultureInfo.InvariantCulture
                );
                return double.IsFinite(number) ? number : throw new JsonException();
            case JsonTokenType.True or JsonTokenType.False:
                return reader.TokenType is JsonTokenType.True;
            default:
                return null;
        }
    }

    /// <summary>A number in the digits YAML reads from JSON and writes again.</summary>
    public static string Number(object value)
    {
        if (value is not double number)
        {
            GoTypes.Integer(value, out var integer);
            return value is ulong unsigned
                ? unsigned.ToString(CultureInfo.InvariantCulture)
                : integer.ToString(CultureInfo.InvariantCulture);
        }

        return double.IsInteger(number) && Math.Abs(number) < 1e21 && (BigInteger)number is var whole && Fits(whole)
            ? GoFormat.Json(number)
            : GoFormat.Shortest(number);

        static bool Fits(BigInteger whole) => whole >= long.MinValue && whole <= ulong.MaxValue;
    }

    /// <summary>UTF-8 order, which differs from UTF-16's for letters outside the basic plane.</summary>
    internal sealed class Bytes : IComparer<string>
    {
        public static readonly Bytes Order = new();

        public int Compare(string? left, string? right)
        {
            var (one, two) = (left ?? "", right ?? "");
            var at = one.AsSpan().CommonPrefixLength(two);
            if (at == one.Length || at == two.Length)
            {
                return one.Length.CompareTo(two.Length);
            }

            return Weight(one[at]).CompareTo(Weight(two[at]));

            static int Weight(char letter) => char.IsSurrogate(letter) ? letter + 0x10000 : letter;
        }
    }
}
