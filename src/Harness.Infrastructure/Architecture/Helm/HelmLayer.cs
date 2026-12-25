using System.Globalization;
using System.Text;
using Harness.Infrastructure.Architecture.Kubernetes;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Values put over a chart's own that are no value file of the repository alone: what an application of Argo CD gives. It
/// can hold secrets and is printed nowhere.
/// </summary>
internal sealed record HelmLayer
{
    /// <summary>A value file, relative to the repository.</summary>
    public string? File { get; init; }

    /// <summary>A value file in the chart itself.</summary>
    public string? Inside { get; init; }

    /// <summary>Whether the file may be missing.</summary>
    public bool Optional { get; init; }

    public Table? Values { get; init; }

    /// <summary>YAML text with values.</summary>
    public string? Text { get; init; }

    public IReadOnlyList<HelmParameter> Parameters { get; init; } = [];

    public override string ToString() => $"HelmLayer {{ {File ?? Inside ?? "inline"} }}";
}

/// <summary>One value set by its path, as <c>helm --set</c> and <c>--set-string</c> do.</summary>
/// <param name="Literal">Whether the value stays a text, whatever it looks like.</param>
internal sealed record HelmParameter(string Name, string Value, bool Literal)
{
    /// <summary>As Helm: a larger index would only take memory.</summary>
    private const int MostIndex = 65536;

    public override string ToString() => $"HelmParameter {{ {Name} }}";

    /// <summary>Sets the value in a table that belongs to the caller.</summary>
    public void Apply(Table values, HelmBudget budget)
    {
        var steps = Steps();
        object? here = values;
        for (var at = 0; at < steps.Count; at++)
        {
            budget.Value();
            var last = at == steps.Count - 1;
            object? next = last ? Read() : null;
            switch (here, steps[at])
            {
                case (Table table, string key):
                    next ??= last ? null : Fitting(table.GetValueOrDefault(key), steps[at + 1]);
                    table[key] = next;
                    break;
                case (List<object?> list, int index):
                    budget.Values(Math.Max(0, index + 1 - list.Count));
                    while (list.Count <= index)
                    {
                        list.Add(null);
                    }

                    next ??= last ? null : Fitting(list[index], steps[at + 1]);
                    list[index] = next;
                    break;
            }

            here = next;
        }
    }

    /// <summary>What is there when the next step can go into it, else a new table or list.</summary>
    private static object Fitting(object? present, object next) =>
        (present, next) switch
        {
            (Table, string) or (List<object?>, int) => present,
            (_, int) => new List<object?>(),
            _ => new Table(StringComparer.Ordinal),
        };

    /// <summary>The path's parts: a text for a key, a number for a place in a list; a backslash takes a sign as it is.</summary>
    private List<object> Steps()
    {
        List<object> steps = [];
        var key = new StringBuilder();
        var open = true;
        var at = -1;
        while (++at < Name.Length)
        {
            switch (Name[at])
            {
                case '\\' when at + 1 < Name.Length:
                    at++;
                    key.Append(Name[at]);
                    break;
                case '.':
                    Close();
                    open = true;
                    break;
                case '[':
                    Close();
                    open = false;
                    var length = Name.AsSpan(at).IndexOf(']');
                    if (
                        length < 0
                        || !int.TryParse(
                            Name.AsSpan(at + 1, length - 1),
                            NumberStyles.None,
                            CultureInfo.InvariantCulture,
                            out var index
                        )
                        || index > MostIndex
                    )
                    {
                        throw Unreadable();
                    }

                    steps.Add(index);
                    at += length;
                    break;
                default:
                    key.Append(Name[at]);
                    break;
            }
        }

        Close();
        return steps is [string, ..] ? steps : throw Unreadable();

        void Close()
        {
            if (key.Length > 0)
            {
                steps.Add(key.ToString());
                key.Clear();
            }
            else if (open)
            {
                throw Unreadable();
            }
        }
    }

    private static HelmException Unreadable() =>
        HelmException.Unknown("a parameter of the application has a name that harness cannot read");

    private object? Read()
    {
        if (Value is ['{', .. var inner, '}'])
        {
            return inner.Length is 0 ? new List<object?>() : inner.Split(',').Select(one => Typed(one.Trim())).ToList();
        }

        return Typed(Value);
    }

    private object? Typed(string text)
    {
        if (Literal)
        {
            return text;
        }

        return text switch
        {
            "true" => true,
            "false" => false,
            "null" => null,
            "0" => 0d,
            // a number with a zero in front is a text, and so is one with a fraction
            [not '0', ..]
                when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) =>
                (double)number,
            _ => text,
        };
    }
}
