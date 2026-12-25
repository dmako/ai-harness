using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Clones;

/// <summary>
/// Dart tokens for the clone extractor: kind 'i' identifiers and keywords, 's' strings (with their interpolation)
/// and #symbols, 'n' numbers, 'p' punctuation, 'c' the ? of a null-aware index (a?[i]) and 'a' an annotation's
/// name, its arguments left out. A line is where the token starts.
/// </summary>
internal static class DartLexer
{
    // No >> or >>>: they mostly close nested type arguments, and one > at a time reads both.
    private static readonly string[] Operators =
    [
        "...?",
        "~/=",
        "<<=",
        "...",
        "??=",
        "?..",
        "??",
        "?.",
        "..",
        "=>",
        "==",
        "!=",
        "<=",
        ">=",
        "&&",
        "||",
        "++",
        "--",
        "+=",
        "-=",
        "*=",
        "/=",
        "%=",
        "&=",
        "|=",
        "^=",
        "~/",
        "<<",
    ];

    /// <summary>The operators a class can declare, which a symbol (#==) can name.</summary>
    private static readonly string[] Overloadable =
    [
        "[]=",
        "[]",
        "==",
        "<=",
        ">=",
        "<<",
        ">>>",
        ">>",
        "~/",
        "+",
        "-",
        "*",
        "/",
        "%",
        "~",
        "&",
        "|",
        "^",
        "<",
        ">",
    ];

    internal static List<CodeToken> Tokenize(string source)
    {
        var scanner = new Scanner(source);
        while (!scanner.Done)
        {
            scanner.Next();
        }
        return scanner.Tokens;
    }

    /// <summary>The code inside each <c>${}</c> of a string token, outermost only; none in a raw string.</summary>
    internal static IReadOnlyList<string> Holes(string literal)
    {
        if (!literal.Contains("${", StringComparison.Ordinal))
        {
            return [];
        }

        var scanner = new Scanner(literal);
        scanner.Next();
        return scanner.Interpolated;
    }

    private sealed class Scanner(string source)
    {
        private int _index = source.StartsWith('\uFEFF', StringComparison.Ordinal) ? 1 : 0;
        private int _line = 1;

        private static bool IdentifierStart(char character) =>
            character is not '@' && CloneLexer.IdentifierStart(character);

        private static bool Identifier(char character) => IdentifierStart(character) || char.IsAsciiDigit(character);

        public List<CodeToken> Tokens { get; } = [];

        /// <summary>The interpolated code of the strings read, without what is nested in it.</summary>
        public List<string> Interpolated { get; } = [];

        public bool Done => _index >= source.Length;

        private char Current => At(0);

        private char At(int offset) => _index + offset < source.Length ? source[_index + offset] : '\0';

        private bool Here(string text) => source.AsSpan(_index).StartsWith(text, StringComparison.Ordinal);

        private void Advance(int count = 1)
        {
            for (var end = Math.Min(source.Length, _index + count); _index < end; _index++)
            {
                _line += source[_index] is '\n' ? 1 : 0;
            }
        }

        private void Add(char kind, int start, int line) => Tokens.Add(new(kind, source[start.._index], line));

        public void Next()
        {
            if (char.IsWhiteSpace(Current))
            {
                Advance();
            }
            else if (!SkipComment())
            {
                ReadToken();
            }
        }

        /// <summary>Skips a comment or a script's #! line; false when there is none here.</summary>
        private bool SkipComment()
        {
            if (Here("//") || Tokens.Count is 0 && Here("#!"))
            {
                while (!Done && Current is not '\n')
                {
                    _index++;
                }
                return true;
            }

            if (!Here("/*"))
            {
                return false;
            }

            // Block comments nest in Dart.
            var depth = 0;
            do
            {
                var (step, length) = (Current, At(1)) switch
                {
                    ('/', '*') => (1, 2),
                    ('*', '/') => (-1, 2),
                    _ => (0, 1),
                };
                depth += step;
                Advance(length);
            } while (depth > 0 && !Done);
            return true;
        }

        private void ReadToken()
        {
            var start = _index;
            var line = _line;
            if (StringHere())
            {
                SkipString(Interpolated);
                Add('s', start, line);
            }
            else if (IdentifierStart(Current))
            {
                SkipIdentifier();
                Add('i', start, line);
            }
            else if (char.IsAsciiDigit(Current) || Current is '.' && char.IsAsciiDigit(At(1)))
            {
                SkipNumber();
                Add('n', start, line);
            }
            else if (Current is '#' && SkipSymbol())
            {
                Add('s', start, line);
            }
            else if (Current is '@' && IdentifierStart(At(1)))
            {
                ReadAnnotation();
            }
            else
            {
                // a?[i] is written without a space, unlike a conditional's ? [x] : y; a?[] : b is one too.
                var index = Here("?[") && !Here("?[]");
                _index += index ? 1 : Operators.FirstOrDefault(Here)?.Length ?? 1;
                Add(index ? 'c' : 'p', start, line);
            }
        }

        private bool StringHere() => Current is '"' or '\'' || Current is 'r' && At(1) is '"' or '\'';

        private void SkipIdentifier()
        {
            while (Identifier(Current))
            {
                _index++;
            }
        }

        /// <summary>A number; a dot belongs to it only before a digit, as 24.w(context) calls an extension.</summary>
        private void SkipNumber()
        {
            var hexadecimal = Current is '0' && At(1) is 'x' or 'X';
            while (
                Identifier(Current)
                || Current is '.' && char.IsAsciiDigit(At(1))
                || !hexadecimal && Current is '+' or '-' && source[_index - 1] is 'e' or 'E' && char.IsAsciiDigit(At(1))
            )
            {
                _index++;
            }
        }

        /// <summary>#name, #library.name or an operator's symbol such as #==; false for a # that is none.</summary>
        private bool SkipSymbol()
        {
            var start = _index++;
            if (IdentifierStart(Current))
            {
                do
                {
                    SkipIdentifier();
                } while (Current is '.' && IdentifierStart(At(1)) && ++_index > 0);
                return true;
            }

            var operation = Overloadable.FirstOrDefault(Here);
            _index = operation is null ? start : _index + operation.Length;
            return operation is not null;
        }

        /// <summary>
        /// An annotation as one token. Its arguments, which follow without a space (<c>@Meta (a, b) f()</c> returns
        /// a record), are read and dropped.
        /// </summary>
        private void ReadAnnotation()
        {
            var start = _index++;
            var line = _line;
            do
            {
                SkipIdentifier();
            } while (Current is '.' && IdentifierStart(At(1)) && ++_index > 0);
            Add('a', start, line);
            var kept = Tokens.Count;
            if (Current is '<')
            {
                SkipBalanced("<", ">");
            }

            if (Current is '(')
            {
                SkipBalanced("(", ")");
            }

            Tokens.RemoveRange(kept, Tokens.Count - kept);
        }

        private void SkipBalanced(string open, string close)
        {
            var depth = 0;
            do
            {
                var count = Tokens.Count;
                Next();
                if (Tokens.Count > count && Tokens[count].Kind is 'p')
                {
                    depth += Tokens[count].Text == open ? 1 : 0;
                    depth -= Tokens[count].Text == close ? 1 : 0;
                }
            } while (depth > 0 && !Done);
        }

        /// <summary>
        /// Reads past a string: raw or not, in either quote, single or tripled. A single-line one also stops before
        /// a line break, left for the whitespace step. The code of its ${} goes to <paramref name="holes"/>.
        /// </summary>
        private void SkipString(List<string>? holes)
        {
            var raw = Current is 'r';
            _index += raw ? 1 : 0;
            var quote = Current;
            var delimiter = At(1) == quote && At(2) == quote ? new string(quote, 3) : quote.ToString();
            _index += delimiter.Length;
            while (!Done)
            {
                if (Here(delimiter))
                {
                    _index += delimiter.Length;
                    return;
                }

                if (delimiter.Length is 1 && Current is '\n')
                {
                    return;
                }

                if (!raw && Here("${"))
                {
                    var start = _index + 2;
                    SkipHole();
                    holes?.Add(source[start..Math.Max(start, _index - 1)]);
                    continue;
                }

                Advance(!raw && Current is '\\' ? 2 : 1);
            }
        }

        /// <summary>Reads past an interpolation, from its $ to its }, with the strings and braces inside.</summary>
        private void SkipHole()
        {
            _index += 2;
            var depth = 1;
            while (!Done && depth > 0)
            {
                if (StringHere())
                {
                    SkipString(null);
                }
                else if (IdentifierStart(Current))
                {
                    SkipIdentifier();
                }
                else if (!SkipComment())
                {
                    depth += Current switch
                    {
                        '{' => 1,
                        '}' => -1,
                        _ => 0,
                    };
                    Advance();
                }
            }
        }
    }
}
