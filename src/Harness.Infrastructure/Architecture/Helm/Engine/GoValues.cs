using System.Globalization;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>
/// The values of a template, as Go holds them: null, string, bool, long (Go's int), <see cref="GoInt64"/>, ulong
/// (uint64), byte, double, <see cref="List{T}"/>, <see cref="Dictionary{TKey,TValue}"/>, byte[] and
/// <see cref="GoObject"/>. Which of the integer types a value has decides what it may be compared with or passed to.
/// </summary>
internal readonly record struct GoInt64(long Value);

/// <summary>A slice whose elements have one type, such as []string; it prints and compares as any other.</summary>
internal class GoTypedList(string element, IEnumerable<object?> items) : List<object?>(items)
{
    public string Element { get; } = element;

    /// <summary>A slice that was never made: it prints as an empty one, but is null in JSON and YAML.</summary>
    public bool Nil { get; init; }

    public static GoTypedList Strings(IEnumerable<string> items) => new("string", items);

    public static GoTypedList None(string element = "interface {}") => new(element, []) { Nil = true };
}

/// <summary>A map[string]string: a missing key is "", and it is not accepted where any map is asked for.</summary>
internal sealed class GoStringMap(IEnumerable<KeyValuePair<string, object?>> entries)
    : Dictionary<string, object?>(entries, StringComparer.Ordinal);

/// <summary>The fields of a struct on their way to JSON, which keeps their order.</summary>
internal sealed class GoFields(IEnumerable<KeyValuePair<string, object?>> fields)
    : Dictionary<string, object?>(fields, StringComparer.Ordinal);

/// <summary>A value with fields and methods, not a map.</summary>
internal abstract class GoObject
{
    public abstract string TypeName { get; }

    public virtual string Kind => "struct";

    /// <summary>What Go prints for it, or null for one harness does not print.</summary>
    public virtual string? Text => null;

    /// <summary>A field, or a method called with these arguments; false when there is none of that name.</summary>
    public abstract bool Member(TemplateRun run, string name, object?[] arguments, out object? value);

    /// <summary>
    /// What deepCopy makes of it: the same object, as a template can change none. One that Go holds by a pointer needs
    /// another, since eq compares the pointers.
    /// </summary>
    public virtual GoObject Copied => this;

    /// <summary>What JSON and YAML make of it.</summary>
    public virtual object? Plain => throw HelmException.Unsupported($"converting a {TypeName}");

    protected static void Expect(string name, object?[] arguments, int count)
    {
        if (arguments.Length != count)
        {
            throw HelmException.Chart(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"wrong number of args for {name}: want {count} got {arguments.Length}"
                )
            );
        }
    }

    protected static string Name(string method, object?[] arguments)
    {
        Expect(method, arguments, 1);
        return arguments[0] as string
            ?? throw HelmException.Chart(
                $"wrong type for value; expected string; got {GoTypes.Name(arguments[0], "interface {}")}"
            );
    }
}

/// <summary>
/// The message of one of Helm's parsers. A chart asks whether there is one, which harness can answer; what it says it
/// cannot, so nothing else is done with it.
/// </summary>
internal sealed class GoMessage : GoObject
{
    /// <summary>The functions that do not look at the words.</summary>
    private static readonly HashSet<string> Blind = new(StringComparer.Ordinal)
    {
        "coalesce",
        "default",
        "empty",
        "kindIs",
        "kindOf",
        "not",
        "ternary",
        "typeIs",
        "typeOf",
    };

    public override string TypeName => "string";

    public override string Kind => "string";

    public override string Text => throw Unknown();

    public override object Plain => throw Unknown();

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value) =>
        throw Unknown();

    public static void Refuse(string function, object? argument)
    {
        if (argument is GoMessage && !Blind.Contains(function))
        {
            throw Unknown();
        }
    }

    private static HelmException Unknown() =>
        HelmException.Unsupported("the words with which Helm refuses invalid YAML or JSON");
}

/// <summary>A struct: its fields in Go's order, with the names JSON gives them.</summary>
internal sealed class GoStruct(string type, IReadOnlyList<GoStruct.Field> fields) : GoObject
{
    private readonly IReadOnlyList<Field> _fields = fields;

    /// <summary>The value of a field that Helm has and harness does not follow.</summary>
    public static readonly object Left = new();

    internal sealed record Field(string Name, string Json, object? Value, bool OmitEmpty = true)
    {
        /// <summary>It is there for templates only, not in JSON.</summary>
        public bool Hidden { get; init; }
    }

    public override string TypeName { get; } = type;

    public override string Kind => TypeName is ['*', ..] ? "ptr" : "struct";

    public override GoObject Copied => Kind is "ptr" ? new GoStruct(TypeName, _fields) : this;

    /// <summary>For deepEqual: a copy shares the fields of its original.</summary>
    public override bool Equals(object? obj) => obj is GoStruct other && ReferenceEquals(other._fields, _fields);

    public override int GetHashCode() => _fields.GetHashCode();

    public override object? Plain =>
        new GoFields(
            _fields
                .Where(one => !one.Hidden && (!one.OmitEmpty || !GoTypes.Empty(one.Value)))
                .Select(one => KeyValuePair.Create(one.Json, Known(one)))
        );

    private object? Known(Field field) =>
        ReferenceEquals(field.Value, Left)
            ? throw HelmException.Unsupported($"{field.Name} of a {TypeName}")
            : field.Value;

    public override bool Member(TemplateRun run, string name, object?[] arguments, out object? value)
    {
        var field = _fields.FirstOrDefault(one => one.Name.Equals(name, StringComparison.Ordinal));
        value = field is null ? null : Known(field);
        if (field is not null && arguments.Length > 0)
        {
            throw HelmException.Chart($"{name} has arguments but cannot be invoked as function");
        }

        return field is not null;
    }
}

internal static class GoTypes
{
    public static bool Integer(object? value, out long number)
    {
        switch (value)
        {
            case long plain:
                number = plain;
                return true;
            case GoInt64 wide:
                number = wide.Value;
                return true;
            case ulong unsigned:
                number = unchecked((long)unsigned);
                return true;
            case byte small:
                number = small;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    public static string Name(object? value, string none = "<nil>") =>
        value switch
        {
            null => none,
            string => "string",
            bool => "bool",
            long => "int",
            GoInt64 => "int64",
            ulong => "uint64",
            byte => "uint8",
            double => "float64",
            byte[] => "[]uint8",
            GoVersions => "chartutil.VersionSet",
            GoTypedList list => "[]" + list.Element,
            List<object?> => "[]interface {}",
            GoStringMap => "map[string]string",
            Dictionary<string, object?> => "map[string]interface {}",
            GoObject other => other.TypeName,
            _ => throw HelmException.Unsupported($"a value of type {value.GetType().Name}"),
        };

    public static string Kind(object? value) =>
        value switch
        {
            null => "invalid",
            byte[] or List<object?> => "slice",
            Dictionary<string, object?> => "map",
            GoObject other => other.Kind,
            _ => Name(value),
        };

    /// <summary>Sprig's empty and the truth of if: both take the zero value of a type for false.</summary>
    public static bool Empty(object? value) =>
        value switch
        {
            null => true,
            string text => text.Length is 0,
            bool flag => !flag,
            double number => number is 0,
            byte[] bytes => bytes.Length is 0,
            List<object?> list => list.Count is 0,
            Dictionary<string, object?> table => table.Count is 0,
            HelmFiles files => files.Count is 0,
            // a struct and a pointer are never empty
            _ => Integer(value, out var number) && number is 0,
        };

    /// <summary>A list's items; null for anything that is no list.</summary>
    public static List<object?>? Items(object? value) =>
        value switch
        {
            List<object?> list => list,
            byte[] bytes => new GoTypedList("uint8", bytes.Select(item => (object?)item)),
            _ => null,
        };

    public static bool Nil(object? value) => value is null or GoTypedList { Nil: true };

    /// <summary>reflect.DeepEqual: the types must be the same too, so 1 and 1.0 differ.</summary>
    public static bool Same(object? left, object? right, HelmBudget budget)
    {
        HelmBudget.Stack();
        budget.Step();
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        switch (left, right)
        {
            case (null, _) or (_, null):
                return false;
            case (byte[] one, byte[] two):
                return one.AsSpan().SequenceEqual(two);
            case (List<object?> one, List<object?> two):
                if (Name(one) != Name(two) || one.Count != two.Count || Nil(one) != Nil(two))
                {
                    return false;
                }

                for (var at = 0; at < one.Count; at++)
                {
                    if (!Same(one[at], two[at], budget))
                    {
                        return false;
                    }
                }

                return true;
            case (Dictionary<string, object?> one, Dictionary<string, object?> two):
                return Name(one) == Name(two)
                    && one.Count == two.Count
                    && one.All(entry => two.TryGetValue(entry.Key, out var other) && Same(entry.Value, other, budget));
            default:
                return left.Equals(right);
        }
    }
}

/// <summary>
/// Go strings are bytes, .NET strings are UTF-16. Bytes that are no UTF-8 (a binary file, half a letter) are kept as
/// lone surrogates U+DC80 to U+DCFF, so that encoding, hashing and cutting give what Go gives.
/// </summary>
internal static class GoText
{
    private const int Escape = 0xDC00;

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return Encoding.UTF8.GetString(bytes);
        }

        var text = new StringBuilder(bytes.Length);
        while (!bytes.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(bytes, out var rune, out var count) is System.Buffers.OperationStatus.Done)
            {
                text.Append(rune);
                bytes = bytes[count..];
            }
            else
            {
                text.Append((char)(Escape + bytes[0]));
                bytes = bytes[1..];
            }
        }

        return text.ToString();
    }

    public static byte[] Encode(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return Encoding.UTF8.GetBytes(text);
        }

        using var bytes = new MemoryStream(text.Length * 2);
        Span<byte> buffer = stackalloc byte[4];
        for (var at = 0; at < text.Length; )
        {
            if (Rune.TryGetRuneAt(text, at, out var rune))
            {
                bytes.Write(buffer[..rune.EncodeToUtf8(buffer)]);
                at += rune.Utf16SequenceLength;
            }
            else
            {
                bytes.WriteByte((byte)(text[at++] - Escape));
            }
        }

        return bytes.ToArray();
    }

    public static int Length(string text) => Ascii.IsValid(text) ? text.Length : Encode(text).Length;

    /// <summary>The bytes from start to end; throws what Go panics with when they are not there.</summary>
    public static string Slice(string text, long start, long end)
    {
        var length = Length(text);
        if (start < 0 || end < start || end > length)
        {
            throw HelmException.Chart(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"slice bounds out of range [{start}:{end}] with length {length}"
                )
            );
        }

        return length == text.Length ? text[(int)start..(int)end] : Decode(Encode(text).AsSpan((int)start..(int)end));
    }

    /// <summary>The text as it can be written to a file: what was no UTF-8 becomes U+FFFD.</summary>
    public static string Clean(string text)
    {
        if (!text.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF'))
        {
            return text;
        }

        var clean = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            clean.Append(rune);
        }

        return clean.ToString();
    }

    public static bool Valid(string text)
    {
        var at = 0;
        while (at < text.Length)
        {
            if (!Rune.TryGetRuneAt(text, at, out var rune))
            {
                return false;
            }

            at += rune.Utf16SequenceLength;
        }

        return true;
    }
}
