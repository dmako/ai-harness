using System.Globalization;
using System.Text;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>The templates that see one another. What <c>tpl</c> defines is seen only by its own text.</summary>
internal sealed class GoTemplates(GoTemplates? outer = null)
{
    private readonly Dictionary<string, GoTemplate> _own = new(StringComparer.Ordinal);

    public GoTemplate? Find(string name)
    {
        for (var set = this; set is not null; set = set.Outer)
        {
            if (set._own.TryGetValue(name, out var template))
            {
                return template;
            }
        }

        return null;
    }

    private GoTemplates? Outer { get; } = outer;

    /// <summary>The last definition of a name counts, except that an empty one replaces nothing.</summary>
    public void Add(Dictionary<string, GoTemplate> templates)
    {
        foreach (var (name, template) in templates)
        {
            if (!template.Empty || Find(name) is null)
            {
                _own[name] = template;
            }
        }
    }
}

/// <summary>
/// Evaluates Go templates as text/template does. Every node, loop turn and produced character is counted against the
/// budget, so a template that never ends or grows without end is stopped here and leaves nothing running.
/// </summary>
internal sealed class TemplateRun(HelmBudget budget)
{
    /// <summary>
    /// A null that has a type, such as a missing key: a field of it is an error, while a field of an untyped null is
    /// nothing again. That is why <c>((.Values.a).b).c</c> is safe in a chart and <c>.Values.a.b.c</c> is not.
    /// </summary>
    private static readonly object Null = new();

    /// <summary>There is no value from the stage before in a pipeline.</summary>
    private static readonly object Missing = new();

    private readonly Dictionary<string, int> _included = new(StringComparer.Ordinal);

    public HelmBudget Budget { get; } = budget;

    /// <summary>Functions that gave a placeholder because their real result is random or depends on the time.</summary>
    public SortedSet<string> Placeholders { get; } = new(StringComparer.Ordinal);

    /// <summary>What declared dependencies that are not there are called in values.</summary>
    public HashSet<string> Absent { get; init; } = new(StringComparer.Ordinal);

    /// <summary>Whether a template file could not be read or parsed, so that what it defines is not known.</summary>
    public bool Incomplete { get; set; }

    /// <summary>The tables Go gives a type with methods of its own (<c>.Values</c>), by reference.</summary>
    public HashSet<object> ValueTables { get; } = new(ReferenceEqualityComparer.Instance);

    private enum Flow
    {
        Next,
        Break,
        Continue,
    }

    /// <summary>One template being executed: its variables, and the text so far.</summary>
    internal sealed class Frame(TemplateRun run, GoTemplates templates, GoTemplate template, StringBuilder text)
    {
        public TemplateRun Run { get; } = run;

        public HelmBudget Budget => Run.Budget;

        public GoTemplates Templates { get; } = templates;

        public GoTemplate Template { get; } = template;

        public StringBuilder Text { get; } = text;

        public List<(string Name, object? Value)> Variables { get; } = [];
    }

    /// <summary>The text of a template; <c>&lt;no value&gt;</c> is still in it.</summary>
    public string Execute(GoTemplates templates, GoTemplate template, object? data)
    {
        var text = new StringBuilder();
        Execute(new Frame(this, templates, template, text), data);
        return text.ToString();
    }

    private void Execute(Frame frame, object? data)
    {
        Budget.Enter(frame.Template.Name);
        try
        {
            frame.Variables.Add(("$", data));
            Walk(frame, data, frame.Template.Body);
        }
        finally
        {
            Budget.Leave();
        }
    }

    public string Include(Frame frame, string name, object? data)
    {
        var count = _included.GetValueOrDefault(name) + 1;
        _included[name] = count;
        try
        {
            return Execute(frame.Templates, Named(frame, name), data);
        }
        finally
        {
            _included[name] = count - 1;
        }
    }

    private GoTemplate Named(Frame frame, string name)
    {
        if (frame.Templates.Find(name) is { } template)
        {
            return template;
        }

        if (Absent.Count > 0)
        {
            throw new HelmException(
                HelmFailureKinds.Dependency,
                $"template \"{name}\" is not defined, and a declared dependency is not in charts/"
            );
        }

        throw Incomplete
            ? HelmException.Unknown($"template \"{name}\" is not defined, but another template could not be read")
            : HelmException.Chart($"template \"{name}\" is not defined");
    }

    /// <summary>tpl: renders text with the templates of the caller, and without <c>&lt;no value&gt;</c>.</summary>
    public string Render(Frame frame, string text, object? data)
    {
        const string Name = "tpl";
        var templates = new GoTemplates(frame.Templates);
        var parsed = GoParser.Parse(Name, $"tpl in {frame.Template.File}", text, Budget);
        templates.Add(parsed);
        return Execute(templates, parsed[Name], data).Replace("<no value>", "", StringComparison.Ordinal);
    }

    private Flow Walk(Frame frame, object? dot, GoNode[] nodes)
    {
        HelmBudget.Stack();
        foreach (var node in nodes)
        {
            Budget.Step();
            Flow flow;
            try
            {
                flow = Walk(frame, dot, node);
            }
            catch (HelmException error) when (!error.Located && error.Kind is not HelmFailureKinds.Limit)
            {
                throw error.At(
                    string.Create(CultureInfo.InvariantCulture, $"{frame.Template.File}:{node.Line}: {error.Message}")
                );
            }

            if (flow is not Flow.Next)
            {
                return flow;
            }
        }

        return Flow.Next;
    }

    private Flow Walk(Frame frame, object? dot, GoNode node)
    {
        switch (node)
        {
            case GoTextNode { Text: var text }:
                Budget.Charge(text.Length);
                frame.Text.Append(text);
                return Flow.Next;
            case GoActionNode { Pipe: var pipe }:
                var value = Pipeline(frame, dot, pipe);
                if (pipe.Declared.Length is 0)
                {
                    var shown = GoFormat.Action(value, Budget);
                    Budget.Charge(shown.Length);
                    frame.Text.Append(shown);
                }

                return Flow.Next;
            case GoIfNode branch:
                var mark = frame.Variables.Count;
                var condition = Pipeline(frame, dot, branch.Pipe);
                var inner = branch.With ? condition : dot;
                var flow = GoTypes.Empty(condition) ? Walk(frame, dot, branch.Else) : Walk(frame, inner, branch.Then);
                Pop(frame, mark);
                return flow;
            case GoRangeNode range:
                return Range(frame, dot, range);
            case GoTemplateNode call:
                var template = Named(frame, call.Name);
                var data = call.Pipe is null ? null : Pipeline(frame, dot, call.Pipe);
                Execute(new(this, frame.Templates, template, frame.Text), data);
                return Flow.Next;
            case GoJumpNode { Break: true }:
                return Flow.Break;
            default:
                return Flow.Continue;
        }
    }

    private static void Pop(Frame frame, int mark) => frame.Variables.RemoveRange(mark, frame.Variables.Count - mark);

    private Flow Range(Frame frame, object? dot, GoRangeNode range)
    {
        var before = frame.Variables.Count;
        var over = Pipeline(frame, dot, range.Pipe);
        var mark = frame.Variables.Count;
        var any = false;
        foreach (var (index, element) in Elements(over, range.Pipe.Declared.Length))
        {
            any = true;
            Budget.Step();
            Bind(frame, range.Pipe, index, element ?? Null);
            var flow = Walk(frame, element ?? Null, range.Body);
            Pop(frame, mark);
            if (flow is Flow.Break)
            {
                break;
            }
        }

        var result = any ? Flow.Next : Walk(frame, dot, range.Else);
        Pop(frame, before);
        return result;
    }

    private static void Bind(Frame frame, GoPipe pipe, object? index, object element)
    {
        var count = pipe.Declared.Length;
        if (count is 0)
        {
            return;
        }

        if (pipe.Assigns)
        {
            Assign(frame, pipe.Declared[0], count > 1 ? index : element);
            if (count > 1)
            {
                Assign(frame, pipe.Declared[1], element);
            }

            return;
        }

        frame.Variables[^1] = (pipe.Declared[^1], element);
        if (count > 1)
        {
            frame.Variables[^2] = (pipe.Declared[0], index);
        }
    }

    private static IEnumerable<(object? Index, object? Element)> Elements(object? over, int variables)
    {
        switch (over)
        {
            case null:
                return [];
            case byte[] or List<object?>:
                return GoTypes.Items(over)!.Select((item, at) => ((object?)(long)at, item));
            case Dictionary<string, object?> table:
                return [.. GoJson.Keys(table).Select(key => ((object?)key, table[key]))];
            case HelmFiles files:
                return files.Entries.Select(entry => ((object?)entry.Key, (object?)entry.Value));
        }

        if (!GoTypes.Integer(over, out var count))
        {
            throw HelmException.Chart($"range can't iterate over a {GoTypes.Name(over)}");
        }

        return variables > 1
            ? throw HelmException.Chart("can't use a number to iterate over more than one variable")
            : Count(count, over is GoInt64);

        static IEnumerable<(object?, object?)> Count(long count, bool wide)
        {
            for (var at = 0L; at < count; at++)
            {
                yield return (null, wide ? new GoInt64(at) : at);
            }
        }
    }

    private static void Assign(Frame frame, string name, object? value)
    {
        var at = frame.Variables.FindLastIndex(variable => variable.Name.Equals(name, StringComparison.Ordinal));
        if (at < 0)
        {
            throw HelmException.Chart($"undefined variable: {name}");
        }

        frame.Variables[at] = (name, value);
    }

    private object? Pipeline(Frame frame, object? dot, GoPipe pipe)
    {
        HelmBudget.Stack();
        object? value = Missing;
        foreach (var command in pipe.Commands)
        {
            value = Command(frame, dot, command, value);
            value = ReferenceEquals(value, Null) ? null : value;
        }

        foreach (var name in pipe.Declared)
        {
            if (pipe.Assigns)
            {
                Assign(frame, name, value);
            }
            else
            {
                frame.Variables.Add((name, value));
            }
        }

        return value;
    }

    private object? Command(Frame frame, object? dot, GoCommand command, object? final)
    {
        Budget.Step();
        var first = command.Terms[0];
        switch (first)
        {
            case GoField field:
                return Fields(dot, field.Names, frame, dot, command.Terms, final);
            case GoChain chain:
                return Fields(Receiver(frame, dot, chain), chain.Names, frame, dot, command.Terms, final);
            case GoCall call:
                return Call(frame, dot, call, command.Terms, final);
            case GoVariable { Names.Length: > 0 } variable:
                return Fields(Variable(frame, variable.Name), variable.Names, frame, dot, command.Terms, final);
        }

        if (command.Terms.Length > 1 || !ReferenceEquals(final, Missing))
        {
            throw HelmException.Chart("can't give argument to non-function");
        }

        return first is GoNil ? throw HelmException.Chart("nil is not a command") : Value(frame, dot, first);
    }

    private object? Receiver(Frame frame, object? dot, GoChain chain) =>
        chain.Term is GoNil
            ? throw HelmException.Chart("indirection through explicit nil")
            : Value(frame, dot, chain.Term);

    /// <summary>A term on its own.</summary>
    private object? Value(Frame frame, object? dot, GoTerm term) =>
        term switch
        {
            GoDot => dot,
            GoNil => null,
            GoConstant constant => constant.Value,
            GoField field => Fields(dot, field.Names, frame, dot, [term], Missing),
            GoVariable variable => variable.Names.Length is 0
                ? Variable(frame, variable.Name)
                : Fields(Variable(frame, variable.Name), variable.Names, frame, dot, [term], Missing),
            GoChain chain => Fields(Receiver(frame, dot, chain), chain.Names, frame, dot, [term], Missing),
            GoCall call => Call(frame, dot, call, [term], Missing),
            GoPipe pipe => Pipeline(frame, dot, pipe),
            _ => throw new InvalidOperationException(),
        };

    private static object? Variable(Frame frame, string name)
    {
        for (var at = frame.Variables.Count - 1; at >= 0; at--)
        {
            if (frame.Variables[at].Name.Equals(name, StringComparison.Ordinal))
            {
                return frame.Variables[at].Value;
            }
        }

        throw HelmException.Chart($"undefined variable: {name}");
    }

    /// <summary>A chain of fields; only the last may be a method that takes the arguments.</summary>
    private object? Fields(object? receiver, string[] names, Frame frame, object? dot, GoTerm[] terms, object? final)
    {
        for (var at = 0; at < names.Length - 1; at++)
        {
            receiver = Field(receiver, names, at, [], []);
        }

        if (terms.Length is 1 && ReferenceEquals(final, Missing))
        {
            return Field(receiver, names, names.Length - 1, [], []);
        }

        // evaluated only when there is something to call them with
        List<object?> arguments = [];
        if (receiver is GoObject or GoVersions)
        {
            arguments.AddRange(terms.Skip(1).Select(term => Unwrap(Value(frame, dot, term))));
            if (!ReferenceEquals(final, Missing))
            {
                arguments.Add(Unwrap(final));
            }
        }

        return Field(receiver, names, names.Length - 1, [.. arguments], terms);
    }

    private static object? Unwrap(object? value) => ReferenceEquals(value, Null) ? null : value;

    private object? Field(object? receiver, string[] names, int at, object?[] arguments, GoTerm[] called)
    {
        var name = names[at];
        if (receiver is null)
        {
            return null;
        }

        if (ReferenceEquals(receiver, Null))
        {
            throw NullField(names, name);
        }

        switch (receiver)
        {
            case GoVersions versions when name is "Has":
                return versions.Has(arguments);
            case GoObject other:
                return other.Member(this, name, arguments, out var member)
                    ? member ?? Null
                    : throw HelmException.Chart($"can't evaluate field {name} in type {other.TypeName}");
            case Dictionary<string, object?> table:
                if (ValueTables.Contains(table) && name is "Table" or "YAML" or "AsMap" or "Encode" or "PathValue")
                {
                    throw HelmException.Unsupported($"the method {name} of values");
                }

                if (called.Length > 0)
                {
                    throw HelmException.Chart($"{name} is not a method but has arguments");
                }

                if (table.TryGetValue(name, out var value))
                {
                    return value ?? Null;
                }

                return table is GoStringMap ? "" : Null;
            default:
                throw HelmException.Chart($"can't evaluate field {name} in type {GoTypes.Name(receiver)}");
        }
    }

    private HelmException NullField(string[] names, string name)
    {
        var reason = $"nil pointer evaluating interface {{}}.{name} (.{string.Join('.', names)})";
        if (Absent.Count is 0)
        {
            return HelmException.Chart(reason);
        }

        return names.Any(Absent.Contains)
            ? new(HelmFailureKinds.Dependency, reason + ", which a dependency that is not in charts/ may set")
            : HelmException.Unknown(reason + "; the chart has dependencies that are not in charts/");
    }

    private object? Call(Frame frame, object? dot, GoCall call, GoTerm[] terms, object? final)
    {
        if (call.Name is "and" or "or")
        {
            return Choose(frame, dot, call.Name is "or", terms, final);
        }

        var function = HelmFunctions.Find(call.Name);
        var piped = !ReferenceEquals(final, Missing);
        var count = terms.Length - 1 + (piped ? 1 : 0);
        if (function.Variadic ? count < function.Fixed : count != function.Fixed)
        {
            throw HelmException.Chart(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"wrong number of args for {call.Name}: want {(function.Variadic ? "at least " : "")}{function.Fixed} got {count}"
                )
            );
        }

        Budget.Charge(count);
        var arguments = new object?[count];
        for (var at = 1; at < terms.Length; at++)
        {
            arguments[at - 1] = Argument(frame, dot, function.Kind(at - 1), terms[at]);
            GoMessage.Refuse(call.Name, arguments[at - 1]);
        }

        if (piped)
        {
            arguments[^1] = Fit(final, function.Kind(count - 1));
            GoMessage.Refuse(call.Name, arguments[^1]);
        }

        try
        {
            return function.Body(frame, arguments) ?? Null;
        }
        catch (HelmException error) when (!error.Located && error.Kind is not HelmFailureKinds.Limit)
        {
            throw error.With($"{call.Name}: {error.Message}");
        }
    }

    private object? Choose(Frame frame, object? dot, bool either, GoTerm[] terms, object? final)
    {
        var piped = !ReferenceEquals(final, Missing);
        if (terms.Length is 1 && !piped)
        {
            throw HelmException.Chart($"wrong number of args for {(either ? "or" : "and")}: want at least 1 got 0");
        }

        object? value = null;
        foreach (var term in terms.Skip(1))
        {
            value = term is GoNil ? null : Value(frame, dot, term);
            if (!GoTypes.Empty(Unwrap(value)) == either)
            {
                return value;
            }
        }

        return piped ? final : value;
    }

    private object? Argument(Frame frame, object? dot, char kind, GoTerm term)
    {
        Budget.Step();
        switch (term)
        {
            case GoNil:
                return kind switch
                {
                    'a' => null,
                    'm' => HelmFunctions.NoMap,
                    _ => throw HelmException.Chart($"cannot assign nil to {HelmFunctions.KindName(kind)}"),
                };
            case GoConstant constant:
                return kind switch
                {
                    'a' => constant.Value,
                    's' when constant.Value is string => constant.Value,
                    'b' when constant.Value is bool => constant.Value,
                    'i' when constant.Integer is { } integer => integer,
                    'f' when constant.Value is double => constant.Value,
                    'f' when constant.Value is long whole => (double)whole,
                    _ => throw HelmException.Chart(
                        $"expected {HelmFunctions.KindName(kind)}; found a {GoTypes.Name(constant.Value)}"
                    ),
                };
            default:
                return Fit(Value(frame, dot, term), kind);
        }
    }

    /// <summary>A value as an argument of a kind; Go converts nothing here, not even an int64 to an int.</summary>
    private static object? Fit(object? value, char kind)
    {
        if (kind is 'a')
        {
            return value is HelmKubeVersion version ? version.Pass() : Unwrap(value);
        }

        if (value is null)
        {
            return kind is 'm'
                ? HelmFunctions.NoMap
                : throw HelmException.Chart($"invalid value; expected {HelmFunctions.KindName(kind)}");
        }

        if (value is GoMessage)
        {
            return value;
        }

        var fits = kind switch
        {
            's' => value is string,
            'i' => value is long,
            'b' => value is bool,
            'f' => value is double,
            'm' => value is Dictionary<string, object?> and not GoStringMap,
            't' => value is GoTime,
            _ => false,
        };
        if (fits)
        {
            return value;
        }

        var given = ReferenceEquals(value, Null) ? "interface {}" : GoTypes.Name(value);
        throw HelmException.Chart($"wrong type for value; expected {HelmFunctions.KindName(kind)}; got {given}");
    }
}
