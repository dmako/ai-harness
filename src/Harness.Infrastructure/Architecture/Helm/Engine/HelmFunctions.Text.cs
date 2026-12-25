using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>Functions on text: Sprig's, and the ones it takes from other Go packages, with their peculiarities.</summary>
internal static partial class HelmFunctions
{
    private static void AddText(Dictionary<string, HelmFunction> table)
    {
        table.Add("hello", "", (_, _) => "Hello!");
        table.Add("trim", "s", (_, given) => given.Str(0).Trim());
        table.Add("upper", "s", (_, given) => Cased(given.Str(0)).ToUpperInvariant());
        table.Add("lower", "s", (_, given) => CultureInfo.InvariantCulture.TextInfo.ToLower(Cased(given.Str(0))));
        table.Add("title", "s", (_, given) => Title(Cased(given.Str(0))));
        table.Add("untitle", "s", (_, given) => Untitle(Cased(given.Str(0))));
        table.Add("swapcase", "s", (_, given) => Swap(Cased(given.Str(0))));
        table.Add("camelcase", "s", (_, given) => GoWords.Pascal(Cased(given.Str(0))));
        table.Add("snakecase", "s", (_, given) => GoWords.Lower(Cased(given.Str(0)), '_'));
        table.Add("kebabcase", "s", (_, given) => GoWords.Lower(Cased(given.Str(0)), '-'));
        table.Add(
            "abbrev",
            "is",
            (_, given) => given.Int(0) < 4 ? given[1] : Abbreviate(given.Str(1), 0, given.Int(0))
        );
        table.Add(
            "abbrevboth",
            "iis",
            (_, given) =>
                given.Int(1) < 4 || (given.Int(0) > 0 && given.Int(1) < 7)
                    ? given[2]
                    : Abbreviate(given.Str(2), given.Int(0), given.Int(1))
        );
        table.Add("trunc", "is", (_, given) => Truncate(given.Int(0), given.Str(1)));
        table.Add("substr", "iis", (_, given) => Substring(given.Int(0), given.Int(1), given.Str(2)));
        table.Add("repeat", "is", (frame, given) => Repeat(given.Int(0), given.Str(1), frame.Budget));
        table.Add("trimall", "ss", (_, given) => TrimAll(given.Str(0), given.Str(1)));
        table.Add("trimAll", "ss", (_, given) => TrimAll(given.Str(0), given.Str(1)));
        table.Add("trimSuffix", "ss", (_, given) => given.Str(1).TrimSuffix(given.Str(0)));
        table.Add(
            "trimPrefix",
            "ss",
            (_, given) =>
                given.Str(1).StartsWith(given.Str(0), StringComparison.Ordinal)
                    ? given.Str(1)[given.Str(0).Length..]
                    : given[1]
        );
        table.Add("nospace", "s", (_, given) => NoSpace(given.Str(0)));
        table.Add("initials", "s", (_, given) => Initials(given.Str(0)));
        table.Add("wrap", "is", (frame, given) => Wrap(given.Str(1), given.Int(0), "\n", false, frame.Budget));
        table.Add(
            "wrapWith",
            "iss",
            (frame, given) => Wrap(given.Str(2), given.Int(0), given.Str(1), true, frame.Budget)
        );
        table.Add("contains", "ss", (_, given) => given.Str(1).Contains(given.Str(0), StringComparison.Ordinal));
        table.Add("hasPrefix", "ss", (_, given) => given.Str(1).StartsWith(given.Str(0), StringComparison.Ordinal));
        table.Add("hasSuffix", "ss", (_, given) => given.Str(1).EndsWith(given.Str(0), StringComparison.Ordinal));
        table.Add(
            "quote",
            "a*",
            (frame, given) =>
                string.Join(
                    ' ',
                    given
                        .Where(one => one is not null)
                        .Select(one => GoFormat.Quote(GoFormat.Text(one, frame.Budget), frame.Budget))
                )
        );
        table.Add(
            "squote",
            "a*",
            (frame, given) =>
                string.Join(
                    ' ',
                    given.Where(one => one is not null).Select(one => $"'{GoFormat.Value(one, frame.Budget)}'")
                )
        );
        table.Add(
            "cat",
            "a*",
            (frame, given) =>
                string.Join(' ', given.Where(one => one is not null).Select(one => GoFormat.Value(one, frame.Budget)))
        );
        table.Add("indent", "is", (frame, given) => Indent(given.Int(0), given.Str(1), frame.Budget));
        table.Add("nindent", "is", (frame, given) => "\n" + Indent(given.Int(0), given.Str(1), frame.Budget));
        table.Add("replace", "sss", (frame, given) => Replace(given.Str(2), given.Str(0), given.Str(1), frame.Budget));
        table.Add("plural", "ssi", (_, given) => given.Int(2) is 1 ? given[0] : given[1]);
        table.Add("toString", "a", (frame, given) => GoFormat.Text(given[0], frame.Budget));
        table.Add("sha1sum", "s", (_, given) => Sha1(given.Str(0)));
        table.Add(
            "sha256sum",
            "s",
            (_, given) => Convert.ToHexStringLower(SHA256.HashData(GoText.Encode(given.Str(0))))
        );
        table.Add(
            "sha512sum",
            "s",
            (_, given) => Convert.ToHexStringLower(SHA512.HashData(GoText.Encode(given.Str(0))))
        );
        table.Add(
            "adler32sum",
            "s",
            (_, given) => Adler(GoText.Encode(given.Str(0))).ToString(CultureInfo.InvariantCulture)
        );
        table.Add("b64enc", "s", (frame, given) => Encoded(given.Str(0), frame.Budget));
        table.Add("b64dec", "s", (_, given) => Decoded(given.Str(0)));
        table.Add("b32enc", "s", (frame, given) => Base32(given.Str(0), frame.Budget));
        table.Add("b32dec", "s", (_, given) => FromBase32(given.Str(0)));
        table.Add(
            "splitList",
            "ss",
            (frame, given) => GoTypedList.Strings(Split(given.Str(1), given.Str(0), -1, frame.Budget))
        );
        table.Add("split", "ss", (frame, given) => Numbered(Split(given.Str(1), given.Str(0), -1, frame.Budget)));
        table.Add(
            "splitn",
            "sis",
            (frame, given) => Numbered(Split(given.Str(2), given.Str(0), given.Int(1), frame.Budget))
        );
        table.Add("join", "sa", (frame, given) => Join(given.Str(0), Strings(given[1], frame.Budget), frame.Budget));
        table.Add("toStrings", "a", (frame, given) => Strings(given[0], frame.Budget));

        AddRegex(table);
        AddPaths(table);
    }

    /// <summary>
    /// Regular expressions; only regexMatch answers a bad one with false. The others end the render, as in Helm.
    /// </summary>
    private static void AddRegex(Dictionary<string, HelmFunction> table)
    {
        table.Add("regexMatch", "ss", (frame, given) => Matches(frame, given));
        table.Add("mustRegexMatch", "ss", (frame, given) => Regex(frame, given).IsMatch(given.Str(1)));
        table.AddMust(
            "regexFind",
            "ss",
            (frame, given) => Regex(frame, given).All(given.Str(1), 1) is [var match] ? match.Value : ""
        );
        table.AddMust(
            "regexFindAll",
            "ssi",
            (frame, given) =>
                Regex(frame, given).All(given.Str(1), given.Int(2)) is { Count: > 0 } matches
                    ? GoTypedList.Strings(matches.Select(match => match.Value))
                    : GoTypedList.None("string")
        );
        table.AddMust(
            "regexReplaceAll",
            "sss",
            (frame, given) => Regex(frame, given).Replace(given.Str(1), given.Str(2), literal: false)
        );
        table.AddMust(
            "regexReplaceAllLiteral",
            "sss",
            (frame, given) => Regex(frame, given).Replace(given.Str(1), given.Str(2), literal: true)
        );
        table.AddMust(
            "regexSplit",
            "ssi",
            (frame, given) =>
                given.Int(2) is 0
                    ? GoTypedList.None("string")
                    : GoTypedList.Strings(Regex(frame, given).Split(given.Str(1), given.Int(2)))
        );
        table.Add("regexQuoteMeta", "s", (_, given) => GoRegex.Quote(given.Str(0)));
    }

    private static GoRegex Regex(TemplateRun.Frame frame, object?[] given)
    {
        frame.Budget.Charge(given.Str(0).Length + (long)given.Str(1).Length);
        return GoRegex.Compile(given.Str(0), given.Str(1), frame.Budget);
    }

    private static bool Matches(TemplateRun.Frame frame, object?[] given)
    {
        try
        {
            return Regex(frame, given).IsMatch(given.Str(1));
        }
        catch (HelmException error) when (error.Kind is Harness.Core.Architecture.HelmFailureKinds.Chart)
        {
            return false;
        }
    }

    /// <summary>Paths are cut at slashes; the os functions are those of Linux, wherever harness runs.</summary>
    private static void AddPaths(Dictionary<string, HelmFunction> table)
    {
        foreach (
            var (name, body) in new (string, Func<string, object>)[]
            {
                ("base", GoPaths.Base),
                ("dir", GoPaths.Folder),
                ("clean", GoPaths.Clean),
                ("ext", GoPaths.Extension),
                ("isAbs", path => path is ['/', ..]),
            }
        )
        {
            table.Add(name, "s", (_, given) => body(given.Str(0)));
            table.Add($"os{char.ToUpperInvariant(name[0])}{name[1..]}", "s", (_, given) => body(given.Str(0)));
        }

        table.Add("urlParse", "s", (_, given) => GoPaths.ParseUrl(given.Str(0)));
        table.Add("urlJoin", "m", (_, given) => GoPaths.JoinUrl(given.Map(0)));
    }

    /// <summary>The two letters whose case .NET and Go do not change alike.</summary>
    private static string Cased(string text) =>
        text.AsSpan().ContainsAny('\u0130', '\u0131')
            ? throw HelmException.Unsupported("changing the case of a Turkish i")
            : text;

    private static string Title(string text) =>
        Mapped(
            text,
            (letter, before) => before is not { } last || Separates(last) ? Rune.ToUpperInvariant(letter) : letter
        );

    private static bool Separates(Rune letter) =>
        letter.IsAscii
            ? !char.IsAsciiLetterOrDigit((char)letter.Value) && letter.Value is not '_'
            : !Rune.IsLetter(letter) && !Rune.IsDigit(letter) && Rune.IsWhiteSpace(letter);

    private static string Untitle(string text) =>
        Mapped(
            text,
            (letter, before) =>
                before is not { } last || Rune.IsWhiteSpace(last) ? Rune.ToLowerInvariant(letter) : letter
        );

    /// <summary>Each letter from itself and the one before it.</summary>
    private static string Mapped(string text, Func<Rune, Rune?, Rune> map)
    {
        var result = new StringBuilder(text.Length);
        Rune? before = null;
        foreach (var letter in Runes(text))
        {
            result.Append(map(letter, before));
            before = letter;
        }

        return result.ToString();
    }

    private static Rune[] Runes(string text) =>
        GoText.Valid(text)
            ? text.EnumerateRunes().ToArray()
            : throw HelmException.Unsupported("changing letters of text that is not UTF-8");

    private static string Swap(string text) =>
        Mapped(
            text,
            (letter, _) => Rune.IsUpper(letter) ? Rune.ToLowerInvariant(letter) : Rune.ToUpperInvariant(letter)
        );

    private static string Truncate(long count, string text)
    {
        var length = GoText.Length(text);
        if (count < 0)
        {
            return length + count > 0 ? GoText.Slice(text, length + count, length) : text;
        }

        return length > count ? GoText.Slice(text, 0, count) : text;
    }

    private static string Substring(long start, long end, string text)
    {
        var length = GoText.Length(text);
        if (start < 0)
        {
            return GoText.Slice(text, 0, end);
        }

        return GoText.Slice(text, start, end < 0 || end > length ? length : end);
    }

    internal static string Repeat(long count, string text, HelmBudget budget)
    {
        if (count < 0)
        {
            throw Bad("strings: negative Repeat count");
        }

        if (text.Length is 0)
        {
            return "";
        }

        budget.Charge(count > budget.Limits.Work ? long.MaxValue : count * text.Length);
        return new StringBuilder(text.Length * (int)count).Insert(0, text, (int)count).ToString();
    }

    private static string TrimAll(string letters, string text) =>
        letters.AsSpan().ContainsAnyInRange('\uD800', '\uDFFF')
            ? throw HelmException.Unsupported("trimming letters outside the basic plane")
            : text.AsSpan().Trim(letters).ToString();

    /// <summary>The bytes of a text as letters: some of Sprig's functions take each byte for one.</summary>
    private static string Bytewise(string text) =>
        Ascii.IsValid(text) ? text : Encoding.Latin1.GetString(GoText.Encode(text));

    private static string FromBytes(string bytes) =>
        Ascii.IsValid(bytes) ? bytes : GoText.Decode(Encoding.Latin1.GetBytes(bytes));

    private static string NoSpace(string text)
    {
        var bytes = Bytewise(text);
        var kept = string.Concat(bytes.Where(letter => !char.IsWhiteSpace(letter)));
        return kept.Length == bytes.Length ? text : kept;
    }

    private static string Initials(string text)
    {
        var result = new StringBuilder();
        var gap = true;
        foreach (var letter in Bytewise(text))
        {
            if (char.IsWhiteSpace(letter))
            {
                gap = true;
            }
            else if (gap)
            {
                result.Append(letter);
                gap = false;
            }
        }

        return result.ToString();
    }

    private static string Abbreviate(string text, long offset, long width)
    {
        var bytes = Bytewise(text);
        if (bytes.Length <= width)
        {
            return text;
        }

        var size = (int)width;
        var start = (int)Math.Clamp(offset, int.MinValue, bytes.Length);
        if (bytes.Length - start < size - 3)
        {
            start = bytes.Length - (size - 3);
        }

        if (start <= 4)
        {
            return FromBytes(bytes[..(size - 3)]) + "...";
        }

        return start + size - 3 < bytes.Length
            ? "..." + Abbreviate(FromBytes(bytes[start..]), 0, size - 3)
            : "..." + FromBytes(bytes[^(size - 3)..]);
    }

    private static string Wrap(string text, long width, string line, bool cuts, HelmBudget budget)
    {
        var bytes = Bytewise(text);
        line = line.Length is 0 ? "\n" : Bytewise(line);
        var size = (int)Math.Clamp(width, 1, int.MaxValue / 2);
        var result = new StringBuilder();
        var at = 0;
        while (bytes.Length - at > size)
        {
            budget.Charge(size + (long)line.Length);
            if (bytes[at] is ' ')
            {
                at++;
                continue;
            }

            var space = bytes.LastIndexOf(' ', at + size, size + 1, StringComparison.Ordinal);
            var end = space;
            if (space < 0)
            {
                end = cuts ? at + size : bytes.IndexOf(' ', at + size, StringComparison.Ordinal);
                space = cuts ? end - 1 : end;
            }

            if (end < 0)
            {
                result.Append(bytes, at, bytes.Length - at);
                at = bytes.Length;
                break;
            }

            result.Append(bytes, at, end - at).Append(line);
            at = space + 1;
        }

        return FromBytes(result.Append(bytes, at, bytes.Length - at).ToString());
    }

    private static string Indent(long spaces, string text, HelmBudget budget)
    {
        var pad = Repeat(spaces, " ", budget);
        return pad + Replace(text, "\n", "\n" + pad, budget);
    }

    internal static string Replace(string text, string old, string replacement, HelmBudget budget)
    {
        budget.Charge(text.Length);
        if (old.Length is 0)
        {
            var runes = Runes(text);
            budget.Charge((runes.Length + 1L) * replacement.Length);
            return replacement + string.Concat(runes.Select(rune => rune.ToString() + replacement));
        }

        if (replacement.Length > old.Length)
        {
            budget.Charge((long)text.AsSpan().Count(old) * (replacement.Length - old.Length));
        }

        return text.Replace(old, replacement, StringComparison.Ordinal);
    }

    /// <summary>strings.Split and SplitN: without a separator, into letters.</summary>
    internal static List<string> Split(string text, string separator, long count, HelmBudget budget)
    {
        if (count is 0)
        {
            return [];
        }

        budget.Charge(text.Length);
        var most = count < 0 ? int.MaxValue : (int)Math.Min(count, int.MaxValue);
        if (separator.Length > 0)
        {
            budget.Values(Math.Min(text.AsSpan().Count(separator) + 1L, most));
            return [.. text.Split(separator, most)];
        }

        List<string> letters = [];
        var at = 0;
        while (at < text.Length)
        {
            budget.Value();
            var length = char.IsHighSurrogate(text[at]) ? 2 : 1;
            length = letters.Count == most - 1 ? text.Length - at : length;
            letters.Add(text.Substring(at, length));
            at += length;
        }

        return letters;
    }

    private static GoStringMap Numbered(List<string> parts) =>
        new(
            parts.Select(
                (part, at) => KeyValuePair.Create(string.Create(CultureInfo.InvariantCulture, $"_{at}"), (object?)part)
            )
        );

    /// <summary>Sprig's strslice: a list's items as text without the nulls, anything else as the only one.</summary>
    private static GoTypedList Strings(object? value, HelmBudget budget)
    {
        if (value is GoTypedList { Element: "string" } texts)
        {
            return texts;
        }

        var items = GoTypes.Items(value) ?? [value];
        return GoTypedList.Strings(items.Where(item => item is not null).Select(item => GoFormat.Text(item, budget)));
    }

    private static string Join(string separator, List<object?> texts, HelmBudget budget)
    {
        budget.Charge(texts.Sum(text => (long)((string)text!).Length) + (long)separator.Length * texts.Count);
        return string.Join(separator, texts);
    }

    [SuppressMessage(
        "Security",
        "CA5350:Do Not Use Weak Cryptographic Algorithms",
        Justification = "A chart asks for this very hash; it protects nothing in harness."
    )]
    [SuppressMessage("Security", "S4790:Using weak hashing algorithms", Justification = "As above.")]
    private static string Sha1(string text) => Convert.ToHexStringLower(SHA1.HashData(GoText.Encode(text)));

    private static uint Adler(byte[] bytes)
    {
        var (low, high) = (1u, 0u);
        foreach (var one in bytes)
        {
            low = (low + one) % 65521;
            high = (high + low) % 65521;
        }

        return (high << 16) | low;
    }

    private static string Encoded(string text, HelmBudget budget)
    {
        budget.Charge(text.Length * 2L);
        return Convert.ToBase64String(GoText.Encode(text));
    }

    /// <summary>For text that is no base64 Helm gives its error's text, which harness does not follow.</summary>
    private static string Decoded(string text)
    {
        var plain = text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        if (!Base64.IsValid(plain) || plain.AsSpan().ContainsAny(' ', '\t'))
        {
            throw HelmException.Unsupported("b64dec of text that is not valid base64");
        }

        return GoText.Decode(Convert.FromBase64String(plain));
    }

    private const string Letters32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static string Base32(string text, HelmBudget budget)
    {
        budget.Charge(text.Length * 3L);
        var result = new StringBuilder();
        foreach (var block in GoText.Encode(text).Chunk(5))
        {
            var bits = 0UL;
            for (var at = 0; at < 5; at++)
            {
                bits = (bits << 8) | (at < block.Length ? block[at] : 0UL);
            }

            var letters = (block.Length * 8 + 4) / 5;
            for (var at = 0; at < 8; at++)
            {
                result.Append(at < letters ? Letters32[(int)((bits >> (35 - at * 5)) & 31)] : '=');
            }
        }

        return result.ToString();
    }

    private static string FromBase32(string text)
    {
        var plain = text.Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
        var letters = plain.TrimEnd('=');
        if (
            plain.Length % 8 is not 0
            || (letters.Length % 8) is 1 or 3 or 6
            || plain.Length - letters.Length > 6
            || letters.Any(letter => !Letters32.Contains(letter, StringComparison.Ordinal))
        )
        {
            throw HelmException.Unsupported("b32dec of text that is not valid base32");
        }

        var bytes = new List<byte>(letters.Length * 5 / 8);
        var (bits, count) = (0, 0);
        foreach (var letter in letters)
        {
            bits = ((bits << 5) | Letters32.IndexOf(letter, StringComparison.Ordinal)) & 0xFFFF;
            count += 5;
            if (count >= 8)
            {
                count -= 8;
                bytes.Add((byte)(bits >> count));
            }
        }

        return GoText.Decode([.. bytes]);
    }

    private static string Html(string text, HelmBudget budget)
    {
        budget.Charge(text.Length * 5L);
        return text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\0", "\uFFFD", StringComparison.Ordinal)
            .Replace("\"", "&#34;", StringComparison.Ordinal)
            .Replace("'", "&#39;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static string Script(string text, HelmBudget budget)
    {
        budget.Charge(text.Length * 6L);
        var result = new StringBuilder();
        foreach (var rune in Runes(text))
        {
            result.Append(
                rune.Value switch
                {
                    '\\' => @"\\",
                    '\'' => @"\'",
                    '"' => "\\\"",
                    '<' or '>' or '&' or '=' or < ' ' =>
                        $"\\u{rune.Value.ToString("X4", CultureInfo.InvariantCulture)}",
                    >= 0x80 when !GoFormat.Visible(rune) =>
                        $"\\u{rune.Value.ToString("X4", CultureInfo.InvariantCulture)}",
                    _ => rune.ToString(),
                }
            );
        }

        return result.ToString();
    }

    private static string Query(string text, HelmBudget budget)
    {
        budget.Charge(text.Length * 3L);
        return GoPaths.Escape(text, "-_.~", space: "+");
    }
}

/// <summary>Words as github.com/huandu/xstrings cuts them.</summary>
internal static class GoWords
{
    private enum Word
    {
        None,
        Number,
        Upper,
        Alphabet,
        Connector,
        Punctuation,
        Other,
    }

    private static bool Connects(char letter) => letter is '-' or '_' || char.IsWhiteSpace(letter);

    private static bool Letter(char letter) => char.IsLetter(letter);

    /// <summary>The first of the letters the library does not cut like others: Chinese, Japanese and Korean.</summary>
    private const char Ideographs = '\u3400';

    private static void Check(string text)
    {
        if (text.AsSpan().ContainsAnyInRange(Ideographs, '\uFFFF'))
        {
            throw HelmException.Unsupported("cutting words of these letters");
        }
    }

    public static string Pascal(string text)
    {
        Check(text);
        var result = new StringBuilder(text.Length);
        var at = 0;
        while (at < text.Length && Connects(text[at]))
        {
            result.Append(text[at++]);
        }

        if (at == text.Length)
        {
            // the last connector is written twice by the library
            return text.Length > 0 ? result.Append(text[^1]).ToString() : "";
        }

        var upper = char.IsUpper(text[at]);
        var letter = char.ToUpperInvariant(text[at++]);
        for (; at < text.Length; at++)
        {
            var before = letter;
            letter = text[at];
            if (Connects(letter) && Connects(before))
            {
                result.Append(before);
                continue;
            }

            if (Connects(before))
            {
                upper = char.IsUpper(letter);
                letter = char.ToUpperInvariant(letter);
                continue;
            }

            if (upper)
            {
                if (char.IsUpper(letter))
                {
                    letter = char.ToLowerInvariant(letter);
                }
                else
                {
                    upper = false;
                }
            }

            result.Append(before);
        }

        return result.Append(letter).ToString();
    }

    public static string Lower(string text, char connector)
    {
        Check(text);
        if (text.Length is 0)
        {
            return "";
        }

        var result = new StringBuilder(text.Length + 8);
        var at = 0;
        var (kind, word) = Next(text, ref at);
        while (at < text.Length)
        {
            if (kind is not Word.Connector)
            {
                Write(result, kind, word, connector);
            }

            var (before, last) = (kind, word);
            (kind, word) = Next(text, ref at);
            switch (before)
            {
                case Word.Number:
                    Rest(text, ref at, ref kind, ref word, result, connector);
                    break;
                case Word.Connector:
                    Write(result, before, last, connector);
                    break;
                case Word.Punctuation:
                    break;
                default:
                    Letters(text, ref at, ref kind, ref word, result, connector);
                    break;
            }
        }

        Write(result, kind, word, connector);
        return result.ToString();
    }

    /// <summary>Letters and digits after a number stay with it.</summary>
    private static void Rest(
        string text,
        ref int at,
        ref Word kind,
        ref string word,
        StringBuilder result,
        char connector
    )
    {
        while (kind is Word.Alphabet or Word.Number)
        {
            Write(result, kind, word, connector);
            (kind, word) = Next(text, ref at);
        }

        if (kind is not (Word.None or Word.Punctuation or Word.Connector))
        {
            result.Append(connector);
        }
    }

    private static void Letters(
        string text,
        ref int at,
        ref Word kind,
        ref string word,
        StringBuilder result,
        char connector
    )
    {
        if (kind is not Word.Number)
        {
            if (kind is not (Word.Connector or Word.Punctuation))
            {
                result.Append(connector);
            }

            return;
        }

        if (at == text.Length)
        {
            return;
        }

        var number = word;
        (kind, word) = Next(text, ref at);
        if (kind is not Word.Alphabet)
        {
            Write(result, Word.Number, number, connector);
            if (kind is not (Word.Connector or Word.Punctuation))
            {
                result.Append(connector);
            }

            return;
        }

        result.Append(connector);
        Write(result, Word.Number, number, connector);
        Rest(text, ref at, ref kind, ref word, result, connector);
    }

    private static (Word Kind, string Text) Next(string text, ref int at)
    {
        if (at == text.Length)
        {
            return (Word.None, "");
        }

        var start = at;
        var first = text[at++];
        var kind = Kind(first);
        if (kind is Word.Upper && at < text.Length && Letter(text[at]))
        {
            if (char.IsUpper(text[at]))
            {
                while (at < text.Length && char.IsUpper(text[at]))
                {
                    at++;
                }

                // the last capital begins the next word
                at -= at < text.Length && Letter(text[at]) ? 1 : 0;
            }
            else
            {
                kind = Word.Upper;
                while (at < text.Length && Kind(text[at]) is Word.Alphabet)
                {
                    at++;
                }
            }
        }
        else if (kind is not Word.Upper)
        {
            while (at < text.Length && Kind(text[at]) == kind)
            {
                at++;
            }
        }

        return (kind, text[start..at]);
    }

    private static Word Kind(char letter) =>
        letter switch
        {
            _ when Connects(letter) => Word.Connector,
            _ when char.IsPunctuation(letter) => Word.Punctuation,
            _ when char.IsUpper(letter) => Word.Upper,
            _ when Letter(letter) => Word.Alphabet,
            _ when char.IsNumber(letter) => Word.Number,
            _ => Word.Other,
        };

    private static void Write(StringBuilder result, Word kind, string text, char connector)
    {
        if (kind is not (Word.Upper or Word.Connector))
        {
            result.Append(text);
            return;
        }

        foreach (var letter in text)
        {
            result.Append(Connects(letter) ? connector : char.ToLowerInvariant(letter));
        }
    }
}
