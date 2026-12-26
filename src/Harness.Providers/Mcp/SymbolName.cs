namespace Harness.Providers.Mcp;

/// <summary>
/// A symbol's name as an agent gives it (Member, Type.Member, any of it generic or with parameters), and whether a
/// symbol the server lists is one it names (TASK-0322).
/// </summary>
internal sealed class SymbolName
{
    /// <summary>How well a listed symbol fits; only the best fit found is asked about.</summary>
    internal enum Fit
    {
        None,

        /// <summary>The name's segments end the symbol's full name.</summary>
        Short,

        /// <summary>The full name, but for type arguments.</summary>
        Full,

        /// <summary>The full name as the server writes it.</summary>
        Exact,
    }

    /// <summary>The most prefixes searched for the type of an explicit interface member.</summary>
    private const int ExplicitSearches = 4;

    private static readonly string[] ConstructorSuffixes = ["..ctor", ".#ctor", "..cctor"];

    private readonly string _plain;
    private readonly string[] _segments;
    private readonly bool _constructor;

    internal SymbolName(string text)
    {
        Text = Unparametrized(text);
        var plain = Plain(text);
        var suffix = Array.Find(ConstructorSuffixes, end => plain.EndsWith(end, StringComparison.Ordinal));
        if (suffix is not null)
        {
            var type = plain[..^suffix.Length];
            plain = type + "." + Last(type);
        }

        _plain = plain;
        _segments = plain.Split('.');
        _constructor = _segments is [.., _, _] && _segments[^1] == _segments[^2];
    }

    /// <summary>The name without its parameters, as given otherwise.</summary>
    internal string Text { get; }

    /// <summary>Whether it can be a full name: a namespace or a type before the last segment.</summary>
    internal bool Dotted => _segments.Length > 1;

    /// <summary>
    /// What to search for, one after another until a symbol fits. The server's search lists a constructor
    /// (Ns.Type.Type) and an explicit interface member (Ns.Type.Ns.IFace.Member) only among its type's members.
    /// </summary>
    internal IEnumerable<string> Searches()
    {
        yield return _plain;
        if (_constructor)
        {
            yield return Prefix(_segments.Length - 1);
        }
        else if (_segments.Length > 4 && _segments[^2] is ['I', >= 'A' and <= 'Z', ..])
        {
            for (
                var count = _segments.Length - 3;
                count >= Math.Max(2, _segments.Length - 2 - ExplicitSearches);
                count--
            )
            {
                yield return Prefix(count);
            }
        }
    }

    private string Prefix(int segments) => string.Join('.', _segments.Take(segments));

    /// <summary>Whether it names the symbol with this full name and own name (.ctor, Ns.IFace.Member, or the last segment).</summary>
    internal Fit Of(string qualified, string name)
    {
        var full = Plain(qualified);
        var own = Plain(name);
        var declared = full;
        if (own is ".ctor" or ".cctor")
        {
            if (!_constructor)
            {
                return Fit.None;
            }
        }
        else if (own.Contains('.', StringComparison.Ordinal) && full.EndsWith("." + own, StringComparison.Ordinal))
        {
            // an explicit interface member is its type's: Ns.Type.Ns.IFace.Member is Ns.Type.Member
            declared = full[..^own.Length] + Last(own);
        }
        else if (own.Length > 0 && own != _segments[^1])
        {
            // an accessor (Ns.Type.Property.get is get_Property), or something the search found by a part of its name
            return Fit.None;
        }

        if (Unparametrized(qualified) == Text)
        {
            return Fit.Exact;
        }

        if (full == _plain || declared == _plain)
        {
            return Fit.Full;
        }

        return declared.EndsWith("." + _plain, StringComparison.Ordinal) ? Fit.Short : Fit.None;
    }

    /// <summary>A name without parameters, type arguments and metadata's arity and nesting marks: Ns.Box`1+Part is Ns.Box.Part.</summary>
    internal static string Plain(string text)
    {
        text = text.Trim();
        if (text.Contains("operator ", StringComparison.Ordinal))
        {
            return Unparametrized(text);
        }

        const string Global = "global::";
        var plain = new System.Text.StringBuilder(text.Length);
        var depth = 0;
        var arity = false;
        foreach (var character in text.StartsWith(Global, StringComparison.Ordinal) ? text[Global.Length..] : text)
        {
            if (character is '(' && depth is 0 && plain.Length > 0)
            {
                break;
            }

            depth += Nesting(character);
            arity = character is '`' || arity && char.IsAsciiDigit(character);
            if (depth is 0 && !arity && character is not '>')
            {
                plain.Append(character is '+' ? '.' : character);
            }
        }

        return plain.ToString().Trim();
    }

    /// <summary>A name without its parameter list, type arguments kept (they may hold a tuple's parentheses).</summary>
    internal static string Unparametrized(string text)
    {
        text = text.Trim();
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' && depth is 0 && i > 0)
            {
                return text[..i].TrimEnd();
            }

            depth += Nesting(text[i]);
        }

        return text;
    }

    private static int Nesting(char character) =>
        character switch
        {
            '<' => 1,
            '>' => -1,
            _ => 0,
        };

    private static string Last(string text) => text[(text.LastIndexOf('.', StringComparison.Ordinal) + 1)..];
}
