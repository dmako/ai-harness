using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Harness.Infrastructure.Architecture.Helm.Engine;

/// <summary>
/// The patterns of <c>.Files.Glob</c>: <c>*</c> and <c>?</c> stop at a slash, <c>**</c> does not, <c>[a-z]</c>,
/// <c>[!a-z]</c>, <c>{a,b}</c> and <c>\</c>.
/// </summary>
internal static class HelmGlob
{
    private const int MaxPattern = 1000;

    /// <summary>A pattern for whole paths, or null when Helm could not read it either.</summary>
    public static Regex? Compile(string pattern, HelmBudget budget)
    {
        if (pattern.Length > MaxPattern)
        {
            throw HelmException.Unsupported("a file pattern this long");
        }

        var text = new StringBuilder(@"\A(?:");
        var depth = 0;
        var at = -1;
        while (++at < pattern.Length)
        {
            switch (pattern[at])
            {
                case '*':
                    var both = at + 1 < pattern.Length && pattern[at + 1] is '*';
                    while (at + 1 < pattern.Length && pattern[at + 1] is '*')
                    {
                        at++;
                    }

                    text.Append(both ? @"[\s\S]*" : "[^/]*");
                    break;
                case '?':
                    text.Append("[^/]");
                    break;
                case '{':
                    depth++;
                    text.Append("(?:");
                    break;
                case '}' when depth > 0:
                    depth--;
                    text.Append(')');
                    break;
                case ',' when depth > 0:
                    text.Append('|');
                    break;
                case '[':
                    if (Class(pattern, ref at) is not { } letters)
                    {
                        return null;
                    }

                    text.Append(letters);
                    break;
                case '\\':
                    at++;
                    if (at >= pattern.Length)
                    {
                        return null;
                    }

                    text.Append(Code(pattern[at]));
                    break;
                default:
                    text.Append(Code(pattern[at]));
                    break;
            }
        }

        return depth > 0
            ? null
            : new(
                text.Append(@")\z").ToString(),
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                budget.Left()
            );
    }

    /// <summary>A range, [a-z], or a set of letters, [abc]; gobwas/glob takes no mix of the two.</summary>
    private static string? Class(string pattern, ref int at)
    {
        var end = pattern.IndexOf(']', at, StringComparison.Ordinal);
        if (end < 0)
        {
            return null;
        }

        var inner = pattern[(at + 1)..end];
        at = end;
        var negative = inner is ['!', ..];
        inner = negative ? inner[1..] : inner;
        if (inner.Length is 0 || inner.Contains('\\', StringComparison.Ordinal))
        {
            throw HelmException.Unsupported("this set of letters in a file pattern");
        }

        var open = negative ? "[^" : "[";
        if (inner is [var low, '-', var high])
        {
            return low <= high ? $"{open}{Code(low)}-{Code(high)}]" : null;
        }

        return inner.Contains('-', StringComparison.Ordinal)
            ? throw HelmException.Unsupported("this set of letters in a file pattern")
            : $"{open}{string.Concat(inner.Select(Code))}]";
    }

    private static string Code(char letter) => string.Create(CultureInfo.InvariantCulture, $"\\u{(int)letter:X4}");
}
