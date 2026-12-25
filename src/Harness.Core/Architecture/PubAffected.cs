namespace Harness.Core.Architecture;

/// <summary>One event of an OSV range: what it says (introduced, fixed, last_affected, limit) and the version.</summary>
public readonly record struct PubAdvisoryEvent(string Kind, string Version);

/// <summary>
/// The versions an advisory of a pub package affects, compared in pub's plain version order as OSV asks: unlike a
/// constraint of a pubspec, "&lt;2.0.0" holds 2.0.0's pre-releases, which come before the fix. Written as intervals and
/// single versions joined by "||": <c>&lt;1.2.0 || &gt;=2.0.0 &lt;=2.1.3 || 3.0.0</c>, or <c>any</c>.
/// </summary>
public sealed class PubAffected : IPackageVersionRange
{
    private const string Separator = " || ";

    private readonly IReadOnlyList<Interval> _intervals;

    private PubAffected(IReadOnlyList<Interval> intervals)
    {
        _intervals = intervals;
        Text = string.Join(Separator, intervals.Select(interval => interval.Written));
    }

    public string Text { get; }

    public PackageVersion? ExclusiveMax => _intervals is [{ IncludeMax: false } only] ? only.Max : null;

    /// <summary>
    /// What an advisory's ranges (each a list of events, in any order) and listed versions affect together; a listed
    /// version a range already holds is not repeated. A range with a version pub cannot read is left out. Null when
    /// nothing is affected.
    /// </summary>
    public static PubAffected? Of(IEnumerable<IReadOnlyList<PubAdvisoryEvent>> ranges, IEnumerable<string> versions)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        ArgumentNullException.ThrowIfNull(versions);
        List<Interval> intervals = [.. ranges.SelectMany(Intervals).Distinct()];
        var listed = versions
            .Select(PubVersion.Parse)
            .OfType<PubVersion>()
            .Where(version => !intervals.Exists(interval => interval.Holds(version)))
            .Distinct()
            .Order()
            .ToArray();
        intervals.AddRange(listed.Select(version => new Interval(version, version, true)));
        return intervals.Count > 0 ? new(intervals) : null;
    }

    /// <summary>The affected versions as <see cref="Text"/> writes them, or null when the text is something else.</summary>
    public static PubAffected? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        List<Interval> intervals = [];
        foreach (var part in text.Split("||"))
        {
            if (Interval.Read(part) is not { } interval)
            {
                return null;
            }

            intervals.Add(interval);
        }

        return new(intervals);
    }

    public bool Contains(PackageVersion version) =>
        version is PubVersion pub && _intervals.Any(interval => interval.Holds(pub));

    public override string ToString() => Text;

    private static List<Interval> Intervals(IReadOnlyList<PubAdvisoryEvent> events)
    {
        List<(PubVersion? Version, int Rank, string Kind)> ordered = [];
        foreach (var (kind, text) in events)
        {
            // OSV's "0" comes before every version
            var version = PubVersion.Parse(text);
            if (version is null && (kind is not "introduced" || text is not "0"))
            {
                return [];
            }

            // at one version: what ends an earlier interval, the start of the next, then what includes the version
            var rank = kind switch
            {
                "introduced" => 1,
                "last_affected" => 2,
                _ => 0,
            };
            ordered.Add((version, rank, kind));
        }

        List<Interval> intervals = [];
        var open = false;
        PubVersion? start = null;
        foreach (var (version, _, kind) in ordered.OrderBy(item => item.Version).ThenBy(item => item.Rank))
        {
            if (kind is "introduced")
            {
                (open, start) = (true, open ? start : version);
            }
            else if (open)
            {
                intervals.Add(new(start, version, kind is "last_affected"));
                open = false;
            }
        }

        if (open)
        {
            intervals.Add(new(start, null, false));
        }

        return intervals;
    }

    /// <summary>From Min (inclusive, null: every earlier version) to Max (null: every later version).</summary>
    private sealed record Interval(PubVersion? Min, PubVersion? Max, bool IncludeMax)
    {
        public string Written =>
            this switch
            {
                { Min: null, Max: null } => "any",
                { IncludeMax: true } when Min == Max => Min.Text,
                { Max: null } => ">=" + Min.Text,
                { Min: null } => Upper,
                _ => ">=" + Min.Text + " " + Upper,
            };

        private string Upper => (IncludeMax ? "<=" : "<") + Max?.Text;

        public bool Holds(PubVersion version)
        {
            var belowMax = IncludeMax ? version <= Max : version < Max;
            return (Min is null || version >= Min) && (Max is null || belowMax);
        }

        public static Interval? Read(string text) =>
            text.Split(' ', StringSplitOptions.RemoveEmptyEntries) switch
            {
                ["any"] => new(null, null, false),
                [['>', '=', .. var min]] when PubVersion.Parse(min) is { } from => new(from, null, false),
                [['<', ..] max] => Below(null, max),
                [['>', '=', .. var min], var max] when PubVersion.Parse(min) is { } from => Below(from, max),
                [var single] when PubVersion.Parse(single) is { } version => new(version, version, true),
                _ => null,
            };

        private static Interval? Below(PubVersion? min, string bound) =>
            bound switch
            {
                ['<', '=', .. var text] when PubVersion.Parse(text) is { } max => new(min, max, true),
                ['<', .. var text] when PubVersion.Parse(text) is { } max => new(min, max, false),
                _ => null,
            };
    }
}
