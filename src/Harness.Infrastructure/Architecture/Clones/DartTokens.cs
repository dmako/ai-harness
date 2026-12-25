using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Clones;

/// <summary>A Dart file's tokens with their brackets paired, for the readers of declarations and branches.</summary>
internal sealed class DartTokens
{
    /// <summary>
    /// Words a local or a member cannot be named, and the few others that never are; not C#'s keywords, as
    /// <c>event</c> and <c>ref</c> are everyday Dart names.
    /// </summary>
    internal static readonly HashSet<string> Reserved = CloneLexer.Words(
        "as assert async await break case catch class const continue default do dynamic else enum extends false final finally for if in is late new null rethrow return super switch sync this throw true try var void when while with yield"
    );

    private readonly int[] _pair;

    public DartTokens(List<CodeToken> list)
    {
        List = list;
        _pair = new int[list.Count];
        Stack<int> open = [];
        for (var index = 0; index < list.Count; index++)
        {
            _pair[index] = -1;
            switch (Text(index))
            {
                case "(" or "[" or "{":
                    open.Push(index);
                    break;
                case ")"
                or "]"
                or "}" when open.TryPeek(out var start) && Text(start) + Text(index) is "()" or "[]" or "{}":
                    open.Pop();
                    _pair[index] = start;
                    _pair[start] = index;
                    break;
            }
        }
    }

    public List<CodeToken> List { get; }

    public int Count => List.Count;

    /// <summary>The token's text; "" outside the file.</summary>
    public string Text(int index) => index >= 0 && index < List.Count ? List[index].Text : "";

    public bool Word(int index) => index >= 0 && index < List.Count && List[index].Kind is 'i';

    /// <summary>A word that can name a declaration.</summary>
    public bool Name(int index) => Word(index) && !Reserved.Contains(List[index].Text);

    /// <summary>The bracket closing or opening the one at <paramref name="index"/>; -1 when it has none.</summary>
    public int Pair(int index) => index >= 0 && index < _pair.Length ? _pair[index] : -1;

    /// <summary>The first token after any async, sync and * at <paramref name="index"/>.</summary>
    public int AfterAsync(int index)
    {
        if (Text(index) is not ("async" or "sync"))
        {
            return index;
        }

        return Text(index + 1) is "*" ? index + 2 : index + 1;
    }

    /// <summary>
    /// Whether the ( at <paramref name="open"/> starts a closure: (a, b) { ... }, () async => ...; not the
    /// arguments of a call, the condition of a statement or a parenthesized value.
    /// </summary>
    public bool Closure(int open) =>
        Text(open) is "("
        && Pair(open) is > 0 and var close
        && Text(AfterAsync(close + 1)) is "{" or "=>"
        && (!Word(open - 1) || Text(open - 1) is "return")
        && Text(open - 1) is not (")" or "]" or "}");

    /// <summary>
    /// The > closing the type arguments or parameters at the &lt; at <paramref name="open"/>; -1 when it is a
    /// comparison.
    /// </summary>
    public int TypeArguments(int open)
    {
        var depth = 0;
        var index = open;
        while (index < Count)
        {
            switch (Text(index))
            {
                case "<":
                    depth++;
                    break;
                case ">" when --depth is 0:
                    return index;
                case ">" or "," or "." or "extends" or "void" or "dynamic":
                    break;
                case "?" when Text(index + 1) is ">" or ",":
                    break;
                case "?" when Text(index + 1) is "Function":
                    break;
                // A record or function type's own types.
                case "(" when Pair(index) > 0:
                    index = Pair(index);
                    break;
                default:
                    if (!Name(index))
                    {
                        return -1;
                    }

                    break;
            }
            index++;
        }
        return -1;
    }

    /// <summary>The next ; (or, if asked, comma) outside brackets from <paramref name="index"/> on; a closer or the
    /// end stops there too.</summary>
    public int ExpressionEnd(int index, int end, bool comma = false)
    {
        while (index < end)
        {
            switch (Text(index))
            {
                case "(" or "[" or "{" when Pair(index) > 0:
                    index = Pair(index);
                    break;
                case ";" or ")" or "]" or "}":
                    return index;
                case "," when comma:
                    return index;
            }
            index++;
        }
        return end;
    }

    /// <summary>
    /// Each parameter of the list at <paramref name="open"/>, those in its braces or brackets included: its name's
    /// token (-1 when it has none) and its type.
    /// </summary>
    public IEnumerable<(int Name, string Type)> Parameters(int open)
    {
        if (Pair(open) is not (> 0 and var close))
        {
            yield break;
        }

        var start = open + 1;
        var index = start;
        while (index <= close)
        {
            var text = Text(index);
            if (text is "{" or "[" && index == start)
            {
                // The named or optional ones: read on inside.
                start = index + 1;
            }
            else if (text is "," or "}" or "]" || index == close)
            {
                if (index > start)
                {
                    yield return Parameter(start, index);
                }

                start = index + 1;
            }
            else if (Pair(index) > index)
            {
                index = Pair(index);
            }
            else if (text is "<" && TypeArguments(index) is > 0 and var generic)
            {
                index = generic;
            }

            index++;
        }
    }

    private (int Name, string Type) Parameter(int start, int end)
    {
        var stop = start;
        while (stop < end && Text(stop) is not ("=" or ":"))
        {
            stop = Pair(stop) > stop ? Pair(stop) + 1 : stop + 1;
        }

        // int callback(int value): the name is before its own parameters.
        var name = Text(stop - 1) is ")" ? Pair(stop - 1) - 1 : stop - 1;
        if (!Name(name) || Text(name) is "Function")
        {
            name = -1;
        }

        var type = string.Concat(
            List.Skip(start)
                .Take(stop - start)
                .Where(
                    (token, at) =>
                        start + at != name
                        && token.Kind is not 'a'
                        && token.Text is not ("required" or "final" or "covariant" or "var")
                )
                .Select(token => token.Text)
        );
        return (name, type.Length is 0 ? "?" : type);
    }
}
