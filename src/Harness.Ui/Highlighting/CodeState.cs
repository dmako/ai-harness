namespace Harness.Ui.Highlighting;

/// <summary>
/// What a line of code ended inside of: the construct, and the ones around it (a string in the hole of a string). Null
/// is plain code. It never changes and compares by value, so it can be kept and a text continued from it later.
/// </summary>
internal sealed record CodeState
{
    /// <summary>How deep constructs nest; what is deeper is read as plain code, so damaged text cannot grow it.</summary>
    public const int MaxDepth = 32;

    private CodeState(CodeContext context, string end, int size, CodeState? outer)
    {
        Context = context;
        End = end;
        Size = size;
        Outer = outer;
        Depth = (outer?.Depth ?? 0) + 1;
    }

    public CodeContext Context { get; }

    /// <summary>The text that ends the construct, where it differs from one to the next.</summary>
    public string End { get; }

    /// <summary>A number the context needs: an indentation, how many braces open a hole.</summary>
    public int Size { get; }

    public CodeState? Outer { get; }

    /// <summary>The state of another language's code inside the construct: a script of HTML, the shell of RUN.</summary>
    public CodeState? Inner { get; private init; }

    private int Depth { get; }

    public CodeState With(CodeState? inner) => this with { Inner = inner };

    /// <summary>Enters a construct; false, leaving the state alone, when it would be too deep.</summary>
    public static bool TryPush(ref CodeState? state, CodeContext context, string end = "", int size = 0)
    {
        if (state is { Depth: >= MaxDepth })
        {
            return false;
        }
        state = new CodeState(context, end, size, state);
        return true;
    }
}

/// <summary>Reads the code of one construct: a language, or a string, comment or tag of it.</summary>
internal abstract class CodeContext
{
    /// <summary>Whether the construct ends with its line even when nothing closed it (an unfinished string).</summary>
    public bool EndsWithLine { get; init; }

    /// <summary>
    /// Takes the next piece of <paramref name="line"/>, which is not at its end, and returns the state after it. A call
    /// that takes nothing must have changed the state.
    /// </summary>
    public abstract CodeState? Read(ref CodeLine line, CodeState? state);
}
