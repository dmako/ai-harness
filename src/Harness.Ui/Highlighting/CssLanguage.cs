namespace Harness.Ui.Highlighting;

/// <summary>
/// CSS and, with line comments, variables and interpolation, SCSS. A word is a property when a colon and a value
/// follow it, and a selector otherwise; what follows a property or an at-rule is read as values up to <c>; { }</c>.
/// </summary>
internal sealed class CssLanguage : CodeLanguage
{
    private readonly Value _value;

    public CssLanguage(bool scss = false)
    {
        Delimited[] blocks =
        [
            new("/*", "*/", TokenKind.Comment),
            new("\"", "\"", TokenKind.String) { Escape = '\\', EndsWithLine = true },
            new("'", "'", TokenKind.String) { Escape = '\\', EndsWithLine = true },
        ];
        Blocks = blocks;
        _value = new(new Values(scss) { Blocks = blocks });
    }

    protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
    {
        if (_value.Words.ReadCommon(ref line, ref state))
        {
            return true;
        }
        // the 50% of keyframes
        if (char.IsAsciiDigit(line.Current))
        {
            state = _value.Words.Read(ref line, state);
            return true;
        }
        if (line.Current is '@')
        {
            line.Take(1 + line.Count(IsName, 1), TokenKind.Keyword);
            CodeState.TryPush(ref state, _value);
            return true;
        }
        var variable = line.Current is '$' ? 1 : 0;
        if (!IsName(line.Peek(variable)))
        {
            return false;
        }
        var length = variable + line.Count(IsName, variable);
        if (IsProperty(ref line, length))
        {
            line.Take(length, TokenKind.Key);
            line.TakeBlanks();
            line.Take(1);
            CodeState.TryPush(ref state, _value);
        }
        else
        {
            line.Take(length, variable == 1 ? TokenKind.Key : TokenKind.Keyword);
        }
        return true;
    }

    private static bool IsName(char c) => IsWord(c) || c is '-';

    /// <summary>
    /// A declaration starts the line or follows a <c>{ ; }</c>, and unlike <c>a:hover {</c> ends in <c>;</c> or
    /// <c>}</c>, or has a blank after its colon.
    /// </summary>
    private static bool IsProperty(ref CodeLine line, int length)
    {
        if (line.Previous is not ('\0' or '{' or ';' or '}'))
        {
            return false;
        }
        var after = line.Rest[length..].TrimStart();
        if (after.IsEmpty || after[0] is not ':')
        {
            return false;
        }
        after = after[1..];
        // SCSS's nested properties: font: {
        if (after.TrimStart() is ['{', ..])
        {
            return true;
        }
        var end = after.IndexOfAny('{', ';', '}');
        return end < 0
            ? after.IsEmpty || char.IsWhiteSpace(after[0])
            // #{ interpolates
            : after[end] is not '{' || (end > 0 && after[end - 1] is '#');
    }

    /// <summary>The values after a property or an at-rule.</summary>
    private sealed class Value(Values words) : CodeContext
    {
        public Values Words { get; } = words;

        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            switch (line.Current)
            {
                case ';':
                    line.Take(1);
                    return state!.Outer;
                case '{' or '}':
                    return state!.Outer;
                default:
                    return Words.Read(ref line, state);
            }
        }
    }

    private sealed class Values : CodeLanguage
    {
        private readonly bool _scss;
        private readonly Nested _interpolation;

        public Values(bool scss)
        {
            _scss = scss;
            _interpolation = new(this, "{");
        }

        /// <summary>What may stand among selectors as well as among values.</summary>
        public bool ReadCommon(ref CodeLine line, ref CodeState? state)
        {
            switch (line.Current)
            {
                // url(http://…) is no comment
                case '/' when _scss && line.Peek(1) is '/' && line.Peek(-1) is not ':':
                    line.TakeRest(TokenKind.Comment);
                    return true;
                case '#' when _scss && line.Peek(1) is '{' && CodeState.TryPush(ref state, _interpolation, "}"):
                    line.Take(2);
                    return true;
                case '!':
                    line.Take(1 + line.Count(IsName, 1), TokenKind.Keyword);
                    return true;
                default:
                    return false;
            }
        }

        protected override bool ReadOwn(ref CodeLine line, ref CodeState? state)
        {
            if (ReadCommon(ref line, ref state))
            {
                return true;
            }
            var c = line.Current;
            if (c is '#')
            {
                line.Take(1 + line.Count(IsWord, 1), TokenKind.Number);
            }
            else if (c is '$' || (c is '-' && line.Peek(1) is '-'))
            {
                line.Take(1 + line.Count(IsName, 1), TokenKind.Key);
            }
            else if (char.IsAsciiDigit(c) || (c is '-' or '.' && char.IsAsciiDigit(line.Peek(1))))
            {
                ReadNumber(ref line);
                if (line.Current is '%')
                {
                    line.Take(1, TokenKind.Number);
                }
            }
            else if (IsName(c))
            {
                line.Take(line.Count(IsName));
            }
            else
            {
                return false;
            }
            return true;
        }
    }
}
