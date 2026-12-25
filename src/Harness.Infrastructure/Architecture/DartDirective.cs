namespace Harness.Infrastructure.Architecture;

internal enum DartDirectiveKind
{
    Import,
    Export,
    Part,
    PartOf,
}

/// <summary>
/// A directive of a Dart file with the URIs it names (more than one with conditional imports; none for
/// <c>part of</c> a library's name) and its line.
/// </summary>
internal sealed record DartDirective(DartDirectiveKind Kind, IReadOnlyList<string> Uris, int Line)
{
    /// <summary>The file's directives; Dart allows them only before the first declaration, where reading stops.</summary>
    public static IReadOnlyList<DartDirective> Read(string text)
    {
        List<DartDirective> directives = [];
        var scanner = new Scanner(text);
        while (true)
        {
            scanner.SkipTrivia();
            if (scanner.TrySkip('@'))
            {
                scanner.SkipAnnotation();
                continue;
            }

            var line = scanner.Line;
            var word = scanner.Word();
            if (
                word is not ("import" or "export" or "part" or "library")
                || scanner.Rest() is not { } rest
                || word is "import" or "export" && rest.Uris.Count is 0
            )
            {
                return directives;
            }

            DartDirectiveKind? kind = word switch
            {
                "import" => DartDirectiveKind.Import,
                "export" => DartDirectiveKind.Export,
                "part" => rest.First is "of" ? DartDirectiveKind.PartOf : DartDirectiveKind.Part,
                _ => null,
            };
            if (kind is { } directive)
            {
                directives.Add(new(directive, rest.Uris, line));
            }
        }
    }

    /// <summary>Reads the top of a Dart file: words, strings and brackets, past comments and annotations.</summary>
    private sealed class Scanner(string text)
    {
        private int _at = text.StartsWith('\uFEFF', StringComparison.Ordinal) ? 1 : 0;

        public int Line { get; private set; } = 1;

        private char Current => _at < text.Length ? text[_at] : '\0';

        private bool Ended => _at >= text.Length;

        private bool At(string value) => string.CompareOrdinal(text, _at, value, 0, value.Length) is 0;

        private void Advance(int count = 1)
        {
            for (var end = Math.Min(text.Length, _at + count); _at < end; _at++)
            {
                if (text[_at] is '\n')
                {
                    Line++;
                }
            }
        }

        public bool TrySkip(char value)
        {
            if (Ended || Current != value)
            {
                return false;
            }

            Advance();
            return true;
        }

        /// <summary>Skips white space, comments (block comments nest in Dart) and a script's #! line.</summary>
        public void SkipTrivia()
        {
            while (!Ended)
            {
                if (char.IsWhiteSpace(Current))
                {
                    Advance();
                }
                else if (At("//") || At("#!"))
                {
                    var end = text.IndexOf('\n', _at, StringComparison.Ordinal);
                    Advance((end < 0 ? text.Length : end) - _at);
                }
                else if (At("/*"))
                {
                    SkipBlockComment();
                }
                else
                {
                    return;
                }
            }
        }

        private void SkipBlockComment()
        {
            var depth = 0;
            do
            {
                if (At("/*"))
                {
                    depth++;
                    Advance(2);
                }
                else if (At("*/"))
                {
                    depth--;
                    Advance(2);
                }
                else
                {
                    Advance();
                }
            } while (depth > 0 && !Ended);
        }

        /// <summary>The identifier here; "" when there is none.</summary>
        public string Word()
        {
            var start = _at;
            while (char.IsAsciiLetterOrDigit(Current) || Current is '_' or '$')
            {
                Advance();
            }
            return text[start.._at];
        }

        /// <summary>After an @: the annotation's dotted name and its arguments.</summary>
        public void SkipAnnotation()
        {
            do
            {
                Word();
            } while (TrySkip('.'));
            SkipTrivia();
            if (Current is '(')
            {
                SkipBrackets();
            }
        }

        /// <summary>
        /// Reads a directive's rest up to its semicolon: its first word and the strings outside a conditional
        /// import's condition. Null when it is no directive after all.
        /// </summary>
        public (string First, List<string> Uris)? Rest()
        {
            string? first = null;
            List<string> uris = [];
            while (true)
            {
                SkipTrivia();
                switch (Current)
                {
                    case ';':
                        Advance();
                        return (first ?? "", uris);
                    case '\'' or '"':
                        uris.Add(String());
                        first ??= "";
                        break;
                    case '(':
                        SkipBrackets();
                        break;
                    case ',' or '.':
                        Advance();
                        break;
                    default:
                        var word = Word();
                        if (word.Length is 0)
                        {
                            return null;
                        }

                        first ??= word;
                        break;
                }
            }
        }

        /// <summary>Skips the balanced brackets that open here, whatever their strings hold.</summary>
        private void SkipBrackets()
        {
            var depth = 0;
            do
            {
                SkipTrivia();
                switch (Current)
                {
                    case '(':
                        depth++;
                        Advance();
                        break;
                    case ')':
                        depth--;
                        Advance();
                        break;
                    case '\'' or '"':
                        String();
                        break;
                    default:
                        Advance();
                        break;
                }
            } while (depth > 0 && !Ended);
        }

        private string String()
        {
            var quote = Current;
            var delimiter = new string(quote, At(new string(quote, 3)) ? 3 : 1);
            Advance(delimiter.Length);
            var start = _at;
            while (!Ended && !At(delimiter))
            {
                Advance(Current is '\\' ? 2 : 1);
            }

            var value = text[start.._at];
            Advance(delimiter.Length);
            return value;
        }
    }
}
