using System.Globalization;
using System.Text;

namespace Harness.Core.Architecture;

/// <summary>
/// An npm package version as node-semver reads and compares it: major.minor.patch, optional pre-release identifiers
/// after '-', build metadata after '+' ignored. Strict text may start with 'v' and has no leading zeros; loose text
/// may start with any of 'v', '=' and spaces, keeps leading zeros and may omit the '-' before a pre-release.
/// Pre-release identifiers compare numerically when both are digits, digits below letters, and otherwise by ordinal
/// (case-sensitive) order; a release ranks above its pre-releases.
/// </summary>
public sealed class NpmVersion : PackageVersion, IComparable<NpmVersion>, IEquatable<NpmVersion>
{
    /// <summary>JavaScript's Number.MAX_SAFE_INTEGER: node-semver's largest version number.</summary>
    public const long MaxNumber = 9_007_199_254_740_991;

    /// <summary>node-semver's longest version text.</summary>
    private const int MaxLength = 256;

    private readonly string[] _prerelease;

    internal NpmVersion(long major, long minor, long patch, string[] prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _prerelease = prerelease;
        var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        if (prerelease.Length > 0)
        {
            text.Append('-').AppendJoin('.', prerelease);
        }

        Text = text.ToString();
    }

    public long Major { get; }

    public long Minor { get; }

    public long Patch { get; }

    public IReadOnlyList<string> Prerelease => _prerelease;

    public override PackageEcosystem Ecosystem => PackageEcosystem.Npm;

    /// <summary>The version as node-semver prints it: no prefix, no build metadata, no leading zeros.</summary>
    public override string Text { get; }

    public override bool IsPrerelease => _prerelease.Length > 0;

    /// <summary>The version, or null when the text is no single valid version (a range, a tag, a URL).</summary>
    public static NpmVersion? Parse(string? text, bool loose = false)
    {
        if (text is null || text.Length > MaxLength)
        {
            return null;
        }

        var reader = new SemverReader(text.Trim(), loose);
        reader.SkipPrefix(loose);
        if (
            !reader.Number(out var major)
            || !reader.Take('.')
            || !reader.Number(out var minor)
            || !reader.Take('.')
            || !reader.Number(out var patch)
            || !reader.Prerelease(out var prerelease)
            || !reader.Build()
            || !reader.AtEnd
        )
        {
            return null;
        }

        return new(major, minor, patch, prerelease);
    }

    /// <summary>The same version without its pre-release identifiers.</summary>
    public NpmVersion Release => IsPrerelease ? new(Major, Minor, Patch, []) : this;

    public int CompareTo(NpmVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var compared = Major.CompareTo(other.Major);
        compared = compared is 0 ? Minor.CompareTo(other.Minor) : compared;
        compared = compared is 0 ? Patch.CompareTo(other.Patch) : compared;
        if (compared is not 0)
        {
            return compared;
        }

        return (_prerelease.Length, other._prerelease.Length) switch
        {
            (0, 0) => 0,
            (0, _) => 1,
            (_, 0) => -1,
            _ => ComparePrerelease(_prerelease, other._prerelease),
        };
    }

    protected override int CompareSame(PackageVersion other) => CompareTo((NpmVersion)other);

    /// <summary>Whether both have the same major, minor and patch.</summary>
    internal bool SameRelease(NpmVersion other) => Major == other.Major && Minor == other.Minor && Patch == other.Patch;

    private static int ComparePrerelease(string[] left, string[] right)
    {
        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            var compared = CompareIdentifiers(left[index], right[index]);
            if (compared is not 0)
            {
                return compared;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    private static int CompareIdentifiers(string left, string right)
    {
        var leftNumeric = left.All(char.IsAsciiDigit);
        var rightNumeric = right.All(char.IsAsciiDigit);
        return (leftNumeric, rightNumeric) switch
        {
            (true, true) => left.Length != right.Length
                ? left.Length.CompareTo(right.Length)
                : string.CompareOrdinal(left, right),
            (true, false) => -1,
            (false, true) => 1,
            _ => Math.Sign(string.CompareOrdinal(left, right)),
        };
    }

    public bool Equals(NpmVersion? other) => other is not null && CompareTo(other) is 0;

    public override bool Equals(object? obj) => obj is NpmVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        foreach (var identifier in _prerelease)
        {
            hash.Add(identifier, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public static bool operator <(NpmVersion? left, NpmVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator >(NpmVersion? left, NpmVersion? right) => right < left;

    public static bool operator <=(NpmVersion? left, NpmVersion? right) => !(left > right);

    public static bool operator >=(NpmVersion? left, NpmVersion? right) => !(left < right);

    public static bool operator ==(NpmVersion? left, NpmVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(NpmVersion? left, NpmVersion? right) => !(left == right);
}

/// <summary>
/// An npm version range with node-semver's meaning: sets separated by <c>||</c>, each a list of comparators that
/// must all hold. A comparator is a version with <c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c> or <c>=</c>
/// (or none), a caret (<c>^1.2.3</c>), a tilde (<c>~1.2.3</c>, <c>~&gt;1.2</c>), an x-range (<c>1.x</c>,
/// <c>1.2.*</c>, <c>1</c>, <c>*</c>, empty) or a hyphen range (<c>1.2 - 2.3.4</c>).
/// <para>
/// A pre-release version is only in a range a comparator of whose names a pre-release of the same major.minor.patch,
/// unless pre-releases are included (as npm matches advisories). Loose text may carry leading zeros and 'v'/'='
/// prefixes, and its comparators that cannot be read are left out; strict text with one is no range.
/// </para>
/// </summary>
public sealed class NpmRange : IPackageVersionRange
{
    private static readonly string[] Zero = ["0"];

    private readonly Comparator[][] _sets;

    private NpmRange(string text, Comparator[][] sets, bool includePrerelease)
    {
        Text = text;
        _sets = sets;
        IncludePrerelease = includePrerelease;
        ExclusiveMax = Ceiling(sets);
    }

    /// <summary>The range as written.</summary>
    public string Text { get; }

    /// <summary>Whether pre-release versions match like any other.</summary>
    public bool IncludePrerelease { get; }

    /// <summary>
    /// The first version above the range when it has one set with a single upper bound <c>&lt;x</c>: x, or its
    /// release when x is the lowest pre-release (<c>&lt;2.0.0-0</c> gives 2.0.0).
    /// </summary>
    public PackageVersion? ExclusiveMax { get; }

    private static NpmVersion? Ceiling(Comparator[][] sets)
    {
        if (
            sets is not [var only]
            || only.Where(comparator => comparator.Op is Op.Lt or Op.Le).ToArray()
                is not [{ Op: Op.Lt, Version: { } upper }]
        )
        {
            return null;
        }

        return upper.Prerelease.SequenceEqual(Zero) ? upper.Release : upper;
    }

    /// <summary>The range, or null when it is none (a tag such as latest, a URL, a path, invalid strict text).</summary>
    public static NpmRange? Parse(string? text, bool loose = false, bool includePrerelease = false)
    {
        if (text is null)
        {
            return null;
        }

        List<Comparator[]> sets = [];
        foreach (var part in text.Split("||"))
        {
            if (Set(part.Trim(), loose, includePrerelease) is not { } set)
            {
                return null;
            }

            if (set.Length > 0)
            {
                sets.Add(set);
            }
        }

        if (sets.Count > 1)
        {
            // as node-semver: sets that match nothing are dropped beside others, and one matching anything wins
            var first = sets[0];
            sets.RemoveAll(set => set[0].IsNothing);
            sets = sets switch
            {
                [] => [first],
                _ when sets.FirstOrDefault(set => set is [{ Op: Op.Any }]) is { } any => [any],
                _ => sets,
            };
        }

        return sets.Count is 0 ? null : new(text.Trim(), [.. sets], includePrerelease);
    }

    /// <summary>The range an npm advisory names, read as npm audit does: loose, with pre-releases included.</summary>
    public static NpmRange? Advisory(string? text) => Parse(text, loose: true, includePrerelease: true);

    public bool Contains(PackageVersion version) => version is NpmVersion npm && Contains(npm);

    public bool Contains(NpmVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return _sets.Any(set => Holds(set, version));
    }

    /// <summary>The highest of the versions in the range, or null.</summary>
    public NpmVersion? MaxSatisfying(IEnumerable<NpmVersion> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        return versions.Where(Contains).Max();
    }

    /// <summary>The comparators as node-semver prints them: sets joined by ||, comparators by a space.</summary>
    public override string ToString() =>
        string.Join("||", _sets.Select(set => string.Join(' ', set.Select(c => c.ToString())).Trim()));

    private bool Holds(Comparator[] set, NpmVersion version)
    {
        if (!set.All(comparator => comparator.Test(version)))
        {
            return false;
        }

        // a pre-release only matches a comparator naming a pre-release of its own major.minor.patch
        return !version.IsPrerelease
            || IncludePrerelease
            || set.Any(comparator => comparator.Version is { IsPrerelease: true } named && named.SameRelease(version));
    }

    /// <summary>One set's comparators; empty when loose text had none readable; null when strict text is invalid.</summary>
    private static Comparator[]? Set(string text, bool loose, bool includePrerelease)
    {
        var tokens = text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is 0)
        {
            return [Comparator.Any];
        }

        if (
            tokens is [var low, "-", var high]
            && Partial.Read(low, loose) is { } from
            && Partial.Read(high, loose) is { } to
        )
        {
            return Clean(Hyphen(from, to, includePrerelease), includePrerelease);
        }

        List<Comparator> comparators = [];
        var index = 0;
        while (index < tokens.Length)
        {
            var token = tokens[index++];
            var op = Operator(token);
            var rest = token[op.Length..];
            if (rest.Length is 0 && op.Length > 0 && index < tokens.Length)
            {
                // ">= 1.2.3", "^ 1.2", "~ 1": the operator applies to the next word
                rest = tokens[index++];
            }

            if (Partial.Read(rest, loose) is not { } partial)
            {
                if (loose)
                {
                    continue;
                }

                return null;
            }

            comparators.AddRange(
                op switch
                {
                    "~" or "~>" => Tilde(partial),
                    "^" => Caret(partial, includePrerelease),
                    _ => XRange(op, partial, includePrerelease),
                }
            );
        }

        return Clean(comparators, includePrerelease);
    }

    /// <summary>
    /// A set's comparators as node-semver keeps them: &gt;=0.0.0 (&gt;=0.0.0-0 with pre-releases) matches anything,
    /// one matching nothing stands for the whole set, duplicates and match-anything ones beside others are dropped.
    /// </summary>
    private static Comparator[] Clean(IEnumerable<Comparator> comparators, bool includePrerelease)
    {
        var lowest = V(0, 0, 0, includePrerelease ? Zero : null);
        List<Comparator> kept = [];
        foreach (var comparator in comparators)
        {
            var one =
                comparator is { Op: Op.Ge, Version: { } floor } && floor.Text == lowest.Text
                    ? Comparator.Any
                    : comparator;
            if (one.IsNothing)
            {
                return [one];
            }

            if (!kept.Contains(one))
            {
                kept.Add(one);
            }
        }

        return kept.Count > 1 ? [.. kept.Where(comparator => comparator.Op is not Op.Any)] : [.. kept];
    }

    private static string Operator(string token) =>
        token switch
        {
            _ when token.StartsWith("~>", StringComparison.Ordinal) => "~>",
            _ when token.StartsWith(">=", StringComparison.Ordinal) => ">=",
            _ when token.StartsWith("<=", StringComparison.Ordinal) => "<=",
            _ when token.Length > 0 && token[0] is '~' or '^' or '>' or '<' or '=' => token[..1],
            _ => "",
        };

    private static NpmVersion V(long major, long minor, long patch, string[]? prerelease = null) =>
        new(major, minor, patch, prerelease ?? []);

    /// <summary>~1.2.3 is &gt;=1.2.3 &lt;1.3.0-0, ~1.2 is &gt;=1.2.0 &lt;1.3.0-0, ~1 is &gt;=1.0.0 &lt;2.0.0-0.</summary>
    private static Comparator[] Tilde(Partial p)
    {
        if (p.Major is not { } major)
        {
            return [Comparator.Any];
        }

        if (p.Minor is not { } minor)
        {
            return [new(Op.Ge, V(major, 0, 0)), new(Op.Lt, V(major + 1, 0, 0, Zero))];
        }

        var floor = p.Patch is { } patch ? V(major, minor, patch, p.Prerelease) : V(major, minor, 0);
        return [new(Op.Ge, floor), new(Op.Lt, V(major, minor + 1, 0, Zero))];
    }

    /// <summary>
    /// ^ allows changes that do not modify the left-most non-zero part: ^1.2.3 is &gt;=1.2.3 &lt;2.0.0-0, ^0.2.3 is
    /// &gt;=0.2.3 &lt;0.3.0-0, ^0.0.3 is &gt;=0.0.3 &lt;0.0.4-0; missing parts are zero, and ^0.x is &lt;1.0.0-0.
    /// </summary>
    private static Comparator[] Caret(Partial p, bool includePrerelease)
    {
        var z = includePrerelease ? Zero : null;
        if (p.Major is not { } major)
        {
            return [Comparator.Any];
        }

        if (p.Minor is not { } minor)
        {
            return [new(Op.Ge, V(major, 0, 0, z)), new(Op.Lt, V(major + 1, 0, 0, Zero))];
        }

        if (p.Patch is not { } patch)
        {
            return major is 0
                ? [new(Op.Ge, V(0, minor, 0, z)), new(Op.Lt, V(0, minor + 1, 0, Zero))]
                : [new(Op.Ge, V(major, minor, 0, z)), new(Op.Lt, V(major + 1, 0, 0, Zero))];
        }

        // a pre-release floor is kept as written; a release floor takes -0 only below 1.0.0 (node-semver's rule)
        var floor = V(major, minor, patch, major is 0 ? z : null);
        if (p.Prerelease.Length > 0)
        {
            floor = V(major, minor, patch, p.Prerelease);
        }

        var ceiling = (major, minor) switch
        {
            (0, 0) => V(0, 0, patch + 1, Zero),
            (0, _) => V(0, minor + 1, 0, Zero),
            _ => V(major + 1, 0, 0, Zero),
        };
        return [new(Op.Ge, floor), new(Op.Lt, ceiling)];
    }

    /// <summary>
    /// A comparator whose version may have x parts: 1.2.x is &gt;=1.2.0 &lt;1.3.0-0, &gt;1.2 is &gt;=1.3.0,
    /// &lt;=1.2 is &lt;1.3.0-0, &lt;1.2 is &lt;1.2.0-0, * matches anything and &gt;* nothing.
    /// </summary>
    private static Comparator[] XRange(string op, Partial p, bool includePrerelease)
    {
        var anyX = p.Patch is null;
        if (op is "=" && anyX)
        {
            op = "";
        }

        var pr = includePrerelease ? Zero : null;
        if (p.Major is not { } major)
        {
            return op is ">" or "<" ? [new(Op.Lt, V(0, 0, 0, Zero))] : [Comparator.Any];
        }

        if (op.Length > 0 && anyX)
        {
            var minor = p.Minor ?? 0;
            var wholeMajor = p.Minor is null;
            if (op is ">")
            {
                op = ">=";
                (major, minor) = wholeMajor ? (major + 1, 0) : (major, minor + 1);
            }
            else if (op is "<=")
            {
                op = "<";
                (major, minor) = wholeMajor ? (major + 1, minor) : (major, minor + 1);
            }

            if (op is "<")
            {
                pr = Zero;
            }

            return [new(Of(op), V(major, minor, 0, pr))];
        }

        if (p.Minor is not { } minorOnly)
        {
            return [new(Op.Ge, V(major, 0, 0, pr)), new(Op.Lt, V(major + 1, 0, 0, Zero))];
        }

        if (p.Patch is not { } patch)
        {
            return [new(Op.Ge, V(major, minorOnly, 0, pr)), new(Op.Lt, V(major, minorOnly + 1, 0, Zero))];
        }

        return [new(op.Length is 0 ? Op.Eq : Of(op), V(major, minorOnly, patch, p.Prerelease))];
    }

    /// <summary>
    /// 1.2.3 - 2.3.4 is &gt;=1.2.3 &lt;=2.3.4; a partial lower end takes zeros (1.2 - 2.3.4 is &gt;=1.2.0 &lt;=2.3.4),
    /// a partial upper end takes all of its last part (1.2.3 - 2.3 is &gt;=1.2.3 &lt;2.4.0-0).
    /// </summary>
    private static List<Comparator> Hyphen(Partial from, Partial to, bool includePrerelease)
    {
        var z = includePrerelease ? Zero : null;
        List<Comparator> comparators = [];
        if (from.Major is { } fromMajor)
        {
            var floor = (from.Minor, from.Patch) switch
            {
                (null, _) => V(fromMajor, 0, 0, z),
                ({ } m, null) => V(fromMajor, m, 0, z),
                ({ } m, { } p) => V(fromMajor, m, p, from.Prerelease.Length > 0 ? from.Prerelease : z),
            };
            comparators.Add(new(Op.Ge, floor));
        }

        if (to.Major is { } toMajor)
        {
            comparators.Add(
                (to.Minor, to.Patch) switch
                {
                    (null, _) => new(Op.Lt, V(toMajor + 1, 0, 0, Zero)),
                    ({ } m, null) => new(Op.Lt, V(toMajor, m + 1, 0, Zero)),
                    ({ } m, { } p) when to.Prerelease.Length > 0 => new(Op.Le, V(toMajor, m, p, to.Prerelease)),
                    ({ } m, { } p) when includePrerelease => new(Op.Lt, V(toMajor, m, p + 1, Zero)),
                    ({ } m, { } p) => new(Op.Le, V(toMajor, m, p)),
                }
            );
        }

        return comparators.Count is 0 ? [Comparator.Any] : comparators;
    }

    private static Op Of(string op) =>
        op switch
        {
            "<" => Op.Lt,
            "<=" => Op.Le,
            ">" => Op.Gt,
            ">=" => Op.Ge,
            _ => Op.Eq,
        };

    private enum Op
    {
        Any,
        Eq,
        Lt,
        Le,
        Gt,
        Ge,
    }

    private readonly record struct Comparator(Op Op, NpmVersion? Version)
    {
        public static Comparator Any => new(Op.Any, null);

        /// <summary>&lt;0.0.0-0, which no version is below.</summary>
        public bool IsNothing => Op is Op.Lt && Version is { Text: "0.0.0-0" };

        public bool Test(NpmVersion version) =>
            Version is not { } bound
            || Op switch
            {
                Op.Eq => version.CompareTo(bound) is 0,
                Op.Lt => version.CompareTo(bound) < 0,
                Op.Le => version.CompareTo(bound) <= 0,
                Op.Gt => version.CompareTo(bound) > 0,
                Op.Ge => version.CompareTo(bound) >= 0,
                _ => true,
            };

        public override string ToString() =>
            Op switch
            {
                Op.Lt => "<",
                Op.Le => "<=",
                Op.Gt => ">",
                Op.Ge => ">=",
                _ => "",
            } + (Version?.Text ?? "*");
    }

    /// <summary>A version in a range whose parts may be missing or x: a null part is x, and so are those after it.</summary>
    private sealed record Partial(long? Major, long? Minor, long? Patch, string[] Prerelease)
    {
        public static Partial? Read(string text, bool loose)
        {
            var reader = new SemverReader(text, loose);
            reader.SkipPrefix(lenient: true);
            if (!reader.Part(out var major))
            {
                return null;
            }

            long? minor = null;
            long? patch = null;
            string[] prerelease = [];
            var hasMinor = reader.Take('.');
            if (hasMinor && !reader.Part(out minor))
            {
                return null;
            }

            if (hasMinor && reader.Take('.'))
            {
                if (!reader.Part(out patch) || !reader.Prerelease(out prerelease) || !reader.Build())
                {
                    return null;
                }
            }

            if (!reader.AtEnd)
            {
                return null;
            }

            // after an x part every later one is x
            minor = major is null ? null : minor;
            patch = minor is null ? null : patch;
            return new(major, minor, patch, patch is null ? [] : prerelease);
        }
    }
}

/// <summary>Reads the parts of node-semver text left to right.</summary>
internal sealed class SemverReader(string text, bool loose)
{
    private int _at;

    public bool AtEnd => _at == text.Length;

    private char Next => _at < text.Length ? text[_at] : '\0';

    /// <summary>Skips a leading 'v' (strict), or any 'v', '=' and spaces (lenient).</summary>
    public void SkipPrefix(bool lenient)
    {
        if (!lenient)
        {
            if (Next is 'v')
            {
                _at++;
            }

            return;
        }

        while (Next is 'v' or '=' || char.IsWhiteSpace(Next) && _at < text.Length)
        {
            _at++;
        }
    }

    public bool Take(char expected)
    {
        if (Next != expected)
        {
            return false;
        }

        _at++;
        return true;
    }

    /// <summary>A version number: no leading zero unless loose, at most <see cref="NpmVersion.MaxNumber"/>.</summary>
    public bool Number(out long value)
    {
        value = 0;
        var start = _at;
        while (char.IsAsciiDigit(Next))
        {
            _at++;
        }

        var digits = text.AsSpan(start, _at - start);
        return digits.Length > 0
            && (loose || digits.Length is 1 || digits[0] is not '0')
            && long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && value <= NpmVersion.MaxNumber;
    }

    /// <summary>A range's version part: a number, or x, X or * (null).</summary>
    public bool Part(out long? value)
    {
        if (Next is 'x' or 'X' or '*')
        {
            _at++;
            value = null;
            return true;
        }

        var read = Number(out var number);
        value = number;
        return read;
    }

    /// <summary>
    /// Pre-release identifiers after '-' (loose: the '-' may be left out), empty when there are none; false when they
    /// are malformed (an empty identifier, a numeric one with a leading zero in strict text).
    /// </summary>
    public bool Prerelease(out string[] identifiers)
    {
        identifiers = [];
        if (!Take('-') && !(loose && char.IsAsciiLetter(Next)))
        {
            return true;
        }

        List<string> read = [];
        do
        {
            var start = _at;
            while (char.IsAsciiLetterOrDigit(Next) || Next is '-')
            {
                _at++;
            }

            var identifier = text[start.._at];
            var numeric = identifier.All(char.IsAsciiDigit);
            if (identifier.Length is 0 || numeric && !loose && identifier.Length > 1 && identifier[0] is '0')
            {
                return false;
            }

            read.Add(numeric ? Canonical(identifier) : identifier);
        } while (Take('.'));

        identifiers = [.. read];
        return true;
    }

    /// <summary>Build metadata after '+', which never counts; false when an identifier is empty.</summary>
    public bool Build()
    {
        if (!Take('+'))
        {
            return true;
        }

        do
        {
            var start = _at;
            while (char.IsAsciiLetterOrDigit(Next) || Next is '-')
            {
                _at++;
            }

            if (_at == start)
            {
                return false;
            }
        } while (Take('.'));

        return true;
    }

    /// <summary>A numeric identifier without leading zeros (loose text may have them).</summary>
    private static string Canonical(string digits) => digits.TrimStart('0') is { Length: > 0 } trimmed ? trimmed : "0";
}
