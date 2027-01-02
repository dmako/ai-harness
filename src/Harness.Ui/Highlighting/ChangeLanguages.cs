namespace Harness.Ui.Highlighting;

/// <summary>
/// Unified diffs. A hunk header says how many lines its hunk has, so a removed <c>-- comment</c> in one is not taken
/// for a file's <c>--- </c> header.
/// </summary>
internal sealed class DiffLanguage : CodeLanguage
{
    private const int MaxLines = 0x7FFF;

    private static readonly string[] Headers =
    [
        "diff ",
        "index ",
        "Index: ",
        "===",
        "--- ",
        "+++ ",
        "new file ",
        "deleted file ",
        "old mode ",
        "new mode ",
        "rename ",
        "copy ",
        "similarity ",
        "dissimilarity ",
        "Binary files ",
    ];

    private readonly Hunk _hunk = new();

    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        if (line.StartsWith("@@"))
        {
            var (old, added) = (Lines(line.Text, '-'), Lines(line.Text, '+'));
            line.TakeRest(TokenKind.Key);
            if (old + added > 0)
            {
                CodeState.TryPush(ref state, _hunk, size: (old << 16) | added);
            }
            return state;
        }
        foreach (var header in Headers)
        {
            if (line.StartsWith(header))
            {
                line.TakeRest(TokenKind.Keyword);
                return state;
            }
        }
        var kind = line.Current switch
        {
            '+' => TokenKind.Added,
            '-' => line.Rest.TrimEnd() is "---" ? TokenKind.Keyword : TokenKind.Removed,
            '\\' => TokenKind.Comment,
            _ => TokenKind.Text,
        };
        line.TakeRest(kind);
        return state;
    }

    /// <summary>The number of lines after the comma of <c>-12,3</c> or <c>+12,3</c>; 1 without a comma.</summary>
    private static int Lines(ReadOnlySpan<char> header, char side)
    {
        var at = header.IndexOf(side);
        if (at < 0)
        {
            return 0;
        }
        var i = at + 1;
        var start = ReadCount(header, ref i);
        if (i == at + 1 || start < 0)
        {
            return 0;
        }
        if (i >= header.Length || header[i] is not ',')
        {
            return 1;
        }
        i++;
        return ReadCount(header, ref i);
    }

    private static int ReadCount(ReadOnlySpan<char> text, ref int at)
    {
        var count = 0;
        while (at < text.Length && char.IsAsciiDigit(text[at]))
        {
            count = Math.Min((count * 10) + (text[at++] - '0'), MaxLines);
        }
        return count;
    }

    /// <summary>A hunk's lines; the state's size holds how many of the old and of the new file are still to come.</summary>
    private sealed class Hunk : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            var (old, added) = (state!.Size >> 16, state.Size & 0xFFFF);
            var kind = TokenKind.Text;
            switch (line.Current)
            {
                case '+':
                    kind = TokenKind.Added;
                    added--;
                    break;
                case '-':
                    kind = TokenKind.Removed;
                    old--;
                    break;
                case ' ':
                    old--;
                    added--;
                    break;
                case '\\':
                    line.TakeRest(TokenKind.Comment);
                    return state;
                default:
                    // the count was wrong: this is no line of the hunk
                    return state.Outer;
            }
            line.TakeRest(kind);
            state = state.Outer;
            if (old > 0 || added > 0)
            {
                CodeState.TryPush(ref state, this, size: (Math.Max(old, 0) << 16) | Math.Max(added, 0));
            }
            return state;
        }
    }
}

/// <summary>
/// The texts git has one edit: a commit message and the list of an interactive rebase. A block named for neither is a
/// rebase list when its first line that is no comment picks a commit.
/// </summary>
internal sealed class GitLanguage(bool? rebase = null) : CodeLanguage
{
    private static readonly string[] Commands =
    [
        "pick",
        "p",
        "reword",
        "r",
        "edit",
        "e",
        "squash",
        "s",
        "fixup",
        "f",
        "drop",
        "d",
        // the ones above name a commit
        "exec",
        "x",
        "break",
        "b",
        "label",
        "l",
        "reset",
        "t",
        "merge",
        "m",
        "update-ref",
        "u",
        "noop",
    ];

    private const int Picking = 12;

    private readonly Body _body = new();
    private readonly Todo _todo = new();

    /// <summary>Before the first line that says something: it is the subject, or the list's first command.</summary>
    public override CodeState? Read(ref CodeLine line, CodeState? state)
    {
        if (line.Current is '#')
        {
            line.TakeRest(TokenKind.Comment);
        }
        else if (line.Rest.IsWhiteSpace())
        {
            line.TakeBlanks();
        }
        else if (rebase ?? PicksACommit(line.Rest.TrimStart()))
        {
            CodeState.TryPush(ref state, _todo);
        }
        else
        {
            line.TakeRest(TokenKind.Key);
            CodeState.TryPush(ref state, _body);
        }
        return state;
    }

    private static bool PicksACommit(ReadOnlySpan<char> text)
    {
        if (text.TrimEnd() is "noop" or "label onto")
        {
            return true;
        }
        var blank = text.IndexOf(' ');
        if (blank <= 0 || CommandAt(text[..blank]) is < 0 or >= Picking)
        {
            return false;
        }
        var hash = text[(blank + 1)..];
        var end = hash.IndexOf(' ');
        return IsHash(end < 0 ? hash.TrimEnd() : hash[..end]);
    }

    private static int CommandAt(ReadOnlySpan<char> word)
    {
        for (var i = 0; i < Commands.Length; i++)
        {
            if (word.SequenceEqual(Commands[i]))
            {
                return i;
            }
        }
        return -1;
    }

    private static bool IsHash(ReadOnlySpan<char> word) =>
        word.Length is >= 4 and <= 64 && word.IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    /// <summary>The message after its subject: comments, trailers and text.</summary>
    private sealed class Body : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            if (line.Position == 0 && line.Current is '#')
            {
                line.TakeRest(TokenKind.Comment);
                return state;
            }
            var trailer = line.Position == 0 ? TrailerLength(line.Rest) : 0;
            line.Take(trailer, TokenKind.Keyword);
            line.TakeRest(TokenKind.Text);
            return state;
        }

        /// <summary>The length of <c>Signed-off-by:</c> and the like; 0 for a line that is text.</summary>
        private static int TrailerLength(ReadOnlySpan<char> text)
        {
            if (text.StartsWith("BREAKING CHANGE:"))
            {
                return "BREAKING CHANGE:".Length;
            }
            var colon = text.IndexOf(':');
            if (colon <= 0 || colon + 1 >= text.Length || text[colon + 1] is not ' ')
            {
                return 0;
            }
            var name = text[..colon];
            foreach (var c in name)
            {
                if (!char.IsAsciiLetter(c) && c is not '-')
                {
                    return 0;
                }
            }
            return name.Contains('-') || name is "Fixes" or "Closes" or "Resolves" or "Refs" or "Link" or "Cc"
                ? colon + 1
                : 0;
        }
    }

    /// <summary>The lines of a rebase list: a command, its commit and that commit's subject.</summary>
    private sealed class Todo : CodeContext
    {
        public override CodeState? Read(ref CodeLine line, CodeState? state)
        {
            if (char.IsWhiteSpace(line.Current))
            {
                line.TakeBlanks();
                return state;
            }
            // merge's # oneline too
            if (line.Current is '#' && line.AfterBlank)
            {
                line.TakeRest(TokenKind.Comment);
                return state;
            }
            var length = line.Count(c => !char.IsWhiteSpace(c));
            var word = line.Rest[..length];
            if (line.Position == line.Indent)
            {
                line.Take(length, CommandAt(word) >= 0 ? TokenKind.Keyword : TokenKind.Text);
            }
            else if (word is "-C" or "-c")
            {
                line.Take(length, TokenKind.Key);
            }
            else if (IsHash(word))
            {
                line.Take(length, TokenKind.Number);
                // the subject, but for merge, whose label and # oneline follow
                if (line.Text[line.Indent] is not 'm')
                {
                    line.TakeRest(TokenKind.Text);
                }
            }
            else
            {
                var command = line.Text[line.Indent..];
                if (command.StartsWith("x ") || command.StartsWith("exec "))
                {
                    line.TakeRest(TokenKind.String);
                }
                else
                {
                    line.Take(length);
                }
            }
            return state;
        }
    }
}
