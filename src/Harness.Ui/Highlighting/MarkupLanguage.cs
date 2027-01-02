namespace Harness.Ui.Highlighting;

/// <summary>XML, and HTML with its elements whose text is not markup.</summary>
internal sealed class MarkupLanguage : CodeLanguage
{
    private static readonly Delimited Comment = new("<!--", "-->", TokenKind.Comment);
    private static readonly Delimited Characters = new("<![CDATA[", "]]>", TokenKind.String);
    private static readonly Delimited Declaration = new("<!", ">", TokenKind.Keyword);
    private static readonly Tag Tags = new(null);
    private readonly (string End, Tag Tag)[] _rawElements;

    /// <param name="rawElements">
    /// The elements whose text goes on to their closing tag, whatever is in it, and the language it is in.
    /// </param>
    public MarkupLanguage(params (string Name, CodeLanguage Code)[] rawElements) =>
        _rawElements = [.. rawElements.Select(element => ("</" + element.Name, new Tag(new RawText(element.Code))))];

    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        var tag = line.Rest.IndexOf('<');
        if (tag != 0)
        {
            line.Take(tag < 0 ? line.Rest.Length : tag);
            return state;
        }
        foreach (var block in (ReadOnlySpan<Delimited>)[Comment, Characters])
        {
            if (line.StartsWith(block.OpenMark))
            {
                return block.Open(ref line, state);
            }
        }
        if (line.Peek(1) is '!' && char.IsLetter(line.Peek(2)))
        {
            return Declaration.Open(ref line, state);
        }
        var name = line.Peek(1) is '/' or '?' ? 2 : 1;
        if (!char.IsLetter(line.Peek(name)) && line.Peek(name) is not '_')
        {
            line.Take(1);
            return state;
        }
        line.Take(name);
        var length = line.Count(IsName);
        var (end, context) = name == 1 ? Element(line.Rest[..length]) : ("", Tags);
        line.Take(length, TokenKind.Key);
        CodeState.TryPush(ref state, context, end);
        return state;
    }

    private static bool IsName(char c) =>
        !char.IsWhiteSpace(c) && c is not ('=' or '/' or '>' or '<' or '"' or '\'' or '?');

    private (string End, Tag Tag) Element(ReadOnlySpan<char> name)
    {
        foreach (var element in _rawElements)
        {
            if (name.Equals(element.End.AsSpan(2), StringComparison.OrdinalIgnoreCase))
            {
                return element;
            }
        }
        return ("", Tags);
    }

    /// <summary>A tag after its name; the state's end is what ends the element's text when it is raw.</summary>
    private sealed class Tag(RawText? raw) : CodeContext
    {
        private static readonly Delimited Double = new("\"", "\"", TokenKind.String);
        private static readonly Delimited Single = new("'", "'", TokenKind.String);

        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            switch (line.Current)
            {
                case '>':
                    line.Take(1);
                    var end = state!.End;
                    state = state.Outer;
                    if (raw is not null)
                    {
                        CodeState.TryPush(ref state, raw, end);
                    }
                    return state;
                // the tag was never closed
                case '<':
                    return state!.Outer;
                case '"':
                    return Double.Open(ref line, state);
                case '\'':
                    return Single.Open(ref line, state);
                case var c when IsName(c):
                    line.Take(line.Count(IsName), line.Previous is '=' ? TokenKind.String : TokenKind.Keyword);
                    return state;
                default:
                    line.Take(1);
                    return state;
            }
        }
    }

    /// <summary>The text of a script or a style, up to its closing tag, which ends it wherever it stands.</summary>
    private sealed class RawText(CodeLanguage code) : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var end = line.Rest.IndexOf(state!.End, StringComparison.OrdinalIgnoreCase);
            var inner = code.ReadPart(ref line, end < 0 ? line.Rest.Length : end, state.Inner);
            return end < 0 ? state.With(inner) : state.Outer;
        }
    }
}
