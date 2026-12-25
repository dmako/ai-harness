namespace Harness.Core.Architecture;

/// <summary>
/// A package version of one ecosystem (<see cref="NuGetVersion"/>, <see cref="NpmVersion"/>,
/// <see cref="PubVersion"/>), compared by that ecosystem's rules; versions of different ecosystems do not compare. It is <see cref="IComparable"/> rather than
/// IComparable&lt;PackageVersion&gt;, so each ecosystem's version stays comparable with its own type alone.
/// </summary>
public abstract class PackageVersion : IComparable
{
    /// <summary>The ecosystem whose rules parse and compare this version.</summary>
    public abstract PackageEcosystem Ecosystem { get; }

    /// <summary>The version as compared: NuGet and npm drop build metadata, pub keeps it.</summary>
    public abstract string Text { get; }

    public abstract bool IsPrerelease { get; }

    /// <summary>Compares with a version of the same ecosystem; null ranks lowest.</summary>
    public int CompareTo(PackageVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        return ReferenceEquals(other.Ecosystem, Ecosystem)
            ? CompareSame(other)
            : throw new ArgumentException(
                $"a {Ecosystem.DisplayName} version does not compare with a {other.Ecosystem.DisplayName} one",
                nameof(other)
            );
    }

    int IComparable.CompareTo(object? obj) =>
        obj is null or PackageVersion
            ? CompareTo((PackageVersion?)obj)
            : throw new ArgumentException("not a package version", nameof(obj));

    /// <summary>Compares with a version of the same ecosystem.</summary>
    protected abstract int CompareSame(PackageVersion other);

    public override bool Equals(object? obj) =>
        obj is PackageVersion other && ReferenceEquals(other.Ecosystem, Ecosystem) && CompareSame(other) is 0;

    public abstract override int GetHashCode();

    public override string ToString() => Text;

    public static bool operator <(PackageVersion? left, PackageVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator >(PackageVersion? left, PackageVersion? right) => right < left;

    public static bool operator <=(PackageVersion? left, PackageVersion? right) => !(left > right);

    public static bool operator >=(PackageVersion? left, PackageVersion? right) => !(left < right);

    public static bool operator ==(PackageVersion? left, PackageVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(PackageVersion? left, PackageVersion? right) => !(left == right);
}

/// <summary>An ecosystem's version range, as an advisory names the versions it affects.</summary>
public interface IPackageVersionRange
{
    /// <summary>The range as written.</summary>
    string Text { get; }

    /// <summary>The range's exclusive upper bound when it has exactly one: the first version above it.</summary>
    PackageVersion? ExclusiveMax { get; }

    /// <summary>Whether the version (of the range's ecosystem) is in the range; a version of another is not.</summary>
    bool Contains(PackageVersion version);
}

/// <summary>
/// A package ecosystem (NuGet, npm, pub): its name, and how it parses versions, the version a manifest uses and the
/// ranges its advisories name. Package statuses are keyed per ecosystem, so equal names in two stay apart.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "Ecosystem names and NuGet's V3 protocol are lower case."
)]
public abstract class PackageEcosystem
{
    private protected PackageEcosystem() { }

    /// <summary>NuGet: <see cref="NuGetVersion"/> and interval ranges; names compare ignoring case.</summary>
    public static PackageEcosystem NuGet { get; } = new NuGetEcosystem();

    /// <summary>npm: <see cref="NpmVersion"/> and node-semver ranges; names are case-sensitive.</summary>
    public static PackageEcosystem Npm { get; } = new NpmEcosystem();

    /// <summary>
    /// Dart's pub: <see cref="PubVersion"/> and pub_semver constraints (<see cref="PubConstraint"/>), with
    /// advisories naming versions in plain order (<see cref="PubAffected"/>); names are case-sensitive.
    /// </summary>
    public static PackageEcosystem Pub { get; } = new PubEcosystem();

    public static IReadOnlyList<PackageEcosystem> All { get; } = [NuGet, Npm, Pub];

    /// <summary>The name in settings, keys and arguments: nuget, npm, pub.</summary>
    public abstract string Name { get; }

    /// <summary>The name in text for people: NuGet, npm, pub.</summary>
    public abstract string DisplayName { get; }

    /// <summary>How package names of this ecosystem compare.</summary>
    public abstract StringComparer Names { get; }

    /// <summary>One version, or null when the text is none.</summary>
    public abstract PackageVersion? Parse(string? text);

    /// <summary>The version a manifest uses, or null when it declares no single known version.</summary>
    public abstract PackageVersion? InUse(string? declared, bool unresolved = false);

    /// <summary>The range an advisory names, or null when it cannot be read.</summary>
    public abstract IPackageVersionRange? AdvisoryRange(string? text);

    /// <summary>
    /// The key of a package at a version among statuses: NuGet's is lower-case name@version (as before npm), other
    /// ecosystems' are prefixed with their name (npm:name@version) and keep their case.
    /// </summary>
    public abstract string Key(string name, string version);

    /// <summary>The ecosystem of that name (ignoring case), or null.</summary>
    public static PackageEcosystem? Find(string? name) =>
        All.FirstOrDefault(ecosystem =>
            string.Equals(ecosystem.Name, name?.Trim(), StringComparison.OrdinalIgnoreCase)
        );

    public override string ToString() => Name;

    private sealed class NuGetEcosystem : PackageEcosystem
    {
        public override string Name => "nuget";

        public override string DisplayName => "NuGet";

        public override StringComparer Names => StringComparer.OrdinalIgnoreCase;

        public override PackageVersion? Parse(string? text) => NuGetVersion.Parse(text);

        public override PackageVersion? InUse(string? declared, bool unresolved = false) =>
            NuGetVersion.InUse(declared, unresolved);

        public override IPackageVersionRange? AdvisoryRange(string? text) => NuGetVersionRange.Parse(text);

        public override string Key(string name, string version) => (name + "@" + version).ToLowerInvariant();
    }

    private sealed class NpmEcosystem : PackageEcosystem
    {
        public override string Name => "npm";

        public override string DisplayName => "npm";

        public override StringComparer Names => StringComparer.Ordinal;

        public override PackageVersion? Parse(string? text) => NpmVersion.Parse(text);

        public override PackageVersion? InUse(string? declared, bool unresolved = false) =>
            unresolved ? null : NpmVersion.Parse(declared);

        public override IPackageVersionRange? AdvisoryRange(string? text) => NpmRange.Advisory(text);

        public override string Key(string name, string version) => "npm:" + name + "@" + version;
    }

    private sealed class PubEcosystem : PackageEcosystem
    {
        public override string Name => "pub";

        public override string DisplayName => "pub";

        public override StringComparer Names => StringComparer.Ordinal;

        public override PackageVersion? Parse(string? text) => PubVersion.Parse(text);

        public override PackageVersion? InUse(string? declared, bool unresolved = false) =>
            unresolved ? null : PubVersion.Parse(declared);

        public override IPackageVersionRange? AdvisoryRange(string? text) => PubAffected.Parse(text);

        public override string Key(string name, string version) => "pub:" + name + "@" + version;
    }
}
