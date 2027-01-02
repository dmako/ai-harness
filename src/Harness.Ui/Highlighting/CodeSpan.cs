namespace Harness.Ui.Highlighting;

/// <summary>What a piece of code is; <see cref="CodePalette"/> has the colour of each.</summary>
internal enum TokenKind
{
    /// <summary>Everything without a colour of its own.</summary>
    Text,
    Comment,
    String,
    Number,

    /// <summary>Keywords and constants, and the attribute names of markup.</summary>
    Keyword,

    /// <summary>Keys, tags, variables and command options.</summary>
    Key,

    /// <summary>A line a diff adds.</summary>
    Added,

    /// <summary>A line a diff takes away.</summary>
    Removed,

    /// <summary>No code: the number before a line.</summary>
    LineNumber,

    /// <summary>No code: the number and the mark before a line that is meant.</summary>
    FocusedLine,
}

/// <summary>A piece of a line of one kind.</summary>
internal readonly record struct CodeSpan(int Start, int Length, TokenKind Kind);
