using System.Text;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// The rules of a chart's <c>.helmignore</c>. Not Git's: the first rule that matches decides, <c>**</c> is refused,
/// and a <c>!</c> rule leaves out everything it does not match.
/// </summary>
internal sealed class HelmIgnore
{
    private readonly List<Rule> _rules = [];

    public HelmIgnore(byte[]? file)
    {
        foreach (var line in file is null ? [] : Encoding.UTF8.GetString(file).Split('\n'))
        {
            var rule = line.Trim().TrimStart('\uFEFF');
            if (rule.Length is 0 || rule[0] is '#')
            {
                continue;
            }

            if (rule.Contains("**", StringComparison.Ordinal) || !HelmPattern.Valid(rule))
            {
                throw HelmException.Chart($"Helm refuses the rule '{rule}'");
            }

            _rules.Add(Rule.Read(rule));
        }

        // Helm's own rule: dot files among the templates
        _rules.Add(Rule.Read("templates/.?*"));
    }

    /// <summary>Whether a file is left out, itself or with one of its folders.</summary>
    public bool Ignores(string path)
    {
        for (var at = NextSlash(path, 0); at > 0; at = NextSlash(path, at + 1))
        {
            if (Ignores(path[..at], folder: true))
            {
                return true;
            }
        }

        return Ignores(path, folder: false);
    }

    private static int NextSlash(string path, int from)
    {
        var at = path.AsSpan(from).IndexOf('/');
        return at < 0 ? at : from + at;
    }

    private bool Ignores(string path, bool folder)
    {
        foreach (var rule in _rules)
        {
            var applies = (folder || !rule.Folder) && rule.Matches(path);
            if (applies != rule.Negated)
            {
                return true;
            }
        }

        return false;
    }

    private sealed record Rule(string Pattern, bool Negated, bool Folder, bool NameOnly)
    {
        public static Rule Read(string text)
        {
            var negated = text[0] is '!';
            var pattern = negated ? text[1..] : text;
            var folder = pattern is [.., '/'];
            pattern = folder ? pattern[..^1] : pattern;
            return new(pattern.TrimStart('/'), negated, folder, !pattern.Contains('/', StringComparison.Ordinal));
        }

        public bool Matches(string path) =>
            HelmPattern.Matches(Pattern, NameOnly ? path[(path.AsSpan().LastIndexOf('/') + 1)..] : path);
    }
}

/// <summary>Go's path patterns: <c>*</c> and <c>?</c> stop at a slash, <c>[a-z]</c> and <c>[^a-z]</c>, <c>\</c>.</summary>
internal static class HelmPattern
{
    public static bool Valid(string pattern)
    {
        for (var at = 0; at < pattern.Length; )
        {
            if (Next(pattern, ref at, ' ') is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Goes back only to the last star, so the time stays within pattern times text.</summary>
    public static bool Matches(string pattern, string text)
    {
        var (at, star, resume) = (0, -1, 0);
        var position = 0;
        while (position < text.Length)
        {
            if (at < pattern.Length && pattern[at] is '*')
            {
                star = ++at;
                resume = position;
                continue;
            }

            var next = at;
            if (at < pattern.Length && Next(pattern, ref next, text[position]) is true)
            {
                at = next;
                position++;
            }
            else if (star >= 0 && text[resume] is not '/')
            {
                at = star;
                position = ++resume;
            }
            else
            {
                return false;
            }
        }

        return pattern.AsSpan(at).Trim('*').IsEmpty;
    }

    /// <summary>Moves past one element of the pattern: whether it takes the letter, null when it is malformed.</summary>
    private static bool? Next(string pattern, ref int at, char letter)
    {
        var element = pattern[at++];
        switch (element)
        {
            case '*':
                return true;
            case '?':
                return letter is not '/';
            case '\\':
                return at < pattern.Length ? pattern[at++] == letter : null;
            case '[':
                break;
            default:
                return element == letter;
        }

        var negated = at < pattern.Length && pattern[at] is '^';
        at += negated ? 1 : 0;
        var (found, first) = (false, true);
        while (at < pattern.Length && (pattern[at] is not ']' || first))
        {
            first = false;
            if (Letter(pattern, ref at) is not { } low)
            {
                return null;
            }

            var high = low;
            if (at < pattern.Length && pattern[at] is '-')
            {
                at++;
                if (Letter(pattern, ref at) is not { } end)
                {
                    return null;
                }

                high = end;
            }

            found |= letter >= low && letter <= high;
        }

        return at++ < pattern.Length ? found != negated && letter is not '/' : null;
    }

    private static char? Letter(string pattern, ref int at)
    {
        if (at < pattern.Length && pattern[at] is '\\')
        {
            at++;
        }
        else if (at < pattern.Length && pattern[at] is '-' or ']')
        {
            return null;
        }

        return at < pattern.Length ? pattern[at++] : null;
    }
}
