using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Harness.Infrastructure.Updates;

/// <summary>
/// A release version as harness tags them (v0.12, 0.13.0-preview.2, 1.0.0+build), ordered as Semantic Versioning
/// orders them: the numbers (missing ones are 0, so 0.13 equals 0.13.0), then a release above its prereleases, then
/// the prerelease identifiers one by one (numbers numerically and below words). Build metadata is ignored.
/// </summary>
public sealed class SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private readonly int[] _numbers;
    private readonly string[] _prerelease;

    private SemanticVersion(string text, int[] numbers, string[] prerelease)
    {
        Text = text;
        _numbers = numbers;
        _prerelease = prerelease;
    }

    /// <summary>The version as written, without a leading v and build metadata.</summary>
    public string Text { get; }

    public bool IsPrerelease => _prerelease.Length > 0;

    public static SemanticVersion Parse(string text) =>
        TryParse(text, out var version) ? version : throw new FormatException("not a version: " + text);

    public static bool TryParse(string? text, [NotNullWhen(true)] out SemanticVersion? version)
    {
        version = null;
        var value = text?.Trim() ?? "";
        if (value.StartsWith('v', StringComparison.OrdinalIgnoreCase))
        {
            value = value[1..];
        }
        var plus = value.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            value = value[..plus];
        }
        var dash = value.IndexOf('-', StringComparison.Ordinal);
        var core = dash < 0 ? value : value[..dash];
        var parts = core.Split('.');
        if (parts.Length is < 1 or > 4)
        {
            return false;
        }
        var numbers = new int[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            if (
                parts[index].Length is 0
                || !parts[index].All(char.IsAsciiDigit)
                || !int.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[index])
            )
            {
                return false;
            }
        }
        string[] prerelease = [];
        if (dash >= 0)
        {
            prerelease = value[(dash + 1)..].Split('.');
            if (prerelease.Any(p => p.Length is 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-')))
            {
                return false;
            }
        }
        version = new SemanticVersion(value, numbers, prerelease);
        return true;
    }

    public int CompareTo(SemanticVersion? other)
    {
        if (other is null)
        {
            return 1;
        }
        for (var index = 0; index < Math.Max(_numbers.Length, other._numbers.Length); index++)
        {
            var order = Number(_numbers, index).CompareTo(Number(other._numbers, index));
            if (order != 0)
            {
                return order;
            }
        }
        if (_prerelease.Length is 0 || other._prerelease.Length is 0)
        {
            // a release is above its prereleases
            return other._prerelease.Length.CompareTo(_prerelease.Length);
        }
        for (var index = 0; index < Math.Min(_prerelease.Length, other._prerelease.Length); index++)
        {
            var order = Identifier(_prerelease[index], other._prerelease[index]);
            if (order != 0)
            {
                return order;
            }
        }
        return _prerelease.Length.CompareTo(other._prerelease.Length);
    }

    public bool Equals(SemanticVersion? other) => other is not null && CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        var length = _numbers.Length;
        while (length > 0 && _numbers[length - 1] == 0)
        {
            length--;
        }
        for (var index = 0; index < length; index++)
        {
            hash.Add(_numbers[index]);
        }
        foreach (var identifier in _prerelease)
        {
            hash.Add(identifier, StringComparer.Ordinal);
        }
        return hash.ToHashCode();
    }

    public override string ToString() => Text;

    public static bool operator ==(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : left.Equals(right);

    public static bool operator !=(SemanticVersion? left, SemanticVersion? right) => !(left == right);

    public static bool operator <(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator <=(SemanticVersion? left, SemanticVersion? right) =>
        left is null || left.CompareTo(right) <= 0;

    public static bool operator >(SemanticVersion? left, SemanticVersion? right) =>
        left is not null && left.CompareTo(right) > 0;

    public static bool operator >=(SemanticVersion? left, SemanticVersion? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    private static int Number(int[] numbers, int index) => index < numbers.Length ? numbers[index] : 0;

    /// <summary>Numeric identifiers compare numerically and sort below alphanumeric ones, which compare as text.</summary>
    private static int Identifier(string left, string right)
    {
        var leftNumber = left.All(char.IsAsciiDigit);
        var rightNumber = right.All(char.IsAsciiDigit);
        return (leftNumber, rightNumber) switch
        {
            (true, true) => left.TrimStart('0').Length != right.TrimStart('0').Length
                ? left.TrimStart('0').Length.CompareTo(right.TrimStart('0').Length)
                : string.CompareOrdinal(left.TrimStart('0'), right.TrimStart('0')),
            (true, false) => -1,
            (false, true) => 1,
            _ => string.CompareOrdinal(left, right),
        };
    }
}
