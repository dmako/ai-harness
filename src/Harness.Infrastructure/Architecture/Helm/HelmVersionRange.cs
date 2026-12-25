using System.Text.RegularExpressions;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// A version range as Helm reads it in a dependency: comparisons joined by a comma or a space, alternatives by
/// <c>||</c>. Unlike npm's, it takes <c>!=</c>, <c>&gt;=1.20-0</c>, and a pre-release for any comparison that names one.
/// </summary>
internal sealed partial class HelmVersionRange
{
    private const int MaxLength = 256;

    private readonly List<List<Comparison>> _alternatives;

    private HelmVersionRange(List<List<Comparison>> alternatives) => _alternatives = alternatives;

    /// <summary>The range, or null when Helm could not read it either.</summary>
    public static HelmVersionRange? Parse(string text)
    {
        if (text.Length > MaxLength)
        {
            return null;
        }

        List<List<Comparison>> alternatives = [];
        foreach (var alternative in text.Split("||"))
        {
            var rest = Hyphen().Replace(alternative, ">=$1 <=$2");
            List<Comparison> comparisons = [];
            var at = 0;
            while (at < rest.Length)
            {
                if (char.IsWhiteSpace(rest[at]) || rest[at] is ',')
                {
                    at++;
                    continue;
                }

                var match = Comparer().Match(rest, at);
                if (!match.Success || Comparison.Read(match) is not { } comparison)
                {
                    return null;
                }

                comparisons.Add(comparison);
                at += match.Length;
            }

            if (comparisons.Count is 0)
            {
                return null;
            }

            alternatives.Add(comparisons);
        }

        return new(alternatives);
    }

    public bool Contains(NpmVersion version) =>
        _alternatives.Exists(comparisons =>
        {
            var prerelease = !version.IsPrerelease || comparisons.Exists(one => one.Version.IsPrerelease);
            return prerelease && comparisons.TrueForAll(one => one.Test(version));
        });

    /// <summary>Whether a chart's version fits a declared range; false when either cannot be read, as in Helm.</summary>
    public static bool Fits(string range, string version) =>
        NpmVersion.Parse(Complete(version), loose: true) is { } parsed && Parse(range)?.Contains(parsed) is true;

    /// <summary>Whether Helm takes the text as a chart's version.</summary>
    public static bool IsVersion(string version) => ReadVersion(version) is not null;

    /// <summary>Whether a range is one version with all its numbers, so that it never means another one.</summary>
    public static bool IsExact(string range) => Exact().IsMatch(range) && IsVersion(range);

    [GeneratedRegex(@"\Av?[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.+-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Exact();

    public static NpmVersion? ReadVersion(string version) => NpmVersion.Parse(Complete(version), loose: true);

    /// <summary>1.2 is 1.2.0: Helm completes a short version.</summary>
    private static string Complete(string version)
    {
        var end = version.AsSpan().IndexOfAny('-', '+') is >= 0 and var at ? at : version.Length;
        var missing = 2 - version.AsSpan(0, end).Count('.');
        return missing <= 0 || end is 0
            ? version
            : version.Insert(end, string.Concat(Enumerable.Repeat(".0", missing)));
    }

    [GeneratedRegex(
        @"\G(=|!=|>=|=>|<=|=<|>|<|~>|~|\^)?\s*v?([0-9]+|[xX*])(?:\.([0-9]+|[xX*]))?(?:\.([0-9]+|[xX*]))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?(?=[\s,]|$)"
    )]
    private static partial Regex Comparer();

    [GeneratedRegex(@"(?<![^\s,])(v?[0-9xX*][0-9A-Za-z.+*-]*)\s+-\s+(v?[0-9xX*][0-9A-Za-z.+*-]*)")]
    private static partial Regex Hyphen();

    /// <param name="Parts">How many of major, minor and patch the text gave as numbers.</param>
    private sealed record Comparison(string Operator, NpmVersion Version, int Parts)
    {
        public static Comparison? Read(Match match)
        {
            var numbers = new string[] { "0", "0", "0" };
            var parts = 0;
            while (parts < 3 && match.Groups[parts + 2] is { Success: true, Value: not ("x" or "X" or "*") } part)
            {
                numbers[parts++] = part.Value;
            }

            var text = string.Join('.', numbers) + (match.Groups[5].Success ? "-" + match.Groups[5].Value : "");
            return NpmVersion.Parse(text, loose: true) is { } version
                ? new(match.Groups[1].Value, version, parts)
                : null;
        }

        public bool Test(NpmVersion version) =>
            Operator switch
            {
                "" or "=" => Parts < 3 ? Same(version, Parts) : version == Version,
                "!=" => Parts < 3 ? !Same(version, Parts) : version != Version,
                ">" => version > Version && (Parts is 3 || !Same(version, Parts)),
                ">=" or "=>" => version >= Version,
                "<" => version < Version,
                "<=" or "=<" => version <= Version || (Parts < 3 && Same(version, Parts)),
                "^" => version >= Version && Same(version, Caret()),
                _ => version >= Version && Same(version, Math.Min(Parts, 2)),
            };

        /// <summary>The parts a caret keeps: up to the first that is not zero.</summary>
        private int Caret() =>
            (Version.Major, Version.Minor) switch
            {
                (> 0, _) => Math.Min(Parts, 1),
                (_, > 0) => 2,
                _ => Parts,
            };

        private bool Same(NpmVersion version, int parts) =>
            (parts < 1 || version.Major == Version.Major)
            && (parts < 2 || version.Minor == Version.Minor)
            && (parts < 3 || version.Patch == Version.Patch);
    }
}
