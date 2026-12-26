using System.Globalization;
using System.Text.RegularExpressions;

namespace Harness.Core.Architecture;

/// <summary>
/// A Dart pub package version as pub_semver reads and orders it: major.minor.patch with optional -pre-release and
/// +build. A pre-release ranks below its release, and, unlike semver, build metadata takes part in the order
/// (1.0.0 &lt; 1.0.0+1 &lt; 1.0.0+2); identifiers compare numerically when both are numbers, numbers below text,
/// text by code unit, and a shorter list below a longer one.
/// </summary>
public sealed partial class PubVersion : PackageVersion, IComparable<PubVersion>, IEquatable<PubVersion>
{
    private readonly string[] _preRelease;
    private readonly string[] _build;

    private PubVersion(long major, long minor, long patch, string[] preRelease, string[] build, string text)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = preRelease;
        _build = build;
        Text = text;
    }

    public override PackageEcosystem Ecosystem => PackageEcosystem.Pub;

    /// <summary>The version as written, with its build metadata: pub tells 1.0.0+1 from 1.0.0.</summary>
    public override string Text { get; }

    public long Major { get; }

    public long Minor { get; }

    public long Patch { get; }

    public override bool IsPrerelease => _preRelease.Length > 0;

    [GeneratedRegex(
        @"^([0-9]+)\.([0-9]+)\.([0-9]+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$",
        RegexOptions.CultureInvariant,
        1000
    )]
    private static partial Regex Pattern { get; }

    /// <summary>The version, or null when the text is no single version.</summary>
    public static PubVersion? Parse(string? text)
    {
        var value = (text ?? "").Trim();
        if (
            Pattern.Match(value) is not { Success: true } match
            || !Number(match.Groups[1].Value, out var major)
            || !Number(match.Groups[2].Value, out var minor)
            || !Number(match.Groups[3].Value, out var patch)
        )
        {
            return null;
        }

        return new(major, minor, patch, Identifiers(match.Groups[4]), Identifiers(match.Groups[5]), value);
    }

    private static string[] Identifiers(Group group) => group.Success ? group.Value.Split('.') : [];

    private static bool Number(string text, out long number) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    /// <summary>The first version a caret constraint on this one excludes: the next minor of 0.x, else the next major.</summary>
    internal PubVersion NextBreaking() => Major is 0 ? Release(0, Minor + 1, 0) : Release(Major + 1, 0, 0);

    /// <summary>The lowest pre-release of this version (x.y.z-0).</summary>
    internal PubVersion FirstPreRelease() =>
        new(Major, Minor, Patch, ["0"], [], string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-0"));

    /// <summary>Whether it has neither pre-release nor build identifiers.</summary>
    internal bool IsPlain => _preRelease.Length is 0 && _build.Length is 0;

    internal bool SameRelease(PubVersion other) => Major == other.Major && Minor == other.Minor && Patch == other.Patch;

    private static PubVersion Release(long major, long minor, long patch) =>
        new(major, minor, patch, [], [], string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}"));

    public int CompareTo(PubVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var compared = Major.CompareTo(other.Major);
        if (compared is 0)
        {
            compared = Minor.CompareTo(other.Minor);
        }

        if (compared is 0)
        {
            compared = Patch.CompareTo(other.Patch);
        }

        if (compared is not 0)
        {
            return compared;
        }

        // a release ranks above its pre-releases
        if (IsPrerelease != other.IsPrerelease)
        {
            return IsPrerelease ? -1 : 1;
        }

        compared = CompareIdentifiers(_preRelease, other._preRelease);
        // and a build above the version without one, which the shorter-list rule already says
        return compared is not 0 ? compared : CompareIdentifiers(_build, other._build);
    }

    protected override int CompareSame(PackageVersion other) => CompareTo((PubVersion)other);

    private static int CompareIdentifiers(string[] left, string[] right)
    {
        for (var index = 0; index < Math.Min(left.Length, right.Length); index++)
        {
            var leftNumber = Number(left[index], out var a);
            var rightNumber = Number(right[index], out var b);
            var compared = (leftNumber, rightNumber) switch
            {
                (true, true) => a.CompareTo(b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(left[index], right[index]),
            };
            if (compared is not 0)
            {
                return Math.Sign(compared);
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public bool Equals(PubVersion? other) => other is not null && CompareTo(other) is 0;

    public override bool Equals(object? obj) => obj is PubVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Major);
        hash.Add(Minor);
        hash.Add(Patch);
        foreach (var identifiers in new[] { _preRelease, _build })
        {
            hash.Add(identifiers.Length);
            foreach (var identifier in identifiers)
            {
                // 01 and 1 are the same identifier
                hash.Add(
                    Number(identifier, out var number) ? number.ToString(CultureInfo.InvariantCulture) : identifier,
                    StringComparer.Ordinal
                );
            }
        }

        return hash.ToHashCode();
    }

    public static bool operator <(PubVersion? left, PubVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator >(PubVersion? left, PubVersion? right) => right < left;

    public static bool operator <=(PubVersion? left, PubVersion? right) => !(left > right);

    public static bool operator >=(PubVersion? left, PubVersion? right) => !(left < right);

    public static bool operator ==(PubVersion? left, PubVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(PubVersion? left, PubVersion? right) => !(left == right);
}

/// <summary>
/// A pub version constraint as pub_semver reads it: <c>any</c> (or nothing), a version, <c>^version</c>, or
/// comparisons separated by spaces (&gt;=1.0.0 &lt;2.0.0). An exclusive upper bound that is a plain release also
/// excludes that release's pre-releases, unless the lower bound is a pre-release of the same version.
/// </summary>
public sealed partial class PubConstraint : IPackageVersionRange
{
    private readonly PubVersion? _min;
    private readonly PubVersion? _max;
    private readonly PubVersion? _ceiling;
    private readonly bool _includeMin;
    private readonly bool _includeMax;
    private readonly bool _empty;

    private PubConstraint(
        string text,
        PubVersion? min,
        bool includeMin,
        PubVersion? max,
        bool includeMax,
        bool empty = false
    )
    {
        Text = text;
        _min = min;
        _includeMin = includeMin;
        _max = max;
        _includeMax = includeMax;
        _empty = empty;
        _ceiling =
            !includeMax && max is { IsPlain: true } && !(min is { IsPrerelease: true } && min.SameRelease(max))
                ? max.FirstPreRelease()
                : max;
    }

    public string Text { get; }

    public PackageVersion? ExclusiveMax => _includeMax ? null : _max;

    /// <summary>One comparison or bare version, with the space around it.</summary>
    [GeneratedRegex(
        @"\G\s*(?<operator>[<>]=?)?\s*(?<version>[0-9][0-9A-Za-z.+-]*)\s*",
        RegexOptions.CultureInvariant,
        1000
    )]
    private static partial Regex Part { get; }

    /// <summary>The constraint, or null when the text is none; an empty one allows any version, as in a pubspec.</summary>
    public static PubConstraint? Parse(string? text)
    {
        var value = (text ?? "").Trim();
        if (value is "" or "any")
        {
            return new(value, null, false, null, false);
        }

        return value[0] is '^' ? Caret(value) : Comparisons(value);
    }

    private static PubConstraint? Caret(string value) =>
        PubVersion.Parse(value[1..]) is { } from ? new(value, from, true, from.NextBreaking(), false) : null;

    /// <summary>A version or comparisons, together the narrowest bounds they name.</summary>
    private static PubConstraint? Comparisons(string value)
    {
        (PubVersion? Version, bool Included) min = (null, false);
        (PubVersion? Version, bool Included) max = (null, false);
        var at = 0;
        while (at < value.Length)
        {
            var match = Part.Match(value, at);
            if (!match.Success || PubVersion.Parse(match.Groups["version"].Value) is not { } version)
            {
                return null;
            }

            at += match.Length;
            var comparison = match.Groups["operator"].Value;
            // a bare version bounds both sides, inclusively
            if (comparison is "" or ">" or ">=")
            {
                min = Higher(min, version, comparison is not ">");
            }

            if (comparison is "" or "<" or "<=")
            {
                max = Lower(max, version, comparison is not "<");
            }
        }

        var empty = Excludes(min, max);
        return new(value, min.Version, min.Included, max.Version, max.Included, empty);
    }

    /// <summary>The narrower of two lower bounds: of equal versions the exclusive one.</summary>
    private static (PubVersion?, bool) Higher(
        (PubVersion? Version, bool Included) bound,
        PubVersion version,
        bool included
    ) =>
        bound.Version is null || version > bound.Version || version == bound.Version && !included
            ? (version, included)
            : bound;

    /// <summary>The narrower of two upper bounds: of equal versions the exclusive one.</summary>
    private static (PubVersion?, bool) Lower(
        (PubVersion? Version, bool Included) bound,
        PubVersion version,
        bool included
    ) =>
        bound.Version is null || version < bound.Version || version == bound.Version && !included
            ? (version, included)
            : bound;

    /// <summary>Whether no version lies between the bounds.</summary>
    private static bool Excludes((PubVersion? Version, bool Included) min, (PubVersion? Version, bool Included) max) =>
        min.Version is not null
        && max.Version is not null
        && (min.Version > max.Version || min.Version == max.Version && !(min.Included && max.Included));

    public bool Contains(PackageVersion version) => version is PubVersion pub && Contains(pub);

    public bool Contains(PubVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (_empty)
        {
            return false;
        }

        // one exact version allows itself alone
        if (_min is not null && _includeMin && _includeMax && _max == _min)
        {
            return version == _min;
        }

        var aboveMin = _min is null || (_includeMin ? version >= _min : version > _min);
        var belowMax = _ceiling is null || (_includeMax ? version <= _ceiling : version < _ceiling);
        return aboveMin && belowMax;
    }

    public override string ToString() => Text;
}
