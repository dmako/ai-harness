using System.Text;
using Harness.Infrastructure.Configuration;
using Tomlyn;
using Tomlyn.Model;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>TOML as the library Helm uses writes it: a table's own keys first, then its tables, each sorted.</summary>
internal sealed class GoToml(HelmBudget budget)
{
    private readonly StringBuilder _text = new();

    public static string Write(object? value, HelmBudget budget)
    {
        if (value is not Dictionary<string, object?> table)
        {
            throw HelmException.Unsupported("toToml of something that is not a map");
        }

        var toml = new GoToml(budget);
        toml.Table(table, []);
        return toml._text.ToString();
    }

    private void Table(Dictionary<string, object?> table, List<string> path)
    {
        HelmBudget.Stack();
        foreach (var (key, value) in Sorted(table))
        {
            List<string> place = [.. path, key];
            switch (value)
            {
                case Dictionary<string, object?> inner:
                    if (place.Count is 1)
                    {
                        Line();
                    }

                    Add($"{Indent(place)}[{Name(place)}]");
                    Line();
                    Table(inner, place);
                    break;
                case List<object?> list when Tables(list):
                    foreach (var item in list.Cast<Dictionary<string, object?>>())
                    {
                        Line();
                        Add($"{Indent(place)}[[{Name(place)}]]");
                        Line();
                        Table(item, place);
                    }

                    break;
                default:
                    Add($"{Indent(place)}{Name(key)} = ");
                    Element(value!);
                    Line();
                    break;
            }
        }
    }

    /// <summary>What is no table comes first; nothing is written for null.</summary>
    private static List<KeyValuePair<string, object?>> Sorted(Dictionary<string, object?> table) =>
        [
            .. table
                .Where(entry => entry.Value is not (null or GoTypedList { Nil: true }))
                .OrderBy(entry =>
                    entry.Value is Dictionary<string, object?> || entry.Value is List<object?> list && Tables(list)
                )
                .ThenBy(entry => entry.Key, GoJson.Bytes.Order),
        ];

    private static bool Tables(List<object?> list)
    {
        if (list.Exists(item => item is null))
        {
            throw HelmException.Unsupported("toToml of a list with a null");
        }

        return list.Count > 0 && list.TrueForAll(item => item is Dictionary<string, object?>);
    }

    private void Element(object value)
    {
        HelmBudget.Stack();
        budget.Step();
        switch (value)
        {
            case string text:
                Quoted(text);
                break;
            case bool flag:
                Add(flag ? "true" : "false");
                break;
            case double number:
                var digits = GoFormat.Shortest(number);
                Add(!double.IsFinite(number) || digits.AsSpan().ContainsAny('e', '.') ? digits : digits + ".0");
                break;
            case byte[]:
                throw HelmException.Unsupported("toToml of bytes");
            case List<object?> list:
                _ = Tables(list);
                Add("[");
                for (var at = 0; at < list.Count; at++)
                {
                    Add(at > 0 ? ", " : "");
                    Element(list[at]!);
                }

                Add("]");
                break;
            case Dictionary<string, object?> table:
                // the library leaves a stray comma where a null is skipped
                if (table.ContainsValue(null))
                {
                    throw HelmException.Unsupported("toToml of an inline table with a null");
                }

                Add("{");
                var first = true;
                foreach (var (key, item) in Sorted(table))
                {
                    Add(first ? "" : ", ");
                    first = false;
                    Add($"{Name(key)} = ");
                    Element(item!);
                }

                Add("}");
                break;
            case GoObject other:
                throw HelmException.Unsupported($"toToml of a {other.TypeName}");
            default:
                Add(GoJson.Number(value));
                break;
        }
    }

    private void Quoted(string text) => Add(Quote(text));

    private static string Quote(string text)
    {
        var quoted = new StringBuilder(text.Length + 2).Append('"');
        foreach (var letter in text)
        {
            quoted.Append(
                letter switch
                {
                    '"' => "\\\"",
                    '\\' => @"\\",
                    '\b' => @"\b",
                    '\t' => @"\t",
                    '\n' => @"\n",
                    '\f' => @"\f",
                    '\r' => @"\r",
                    < ' ' or '\x7F' => $"\\u{(int)letter:x4}",
                    _ => letter.ToString(),
                }
            );
        }

        return quoted.Append('"').ToString();
    }

    private static string Name(string key) =>
        key.Length > 0 && key.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '_' or '-')
            ? key
            : Quote(key);

    private static string Name(List<string> path) => string.Join('.', path.Select(Name));

    private static string Indent(List<string> path) => new(' ', (path.Count - 1) * 2);

    private void Line()
    {
        if (_text.Length > 0)
        {
            Add("\n");
        }
    }

    private void Add(string text)
    {
        budget.Charge(text.Length);
        _text.Append(text);
    }

    public static Dictionary<string, object?> Read(string text, HelmBudget budget)
    {
        budget.Charge(text.Length);
        TomlTable? table;
        try
        {
            table = TomlSerializer.Deserialize(text, ConfigurationTomlContext.Default.TomlTable);
        }
        catch (TomlException)
        {
            throw HelmException.Unsupported("fromToml of text that is not valid TOML");
        }

        return Table(table ?? [], budget);
    }

    private static Dictionary<string, object?> Table(TomlTable table, HelmBudget budget)
    {
        HelmBudget.Stack();
        Dictionary<string, object?> result = new(StringComparer.Ordinal);
        foreach (var (key, value) in table)
        {
            result[key] = Value(value, budget);
        }

        return result;
    }

    private static object? Value(object? value, HelmBudget budget)
    {
        budget.Value();
        return value switch
        {
            TomlTable table => Table(table, budget),
            TomlTableArray tables => new GoTypedList(
                "map[string]interface {}",
                tables.Select(one => Table(one, budget))
            ),
            TomlArray items => items.Select(one => Value(one, budget)).ToList(),
            long number => new GoInt64(number),
            string or bool or double => value,
            _ => throw HelmException.Unsupported("fromToml of a date or time"),
        };
    }
}
