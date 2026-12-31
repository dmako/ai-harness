namespace Harness.Ui.Highlighting;

/// <summary>Reads what starts at the position when it is something of its own; false when it is not.</summary>
internal delegate bool CodeReader(ref CodeLine line, ref CodeState? state);

/// <summary>Text of one colour between two marks: a string or a block comment.</summary>
internal sealed class Delimited(string open, string close, TokenKind kind) : CodeContext
{
    public string OpenMark { get; } = open;

    /// <summary>The character that makes the next one ordinary; NUL for none.</summary>
    public char Escape { get; init; }

    /// <summary>Whether the closing mark written twice stands for itself.</summary>
    public bool Doubled { get; init; }

    /// <summary>The character code inside the text may start with; NUL for none.</summary>
    public char HoleMark { get; init; }

    public CodeReader? Hole { get; init; }

    /// <summary>Reads the text from its opening mark.</summary>
    public CodeState? Open(ref CodeLine line, CodeState? state)
    {
        if (!CodeState.TryPush(ref state, this))
        {
            line.Take(OpenMark.Length, kind);
            return state;
        }
        return Read(ref line, state!, OpenMark.Length);
    }

    public override CodeState? Read(ref CodeLine line, CodeState? state) => Read(ref line, state!, 0);

    private CodeState? Read(ref CodeLine line, CodeState state, int from)
    {
        var rest = line.Rest;
        var i = from;
        while (i < rest.Length)
        {
            var c = rest[i];
            if (Escape != 0 && c == Escape)
            {
                i += 2;
            }
            else if (c == close[0] && rest[i..].StartsWith(close, StringComparison.Ordinal))
            {
                i += close.Length;
                if (!Doubled || !rest[i..].StartsWith(close, StringComparison.Ordinal))
                {
                    line.Take(i, kind);
                    return state.Outer;
                }
                i += close.Length;
            }
            else if (HoleMark != 0 && c == HoleMark)
            {
                line.Take(i, kind);
                CodeState? after = state;
                if (Hole!(ref line, ref after))
                {
                    return after;
                }
                rest = line.Rest;
                i = 1;
            }
            else
            {
                i++;
            }
        }
        line.TakeRest(kind);
        return state;
    }
}

/// <summary>
/// Code of a language up to the state's <see cref="CodeState.End"/>: the hole of a string, or brackets, which are
/// followed so that a closing one inside does not end the hole.
/// </summary>
internal sealed class Nested(CodeLanguage language, string brackets) : CodeContext
{
    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        if (line.StartsWith(state!.End))
        {
            line.Take(state.End.Length);
            return state.Outer;
        }
        return Open(ref line, ref state) ? state : language.Read(ref line, state);
    }

    /// <summary>Enters a bracket at the position; false when there is none to follow.</summary>
    public bool Open(ref CodeLine line, ref CodeState? state)
    {
        var at = brackets.IndexOf(line.Current, StringComparison.Ordinal);
        if (at < 0)
        {
            return false;
        }
        CodeState.TryPush(
            ref state,
            this,
            brackets[at] switch
            {
                '(' => ")",
                '[' => "]",
                _ => "}",
            }
        );
        line.Take(1);
        return true;
    }
}
