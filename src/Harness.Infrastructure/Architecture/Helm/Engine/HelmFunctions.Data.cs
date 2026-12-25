using System.Globalization;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Sprig's functions on lists, maps and values of any type, and on dates.</summary>
internal static partial class HelmFunctions
{
    private static void AddLists(Dictionary<string, HelmFunction> table)
    {
        table.Add("list", "a*", (frame, given) => New(given, frame));
        table.Add("tuple", "a*", (frame, given) => New(given, frame));
        table.AddMust("append", "aa", (frame, given) => New([.. List("push", given[0]), given[1]], frame));
        table.AddMust("push", "aa", (frame, given) => New([.. List("push", given[0]), given[1]], frame));
        table.AddMust("prepend", "aa", (frame, given) => New([given[1], .. List("prepend", given[0])], frame));
        table.Add(
            "concat",
            "a*",
            (frame, given) =>
                given.Length is 0 || !given.SelectMany(one => List("concat", one)).Any()
                    ? GoTypedList.None()
                    : New(given.SelectMany(one => List("concat", one)), frame)
        );
        table.AddMust("first", "a", (_, given) => List("first", given[0]) is [var first, ..] ? first : null);
        table.AddMust("last", "a", (_, given) => List("last", given[0]) is [.., var last] ? last : null);
        table.AddMust(
            "rest",
            "a",
            (frame, given) =>
                List("rest", given[0]) is { Count: > 0 } list ? New(list.Skip(1), frame) : GoTypedList.None()
        );
        table.AddMust(
            "initial",
            "a",
            (frame, given) =>
                List("initial", given[0]) is { Count: > 0 } list ? New(list.SkipLast(1), frame) : GoTypedList.None()
        );
        table.AddMust("reverse", "a", (frame, given) => New(Enumerable.Reverse(List("reverse", given[0])), frame));
        table.AddMust(
            "compact",
            "a",
            (frame, given) => New(List("compact", given[0]).Where(item => !GoTypes.Empty(item)), frame)
        );
        table.AddMust("uniq", "a", (frame, given) => Unique(List("uniq", given[0]), frame));
        table.AddMust(
            "without",
            "aa*",
            (frame, given) => New(List("without", given[0]).Where(item => !Holds(given.Skip(1), item, frame)), frame)
        );
        table.AddMust(
            "has",
            "aa",
            (frame, given) => given[1] is not null && Holds(List("has", given[1]), given[0], frame)
        );
        table.AddMust("slice", "aa*", (frame, given) => Slice(given, frame));
        table.AddMust("chunk", "ia", (frame, given) => Chunks(given.Int(0), List("chunk", given[1]), frame));
        table.Add("sortAlpha", "a", (frame, given) => Sorted(given[0], frame));
    }

    private static List<object?> New(IEnumerable<object?> items, TemplateRun.Frame frame)
    {
        List<object?> list = [];
        foreach (var item in items)
        {
            frame.Budget.Value();
            list.Add(item);
        }

        return list;
    }

    private static List<object?> List(string name, object? value) =>
        GoTypes.Items(value)
        ?? throw Bad(
            value is null
                ? "runtime error: invalid memory address or nil pointer dereference"
                : $"Cannot {name} on type {GoTypes.Kind(value)}"
        );

    private static bool Holds(IEnumerable<object?> items, object? needle, TemplateRun.Frame frame) =>
        items.Any(item => GoTypes.Same(item, needle, frame.Budget));

    private static List<object?> Unique(List<object?> items, TemplateRun.Frame frame)
    {
        List<object?> kept = [];
        HashSet<string> texts = new(StringComparer.Ordinal);
        foreach (var item in items)
        {
            // text is by far the most common, and need not be compared with all that came before
            if (item is string text ? texts.Add(text) : !Holds(kept, item, frame))
            {
                frame.Budget.Value();
                kept.Add(item);
            }
        }

        return kept;
    }

    private static List<object?>? Slice(object?[] given, TemplateRun.Frame frame)
    {
        var list = List("slice", given[0]);
        if (list.Count is 0)
        {
            return null;
        }

        var start = given.Length > 1 ? Whole64(given[1]) : 0;
        var end = given.Length > 2 ? Whole64(given[2]) : list.Count;
        if (end > list.Count && start >= 0 && start <= end)
        {
            // Go allows it as far as the memory behind the list reaches, which only Go knows
            throw HelmException.Unknown("slice goes beyond the end of the list");
        }

        if (start < 0 || end < start)
        {
            throw Bad("reflect.Value.Slice: slice index out of bounds");
        }

        var part = New(list.Skip((int)start).Take((int)(end - start)), frame);
        return list is GoTypedList typed ? new GoTypedList(typed.Element, part) : part;
    }

    private static GoTypedList Chunks(long size, List<object?> list, TemplateRun.Frame frame)
    {
        if (size < 1)
        {
            throw HelmException.Unsupported("chunk with a size below one");
        }

        return new(
            "[]interface {}",
            New(list.Chunk((int)Math.Min(size, int.MaxValue)).Select(part => (object?)New(part, frame)), frame)
        );
    }

    private static GoTypedList Sorted(object? value, TemplateRun.Frame frame)
    {
        var texts = Strings(value, frame.Budget);
        frame.Budget.Values(texts.Count);
        return GoTypedList.Strings(texts.Cast<string>().Order(GoJson.Bytes.Order));
    }

    private static void AddMaps(Dictionary<string, HelmFunction> table)
    {
        table.Add("dict", "a*", (frame, given) => NewMap(given, frame));
        table.Add("get", "ms", (_, given) => given.Map(0).TryGetValue(given.Str(1), out var value) ? value : "");
        table.Add("set", "msa", (frame, given) => Set(given.Map(0), given.Str(1), given[2], frame));
        table.Add("unset", "ms", (_, given) => Unset(given.Map(0), given.Str(1)));
        table.Add("hasKey", "ms", (_, given) => given.Map(0).ContainsKey(given.Str(1)));
        table.Add(
            "pluck",
            "sm*",
            (frame, given) =>
                New(
                    given
                        .Skip(1)
                        .Cast<Dictionary<string, object?>>()
                        .Where(one => one.ContainsKey(given.Str(0)))
                        .Select(one => one[given.Str(0)]),
                    frame
                )
        );
        table.Add(
            "keys",
            "m*",
            (_, given) => GoTypedList.Strings(given.Cast<Dictionary<string, object?>>().SelectMany(GoJson.Keys))
        );
        table.Add(
            "values",
            "m",
            (frame, given) => New(GoJson.Keys(given.Map(0)).Select(key => given.Map(0)[key]), frame)
        );
        table.Add("pick", "ms*", (frame, given) => Chosen(given, frame, picks: true));
        table.Add("omit", "ms*", (frame, given) => Chosen(given, frame, picks: false));
        table.AddMust("merge", "mm*", (frame, given) => Merged(given, frame, overwrite: false));
        table.AddMust("mergeOverwrite", "mm*", (frame, given) => Merged(given, frame, overwrite: true));
        table.AddMust(
            "deepCopy",
            "a",
            (frame, given) =>
                Copy(given[0] ?? throw Bad("reflect: call of reflect.Value.Type on zero Value"), frame.Budget)
        );
        table.Add("dig", "a*", (_, given) => Dig(given));
    }

    private static Dictionary<string, object?> NewMap(object?[] given, TemplateRun.Frame frame)
    {
        Dictionary<string, object?> table = new(StringComparer.Ordinal);
        for (var at = 0; at < given.Length; at += 2)
        {
            frame.Budget.Value();
            table[GoFormat.Text(given[at], frame.Budget)] = at + 1 < given.Length ? given[at + 1] : "";
        }

        return table;
    }

    private static Dictionary<string, object?> Set(
        Dictionary<string, object?> table,
        string key,
        object? value,
        TemplateRun.Frame frame
    )
    {
        if (ReferenceEquals(table, NoMap))
        {
            throw Bad("assignment to entry in nil map");
        }

        frame.Budget.Value();
        table[key] = value;
        return table;
    }

    private static Dictionary<string, object?> Unset(Dictionary<string, object?> table, string key)
    {
        table.Remove(key);
        return table;
    }

    private static Dictionary<string, object?> Chosen(object?[] given, TemplateRun.Frame frame, bool picks)
    {
        var names = given.Skip(1).Cast<string>().ToHashSet(StringComparer.Ordinal);
        Dictionary<string, object?> chosen = new(StringComparer.Ordinal);
        foreach (var (key, value) in given.Map(0))
        {
            frame.Budget.Value();
            if (names.Contains(key) == picks)
            {
                chosen[key] = value;
            }
        }

        return chosen;
    }

    private static Dictionary<string, object?> Merged(object?[] given, TemplateRun.Frame frame, bool overwrite)
    {
        var target = given.Map(0);
        target = ReferenceEquals(target, NoMap) ? new(StringComparer.Ordinal) : target;
        foreach (var source in given.Skip(1).Cast<Dictionary<string, object?>>())
        {
            Merge(target, source, overwrite, frame.Budget);
        }

        return target;
    }

    /// <summary>
    /// dario.cat/mergo: without overwriting, only what is missing or empty in the target is filled, so a false or a
    /// zero there gives way.
    /// </summary>
    private static void Merge(
        Dictionary<string, object?> target,
        Dictionary<string, object?> source,
        bool overwrite,
        HelmBudget budget
    )
    {
        HelmBudget.Stack();
        if (ReferenceEquals(target, source))
        {
            return;
        }

        foreach (var (key, value) in source)
        {
            budget.Value();
            var present = target.GetValueOrDefault(key);
            if (value is null)
            {
                if (overwrite)
                {
                    target[key] = null;
                }

                continue;
            }

            if (value is Dictionary<string, object?> inner && present is Dictionary<string, object?> under)
            {
                Merge(under, inner, overwrite, budget);
                if (under.Count > 0)
                {
                    continue;
                }
            }

            if (overwrite || GoTypes.Empty(present))
            {
                target[key] = value;
            }
        }
    }

    private static object? Copy(object? value, HelmBudget budget)
    {
        HelmBudget.Stack();
        budget.Value();
        switch (value)
        {
            case GoStringMap texts:
                return new GoStringMap(texts);
            case Dictionary<string, object?> table:
                Dictionary<string, object?> copy = new(StringComparer.Ordinal);
                foreach (var (key, item) in table)
                {
                    copy[key] = Copy(item, budget);
                }

                return copy;
            case GoTypedList { Nil: true }:
                return value;
            case GoTypedList typed:
                return new GoTypedList(typed.Element, typed.Select(item => Copy(item, budget)).ToList());
            case List<object?> list:
                return list.Select(item => Copy(item, budget)).ToList();
            case GoObject other:
                // Helm copies only the public fields of a version or a time, which leaves zeros
                throw HelmException.Unsupported($"deepCopy of a {other.TypeName}");
            default:
                return value;
        }
    }

    private static object? Dig(object?[] given)
    {
        if (given.Length < 3)
        {
            throw Bad("dig needs at least three arguments");
        }

        var value = given[^1];
        foreach (var step in given[..^2])
        {
            if (value is not Dictionary<string, object?> table || table is GoStringMap)
            {
                throw Bad(
                    $"interface conversion: interface {{}} is {GoTypes.Name(value, "nil")}, not map[string]interface {{}}"
                );
            }

            if (
                !table.TryGetValue(
                    step as string ?? throw Bad("interface conversion: a key of dig is not a string"),
                    out value
                )
            )
            {
                return given[^2];
            }
        }

        return value;
    }

    private static void AddValues(Dictionary<string, HelmFunction> table)
    {
        table.Add("default", "aa*", (_, given) => given.Length < 2 || GoTypes.Empty(given[1]) ? given[0] : given[1]);
        table.Add("empty", "a", (_, given) => GoTypes.Empty(given[0]));
        table.Add("coalesce", "a*", (_, given) => given.FirstOrDefault(one => !GoTypes.Empty(one)));
        table.Add("all", "a*", (_, given) => Array.TrueForAll(given, one => !GoTypes.Empty(one)));
        table.Add("any", "a*", (_, given) => Array.Exists(given, one => !GoTypes.Empty(one)));
        table.Add("ternary", "aab", (_, given) => given[2] is true ? given[0] : given[1]);
        table.Add("typeOf", "a", (frame, given) => TypeOf(given[0], frame));
        table.Add("typeIs", "sa", (frame, given) => TypeOf(given[1], frame).Equals(given[0]));
        table.Add(
            "typeIsLike",
            "sa",
            (frame, given) =>
                TypeOf(given[1], frame).Equals(given[0])
                || TypeOf(given[1], frame).Equals("*" + given[0], StringComparison.Ordinal)
        );
        table.Add("kindOf", "a", (_, given) => GoTypes.Kind(given[0]));
        table.Add("kindIs", "sa", (_, given) => GoTypes.Kind(given[1]).Equals(given[0]));
        table.Add("deepEqual", "aa", (frame, given) => GoTypes.Same(given[0], given[1], frame.Budget));
        table.Add(
            "semver",
            "s",
            (_, given) => GoSemver.Parse(given.Str(0)) ?? throw HelmException.Unknown("the text is no semantic version")
        );
        table.Add("semverCompare", "ss", (_, given) => InRange(given.Str(0), given.Str(1)));
    }

    private static string TypeOf(object? value, TemplateRun.Frame frame) =>
        value is Dictionary<string, object?> table && frame.Run.ValueTables.Contains(table)
            ? "chartutil.Values"
            : GoTypes.Name(value);

    private static bool InRange(string range, string version)
    {
        var parsed = HelmVersionRange.Parse(range) ?? throw HelmException.Unknown("the version range cannot be read");
        return HelmVersionRange.ReadVersion(version) is { } one
            ? parsed.Contains(one)
            : throw HelmException.Unknown("the text is no semantic version");
    }

    private static void AddDates(Dictionary<string, HelmFunction> table)
    {
        table.Add("now", "", (frame, _) => Now("now", frame));
        table.Add(
            "ago",
            "a",
            (frame, given) => GoDates.Duration((Now("ago", frame).Moment - Moment(given[0], "ago", frame)).Ticks * 100)
        );
        table.Add("date", "sa", (frame, given) => GoDates.Format(Moment(given[1], "date", frame), given.Str(0)));
        table.Add("htmlDate", "a", (frame, given) => GoDates.Format(Moment(given[0], "htmlDate", frame), "2006-01-02"));
        table.Add(
            "htmlDateInZone",
            "as",
            (frame, given) =>
                Zoned(given.Str(1), GoDates.Format(Moment(given[0], "htmlDateInZone", frame), "2006-01-02"))
        );
        foreach (var name in new[] { "dateInZone", "date_in_zone" })
        {
            table.Add(
                name,
                "sas",
                (frame, given) => Zoned(given.Str(2), GoDates.Format(Moment(given[1], name, frame), given.Str(0)))
            );
        }

        foreach (var name in new[] { "dateModify", "date_modify", "mustDateModify", "must_date_modify" })
        {
            table.Add(
                name,
                "st",
                (_, given) =>
                    Shifted((GoTime)given[1]!, given.Str(0), name.StartsWith("must", StringComparison.Ordinal))
            );
        }

        table.Add(
            "toDate",
            "ss",
            (_, given) => new GoTime(GoDates.Parse(given.Str(0), given.Str(1)) ?? DateTime.MinValue)
        );
        table.Add(
            "mustToDate",
            "ss",
            (_, given) =>
                new GoTime(
                    GoDates.Parse(given.Str(0), given.Str(1))
                        ?? throw HelmException.Unknown("the text does not fit the layout of the date")
                )
        );
        table.Add(
            "unixEpoch",
            "t",
            (_, given) => GoTime.Seconds(((GoTime)given[0]!).Moment).ToString(CultureInfo.InvariantCulture)
        );
        table.Add("duration", "a", (_, given) => GoDates.Duration(Seconds(given[0])));
        table.Add("durationRound", "a", (frame, given) => GoDates.Round(Rounded(given[0], frame)));
    }

    private static GoTime Now(string name, TemplateRun.Frame frame)
    {
        frame.Run.Placeholders.Add(name);
        return new(GoTime.Placeholder);
    }

    /// <summary>A time, or seconds since 1970; anything else, even a date as text, is the present for Sprig.</summary>
    private static DateTime Moment(object? value, string name, TemplateRun.Frame frame)
    {
        switch (value)
        {
            case GoTime time:
                return time.Moment;
            case long or GoInt64:
                GoTypes.Integer(value, out var seconds);
                return seconds is > -62_135_596_800 and < 253_402_300_800
                    ? DateTime.UnixEpoch.AddSeconds(seconds)
                    : throw HelmException.Unsupported("a date outside the years 1 to 9999");
            default:
                return Now(name, frame).Moment;
        }
    }

    private static string Zoned(string zone, string text) =>
        zone is "UTC" or "" or "Local" ? text : throw HelmException.Unsupported("a time zone other than UTC");

    private static GoTime Shifted(GoTime time, string text, bool must)
    {
        if (GoDates.Duration(text) is not { } nanoseconds)
        {
            return must ? throw HelmException.Unknown("the text is no duration") : time;
        }

        try
        {
            return new(time.Moment.AddTicks(nanoseconds / 100));
        }
        catch (ArgumentOutOfRangeException)
        {
            throw HelmException.Unsupported("a date outside the years 1 to 9999");
        }
    }

    /// <summary>duration takes text and int64; for an int, as a number in a template is one, Sprig gives 0s.</summary>
    private static long Seconds(object? value)
    {
        var seconds = value switch
        {
            string text => Decimal10(text),
            GoInt64 wide => wide.Value,
            _ => 0,
        };
        return unchecked(seconds * 1_000_000_000);
    }

    private static long Rounded(object? value, TemplateRun.Frame frame) =>
        value switch
        {
            string text => GoDates.Duration(text) ?? 0,
            GoInt64 wide => wide.Value,
            GoTime time => (Now("durationRound", frame).Moment - time.Moment).Ticks * 100,
            _ => 0,
        };
}
