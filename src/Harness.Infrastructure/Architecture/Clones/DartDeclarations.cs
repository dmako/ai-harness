namespace Harness.Infrastructure.Architecture.Clones;

/// <summary>
/// A Dart function, method, constructor, getter, setter or operator with a body, or a variable that is a closure.
/// </summary>
/// <param name="Name">Its name: a named constructor's with its class (Order.empty), an operator's as operator==.</param>
/// <param name="Type">The class, mixin, enum or extension it is declared in, or "".</param>
/// <param name="First">The first token of its return type and modifiers.</param>
/// <param name="At">The token its name starts at.</param>
/// <param name="Open">The ( of its parameters; -1 for a getter.</param>
/// <param name="Body">The { or => its body starts with.</param>
/// <param name="End">The last token of its body: the } or the token after the expression.</param>
/// <param name="Local">Declared inside another one's body.</param>
internal sealed record DartMember(
    string Name,
    string Type,
    int First,
    int At,
    int Open,
    int Body,
    int End,
    bool Override,
    bool Local
);

/// <summary>
/// Reads a Dart file's declarations by walking its scopes (the file, then each type's body) one declaration at a
/// time, so that a constructor call or closure in a widget tree is never taken for one. Local functions are looked
/// for only where a statement starts.
/// </summary>
internal sealed class DartDeclarations
{
    private static readonly HashSet<string> TypeModifiers = CloneLexer.Words(
        "abstract base interface final sealed mixin augment"
    );
    private static readonly HashSet<string> Modifiers = CloneLexer.Words(
        "static external final const late var covariant abstract augment factory async Function"
    );

    private readonly DartTokens _tokens;
    private readonly List<DartMember> _found = [];

    private DartDeclarations(DartTokens tokens) => _tokens = tokens;

    /// <summary>The declarations in source order, a local function after the one around it.</summary>
    public static IReadOnlyList<DartMember> Read(DartTokens tokens)
    {
        var reader = new DartDeclarations(tokens);
        reader.Scope(0, tokens.Count, "");
        return reader._found;
    }

    private string Text(int index) => _tokens.Text(index);

    /// <summary>The declarations from <paramref name="at"/> up to <paramref name="end"/>, in the type or the file.</summary>
    private void Scope(int at, int end, string type)
    {
        while (at < end)
        {
            at = Math.Max(at + 1, Declaration(at, end, type));
        }
    }

    /// <summary>Reads the declaration at <paramref name="at"/>; returns where the next one starts.</summary>
    private int Declaration(int at, int end, string type)
    {
        var overrides = false;
        while (at < end && _tokens.List[at].Kind is 'a')
        {
            overrides |= Text(at++) is "@override";
        }

        if (type.Length is 0)
        {
            if (
                Text(at) is "import" or "export" or "library" or "part" or "typedef"
                && Text(at + 1) is not ("(" or "=")
            )
            {
                return _tokens.ExpressionEnd(at, end) + 1;
            }

            if (TypeName(at) is > 0 and var name)
            {
                return Type(at, name, end);
            }
        }
        return Member(at, end, type, overrides, local: false);
    }

    /// <summary>The name of the type declared at <paramref name="at"/>; -1 when none is.</summary>
    private int TypeName(int at)
    {
        if (Text(at) is "enum" && Text(at + 2) is "{" or "with" or "implements" or "<")
        {
            return at + 1;
        }

        if (Text(at) is "extension" && _tokens.Word(at + 1))
        {
            // extension type const Id(int value), extension on String.
            var named = Text(at + 1) is "type" && _tokens.Word(at + 2) && Text(at + 2) is not "on" ? at + 2 : at + 1;
            named += Text(named) is "const" ? 1 : 0;
            return Text(named) is "on" && Text(named + 1) is not "on" ? named + 1 : named;
        }

        var cursor = at;
        while (TypeModifiers.Contains(Text(cursor)))
        {
            cursor++;
        }

        if (Text(cursor) is "class" && _tokens.Name(cursor + 1))
        {
            return cursor + 1;
        }

        return cursor > at && Text(cursor - 1) is "mixin" && Text(cursor + 1) is "{" or "on" or "implements" or "<"
            ? cursor
            : -1;
    }

    private int Type(int at, int name, int end)
    {
        var body = name + 1;
        while (body < end && Text(body) is not ("{" or ";"))
        {
            // The header's parentheses are a record type's or an extension type's representation.
            body = Text(body) is "(" && _tokens.Pair(body) > 0 ? _tokens.Pair(body) + 1 : body + 1;
        }

        if (Text(body) is not "{" || _tokens.Pair(body) is not (> 0 and var close))
        {
            return body + 1;
        }

        // An enum's values come first, up to a semicolon if members follow.
        Scope(Text(at) is "enum" ? _tokens.ExpressionEnd(body + 1, close) + 1 : body + 1, close, Text(name));
        return close + 1;
    }

    /// <summary>
    /// Reads a field, function or other member; returns where the next declaration starts. A local one is only a
    /// function: anything else ends the attempt.
    /// </summary>
    private int Member(int at, int end, string type, bool overrides, bool local)
    {
        var head = new Head(at, type, overrides, local);
        var cursor = at;
        while (cursor < end)
        {
            if (Ending(head, cursor, end) is { } next)
            {
                return next;
            }

            if (Part(head, cursor, end) is not { } last)
            {
                return local ? cursor + 1 : _tokens.ExpressionEnd(cursor, end) + 1;
            }

            cursor = last + 1;
        }
        return end;
    }

    /// <summary>What has been read of the declaration that starts at <paramref name="first"/>.</summary>
    private sealed class Head(int first, string type, bool overrides, bool local)
    {
        public int First => first;
        public string Type => type;
        public bool Override => overrides;
        public bool Local => local;

        /// <summary>The token the name starts at; -1 while none is read.</summary>
        public int Name { get; set; } = -1;

        /// <summary>The ( of the parameters; -1 while none is read.</summary>
        public int Parameters { get; set; } = -1;

        public bool Getter { get; set; }

        /// <summary>Whether a body that follows is this declaration's.</summary>
        public bool Callable => Name >= 0 && (Parameters >= 0 || Getter);
    }

    /// <summary>Where the next declaration starts when the token ends this one; null when it does not.</summary>
    private int? Ending(Head head, int cursor, int end) =>
        Text(cursor) switch
        {
            ";" => cursor + 1,
            "=" when NamesVariable(head, cursor) => Variable(cursor, head.First, end, head.Type, head.Local),
            // A field's value or the target of a redirecting factory.
            "=" when !head.Local => _tokens.ExpressionEnd(cursor, end) + 1,
            "{" or "=>" when head.Callable => Body(head, cursor, end),
            "{" when _tokens.Pair(cursor) is > 0 and var close && !head.Local => close + 1,
            _ => null,
        };

    private bool NamesVariable(Head head, int equals) =>
        head.Parameters < 0 && _tokens.Name(equals - 1) && Text(equals - 2) is not ("." or "?.");

    private int Body(Head head, int body, int end)
    {
        var member = new DartMember(
            NameAt(head.Name),
            head.Type,
            head.First,
            head.Name,
            head.Parameters,
            body,
            0,
            head.Override,
            head.Local
        );
        return Add(member, end) + 1;
    }

    /// <summary>
    /// Reads the token, with what belongs to it, into the declaration's head; returns the last token taken, or null
    /// when no declaration goes on with it.
    /// </summary>
    private int? Part(Head head, int cursor, int end) =>
        Text(cursor) switch
        {
            "operator" when NamesOperator(head, cursor) => Operator(head, cursor, end),
            "get" when head.Name < 0 && Getter(cursor) => GetterName(head, cursor),
            "<" when _tokens.TypeArguments(cursor) is > 0 and var generic => TypeParameters(head, cursor, generic),
            "(" when _tokens.Pair(cursor) is > 0 and var close => Parameters(head, cursor, close),
            ":" when head.Parameters >= 0 && !head.Local => Initializers(cursor + 1, end) - 1,
            "*" => cursor,
            "?" or "," or "." when head.Parameters < 0 => cursor,
            _ => Word(head, cursor),
        };

    private bool NamesOperator(Head head, int at) =>
        head.Name < 0 && !head.Local && Text(at + 1) is not ("(" or "=" or ";" or ",") && !_tokens.Word(at + 1);

    /// <summary>Names the operator and returns the last token of its symbol.</summary>
    private int Operator(Head head, int at, int end)
    {
        head.Name = at;
        while (at + 1 < end && Text(at + 1) is not "(")
        {
            at++;
        }
        return at;
    }

    private static int GetterName(Head head, int get)
    {
        head.Name = get + 1;
        head.Getter = true;
        return head.Name;
    }

    /// <summary>Type parameters stand between the name and its (.</summary>
    private int TypeParameters(Head head, int open, int close)
    {
        if (head.Name < 0 && Text(close + 1) is "(" && Names(open - 1))
        {
            head.Name = open - 1;
        }
        return close;
    }

    /// <summary>The first parentheses after a name are the parameters; returns the closing one.</summary>
    private int Parameters(Head head, int open, int close)
    {
        if (head.Parameters < 0 && !head.Getter && (head.Name >= 0 || Names(open - 1)))
        {
            head.Name = head.Name < 0 ? open - 1 : head.Name;
            head.Parameters = open;
        }
        return close;
    }

    /// <summary>A word of the type or the modifiers; after the parameters only async or sync.</summary>
    private int? Word(Head head, int at) =>
        _tokens.Word(at) && (head.Parameters < 0 || Text(at) is "async" or "sync") ? at : null;

    private bool Getter(int at) => _tokens.Word(at + 1) && Text(at + 2) is "{" or "=>" or ";" or "async" or "sync";

    private bool Names(int index) => _tokens.Name(index) && !Modifiers.Contains(Text(index));

    /// <summary>A variable's value at its =, a member when it is a closure; its semicolon ends the declaration.</summary>
    private int Variable(int equals, int first, int end, string type, bool local)
    {
        var open = equals + 1;
        if (_tokens.Closure(open))
        {
            var body = _tokens.AfterAsync(_tokens.Pair(open) + 1);
            Add(new(Text(equals - 1), type, first, equals - 1, open, body, 0, false, local), end);
        }
        return local ? equals + 1 : _tokens.ExpressionEnd(equals, end) + 1;
    }

    /// <summary>The { of the body after a constructor's initializers, or the ; that ends one without a body.</summary>
    private int Initializers(int cursor, int end)
    {
        while (cursor < end)
        {
            switch (Text(cursor))
            {
                case ";":
                    return cursor;
                case "{" when !Value(cursor):
                    return cursor;
                case "(" or "[" or "{" when _tokens.Pair(cursor) > 0:
                    cursor = _tokens.Pair(cursor);
                    break;
            }
            cursor++;
        }
        return end;
    }

    /// <summary>Whether the { in an initializer is a value's (a map, a set, a closure or a switch), not the body.</summary>
    private bool Value(int brace)
    {
        var before = Text(brace - 1);
        if (before is ")")
        {
            var open = _tokens.Pair(brace - 1);
            return Text(open - 1) is "switch" || _tokens.Closure(open);
        }

        return before is "const" or "async" or "sync" or "*"
            || !_tokens.Word(brace - 1)
                && _tokens.List[brace - 1].Kind is 'p' or 'c'
                && before is not ("]" or "}" or "!");
    }

    private string NameAt(int name)
    {
        if (Text(name) is "operator")
        {
            return string.Concat(
                _tokens.List.Skip(name).TakeWhile(token => token.Text is not "(").Select(token => token.Text)
            );
        }

        // A named constructor: Order.empty(...).
        return Text(name - 1) is "." && _tokens.Word(name - 2) ? Text(name - 2) + "." + Text(name) : Text(name);
    }

    /// <summary>Adds the member once its body's end is known, with the local functions in it; returns that end.</summary>
    private int Add(DartMember member, int end)
    {
        var close = Text(member.Body) is "{"
            ? _tokens.Pair(member.Body)
            : _tokens.ExpressionEnd(member.Body + 1, end, comma: member.Open > member.At + 1);
        if (close < 0 || close >= _tokens.Count)
        {
            return end;
        }

        _found.Add(member with { End = close });
        if (!member.Local)
        {
            for (var index = member.Body + 1; index < close; index++)
            {
                if (StatementStart(index))
                {
                    Member(index, close, member.Type, overrides: false, local: true);
                }
            }
        }
        return close;
    }

    /// <summary>After a ;, a } or a block's {; a switch expression's { starts a pattern instead.</summary>
    private bool StatementStart(int index) =>
        Text(index - 1) switch
        {
            ";" or "}" => true,
            "{" => Text(index - 2) is not ")" || Text(_tokens.Pair(index - 2) - 1) is not "switch",
            _ => false,
        } && (_tokens.Name(index) || Text(index) is "void" or "dynamic" or "final" or "late" or "var" or "(");
}
