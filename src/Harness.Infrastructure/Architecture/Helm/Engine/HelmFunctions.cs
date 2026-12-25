using System.Collections.Frozen;
using System.Globalization;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>A function of a template.</summary>
/// <param name="Kinds">
/// Its parameters: a any, s string, i int, b bool, f float64, m map, t time; a last one marked * may repeat.
/// </param>
internal sealed record HelmFunction(string Kinds, Func<TemplateRun.Frame, object?[], object?> Body)
{
    public bool Variadic { get; } = Kinds is [.., '*'];

    /// <summary>The parameters that must be given.</summary>
    public int Fixed { get; } = Kinds is [.., '*'] ? Kinds.Length - 2 : Kinds.Length;

    public char Kind(int at) => at < Fixed ? Kinds[at] : Kinds[^2];
}

/// <summary>
/// The functions Helm gives a template: Go's own, Sprig's and Helm's. Whatever is not implemented says so by name when
/// it is called; nothing here reads a file, a variable of the environment, the clock or the network.
/// </summary>
internal static partial class HelmFunctions
{
    /// <summary>A map that was never made, as Go passes nil: it can be read, not written.</summary>
    public static readonly Dictionary<string, object?> NoMap = new(StringComparer.Ordinal);

    /// <summary>Functions Helm has and harness does not evaluate.</summary>
    public static readonly FrozenSet<string> Unsupported = new[]
    {
        "call",
        "derivePassword",
        "buildCustomCert",
        "encryptAES",
        "decryptAES",
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenDictionary<string, HelmFunction> Table = Build();

    public static bool IsKnown(string name) =>
        name is "and" or "or" || Table.ContainsKey(name) || Unsupported.Contains(name);

    /// <summary>All names, for the tests and the documentation.</summary>
    public static IEnumerable<string> Names() => Table.Keys.Concat(Unsupported).Append("and").Append("or");

    public static HelmFunction Find(string name) =>
        Table.TryGetValue(name, out var function) ? function : throw HelmException.Unsupported($"the function {name}");

    public static string KindName(char kind) =>
        kind switch
        {
            's' => "string",
            'i' => "int",
            'b' => "bool",
            'f' => "float64",
            'm' => "map[string]interface {}",
            't' => "time.Time",
            _ => "interface {}",
        };

    private static FrozenDictionary<string, HelmFunction> Build()
    {
        Dictionary<string, HelmFunction> table = new(StringComparer.Ordinal);
        AddTemplate(table);
        AddHelm(table);
        AddText(table);
        AddNumbers(table);
        AddLists(table);
        AddMaps(table);
        AddValues(table);
        AddDates(table);
        AddRandom(table);
        return table.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void Add(
        this Dictionary<string, HelmFunction> table,
        string name,
        string kinds,
        Func<TemplateRun.Frame, object?[], object?> body
    ) => table.Add(name, new(kinds, body));

    /// <summary>A function with another of the same name after must, which differs only in how it reports errors.</summary>
    private static void AddMust(
        this Dictionary<string, HelmFunction> table,
        string name,
        string kinds,
        Func<TemplateRun.Frame, object?[], object?> body
    )
    {
        table.Add(name, kinds, body);
        table.Add($"must{char.ToUpperInvariant(name[0])}{name[1..]}", kinds, body);
    }

    private static string Str(this object?[] arguments, int at) => (string)arguments[at]!;

    private static long Int(this object?[] arguments, int at) => (long)arguments[at]!;

    private static Dictionary<string, object?> Map(this object?[] arguments, int at) =>
        (Dictionary<string, object?>)arguments[at]!;

    private static HelmException Bad(string what) => HelmException.Chart(what);

    /// <summary>What text/template itself has.</summary>
    private static void AddTemplate(Dictionary<string, HelmFunction> table)
    {
        table.Add("not", "a", (_, given) => GoTypes.Empty(given[0]));
        table.Add(
            "eq",
            "aa*",
            (_, given) =>
                given.Length > 1
                    ? given.Skip(1).Any(one => Equal(given[0], one))
                    : throw Bad("missing argument for comparison")
        );
        table.Add("ne", "aa", (_, given) => !Equal(given[0], given[1]));
        table.Add("lt", "aa", (_, given) => Less(given[0], given[1]));
        table.Add("le", "aa", (_, given) => Less(given[0], given[1]) || Equal(given[0], given[1]));
        table.Add("gt", "aa", (_, given) => !Less(given[0], given[1]) && !Equal(given[0], given[1]));
        table.Add("ge", "aa", (_, given) => !Less(given[0], given[1]));
        table.Add("len", "a", (_, given) => Length(given[0]));
        table.Add(
            "index",
            "aa*",
            (_, given) =>
                given[0] is null ? throw Bad("index of untyped nil") : given.Skip(1).Aggregate(given[0], Index)
        );
        table.Add("print", "a*", (frame, given) => GoFormat.Print(given, frame.Budget));
        table.Add("println", "a*", (frame, given) => GoFormat.PrintLine(given, frame.Budget));
        table.Add("printf", "sa*", (frame, given) => GoFormat.Printf(given.Str(0), given[1..], frame.Budget));
        table.Add("html", "a*", (frame, given) => Html(Shown(given, frame.Budget), frame.Budget));
        table.Add("js", "a*", (frame, given) => Script(Shown(given, frame.Budget), frame.Budget));
        table.Add("urlquery", "a*", (frame, given) => Query(Shown(given, frame.Budget), frame.Budget));
    }

    /// <summary>The text html, js and urlquery work on.</summary>
    private static string Shown(object?[] given, HelmBudget budget) =>
        given is [string text] ? text : GoFormat.Print([.. given.Select(one => one ?? "<no value>")], budget);

    private static object? Index(object? item, object? index)
    {
        if (item is null)
        {
            throw Bad("index of nil pointer");
        }

        if (item is HelmFiles files)
        {
            return index is string file
                ? files.Entries.FirstOrDefault(entry => entry.Key.Equals(file, StringComparison.Ordinal)).Value ?? []
                : throw Bad("value has another type than the keys of the map");
        }

        if (item is Dictionary<string, object?> table)
        {
            var key = index as string ?? throw Bad($"value has type {GoTypes.Name(index)}; should be string");
            return table.GetValueOrDefault(key, table is GoStringMap ? "" : null);
        }

        var text = item as string;
        var list = GoTypes.Items(item);
        if (text is null && list is null)
        {
            throw Bad($"can't index item of type {GoTypes.Name(item)}");
        }

        if (!GoTypes.Integer(index, out var at))
        {
            throw Bad(
                index is null
                    ? "cannot index slice/array with nil"
                    : $"cannot index slice/array with type {GoTypes.Name(index)}"
            );
        }

        var count = text is null ? list!.Count : GoText.Length(text);
        if (at < 0 || at >= count)
        {
            throw Bad(string.Create(CultureInfo.InvariantCulture, $"index out of range: {at}"));
        }

        return text is null ? list![(int)at] : GoText.Encode(text)[at];
    }

    private static long Length(object? value) =>
        value switch
        {
            string text => GoText.Length(text),
            byte[] bytes => bytes.Length,
            List<object?> list => list.Count,
            Dictionary<string, object?> table => table.Count,
            HelmFiles files => files.Count,
            null => throw Bad("len of nil pointer"),
            _ => throw Bad($"len of type {GoTypes.Name(value)}"),
        };

    private enum Basic
    {
        None,
        Bool,
        Integer,
        Unsigned,
        Float,
        Text,
    }

    private static Basic Of(object? value) =>
        value switch
        {
            bool => Basic.Bool,
            long or GoInt64 => Basic.Integer,
            ulong or byte => Basic.Unsigned,
            double => Basic.Float,
            string => Basic.Text,
            _ => Basic.None,
        };

    private static Int128 Whole(object? value)
    {
        if (value is ulong unsigned)
        {
            return unsigned;
        }

        GoTypes.Integer(value, out var number);
        return number;
    }

    private static HelmException Incompatible(object? left, object? right) =>
        Bad($"incompatible types for comparison: {GoTypes.Name(left)} and {GoTypes.Name(right)}");

    private static bool Equal(object? left, object? right)
    {
        var (one, two) = (Of(left), Of(right));
        if (one is Basic.Integer or Basic.Unsigned && two is Basic.Integer or Basic.Unsigned)
        {
            return Whole(left) == Whole(right);
        }

        if (one != two)
        {
            return left is null || right is null ? false : throw Incompatible(left, right);
        }

        if (one is not Basic.None)
        {
            return left is double number ? number.Equals(right) || (number is 0 && right is 0.0) : left!.Equals(right);
        }

        if (left is not null && right is not null && GoTypes.Kind(left) != GoTypes.Kind(right))
        {
            throw Bad("non-comparable types");
        }

        if (GoTypes.Nil(left) || GoTypes.Nil(right))
        {
            return GoTypes.Nil(left) == GoTypes.Nil(right);
        }

        if (left is not GoObject { Kind: "ptr" or "struct" })
        {
            throw Bad($"non-comparable type {GoTypes.Name(right)}");
        }

        return left is GoObject { Kind: "ptr" }
            ? ReferenceEquals(left, right)
            : throw HelmException.Unsupported($"comparing a {GoTypes.Name(left)}");
    }

    private static bool Less(object? left, object? right)
    {
        var (one, two) = (Of(left), Of(right));
        if (one is Basic.None || two is Basic.None)
        {
            throw Bad("invalid type for comparison");
        }

        if (one is Basic.Integer or Basic.Unsigned && two is Basic.Integer or Basic.Unsigned)
        {
            return Whole(left) < Whole(right);
        }

        if (one != two)
        {
            throw Incompatible(left, right);
        }

        return left switch
        {
            double number => number < (double)right!,
            string text => GoJson.Bytes.Order.Compare(text, (string)right!) < 0,
            _ => throw Bad("invalid type for comparison"),
        };
    }

    /// <summary>What Helm adds.</summary>
    private static void AddHelm(Dictionary<string, HelmFunction> table)
    {
        table.Add("include", "sa", (frame, given) => frame.Run.Include(frame, given.Str(0), given[1]));
        table.Add("tpl", "sa", (frame, given) => frame.Run.Render(frame, given.Str(0), given[1]));
        table.Add("required", "sa", (_, given) => given[1] is null or "" ? throw Bad(given.Str(0)) : given[1]);
        table.Add("fail", "s", (_, given) => throw Bad(given.Str(0)));
        table.Add("lookup", "ssss", (_, _) => new Dictionary<string, object?>(StringComparer.Ordinal));
        table.Add("getHostByName", "s", (_, _) => "");
        table.Add("toYaml", "a", (frame, given) => GoYaml.Write(given[0], frame.Budget) ?? "");
        table.Add("toYamlPretty", "a", (frame, given) => GoYaml.Write(given[0], frame.Budget, pretty: true) ?? "");
        table.Add("toToml", "a", (frame, given) => GoToml.Write(given[0], frame.Budget));
        table.Add("toJson", "a", (frame, given) => GoJson.Write(given[0], frame.Budget) ?? "");
        table.Add("mustToJson", "a", (frame, given) => GoJson.Write(given[0], frame.Budget) ?? throw NoJson());
        table.AddMust(
            "toRawJson",
            "a",
            (frame, given) => GoJson.Write(given[0], frame.Budget, raw: true) ?? throw NoJson()
        );
        table.Add("toPrettyJson", "a", (frame, given) => GoJson.Write(given[0], frame.Budget, indent: "  ") ?? "");
        table.Add(
            "mustToPrettyJson",
            "a",
            (frame, given) => GoJson.Write(given[0], frame.Budget, indent: "  ") ?? throw NoJson()
        );
        table.Add("fromJson", "s", (frame, given) => Parsed<Dictionary<string, object?>>(ReadJson(frame, given)));
        table.Add("fromJsonArray", "s", (frame, given) => Parsed<List<object?>>(ReadJson(frame, given)));
        table.Add("mustFromJson", "s", (frame, given) => ReadJson(frame, given));
        table.Add("fromYaml", "s", (frame, given) => Parsed<Dictionary<string, object?>>(ReadYaml(frame, given)));
        table.Add("fromYamlArray", "s", (frame, given) => Parsed<List<object?>>(ReadYaml(frame, given)));
        table.Add("fromToml", "s", (frame, given) => GoToml.Read(given.Str(0), frame.Budget));
    }

    private static HelmException NoJson() => Bad("json: unsupported value");

    private static object? ReadJson(TemplateRun.Frame frame, object?[] given) =>
        GoJson.TryRead(given.Str(0), frame.Budget, out var value)
            ? value
            : throw HelmException.Unsupported("reading text that is not valid JSON");

    /// <summary>Helm answers invalid text with a table holding its parser's message, which harness cannot match.</summary>
    private static object? ReadYaml(TemplateRun.Frame frame, object?[] given)
    {
        frame.Budget.Charge(given.Str(0).Length);
        try
        {
            return HelmYamlReader.Read(given.Str(0), frame.Budget);
        }
        catch (HelmException error) when (error.Unfinished)
        {
            return new GoMessage();
        }
        catch (HelmException error) when (error.Kind is not HelmFailureKinds.Limit)
        {
            throw HelmException.Unsupported("reading text that is not valid YAML");
        }
    }

    /// <summary>What Helm gives for text that holds something else: a map or a list with its parser's message.</summary>
    private static object? Parsed<T>(object? value)
        where T : class =>
        value switch
        {
            T => value,
            null when typeof(T) == typeof(List<object?>) => GoTypedList.None(),
            null => new Dictionary<string, object?>(StringComparer.Ordinal),
            _ when typeof(T) == typeof(List<object?>) => new List<object?> { new GoMessage() },
            _ => new Dictionary<string, object?>(StringComparer.Ordinal) { ["Error"] = new GoMessage() },
        };
}
