using System.Globalization;

namespace Harness.Scm;

/// <summary>Whether a token may do something, as far as a test could tell without changing anything.</summary>
public enum ScmVerdict
{
    Yes,
    No,
    NotVerified,
}

/// <summary>
/// What a token's scopes allow of what agents do: read merge requests, and write (comment, edit, approve and create
/// them). Scopes only: the user's role in a project is another limit (<see cref="RoleNote" />).
/// </summary>
/// <param name="MissingToRead">The scopes reading needs and the token lacks.</param>
/// <param name="MissingToWrite">The scopes writing needs and the token lacks.</param>
/// <param name="Reason">Why something is not verified.</param>
public sealed record ScmTokenAccess(
    ScmVerdict Read,
    ScmVerdict Write,
    IReadOnlyList<string> MissingToRead,
    IReadOnlyList<string> MissingToWrite,
    string? Reason = null
)
{
    public const string RoleNote = "The user's role in a project can still limit what works.";

    public static ScmTokenAccess NotVerified(string reason) =>
        new(ScmVerdict.NotVerified, ScmVerdict.NotVerified, [], [], reason);

    /// <summary>Some of writing works: the token has one of the scopes it needs, but not all.</summary>
    public bool WritesPartly { get; init; }

    /// <summary>read_write, read_only, or none when it cannot read; null when that is not verified.</summary>
    public string? Level =>
        (Read, Write) switch
        {
            (ScmVerdict.No, _) => "none",
            (ScmVerdict.Yes, ScmVerdict.Yes) => "read_write",
            (ScmVerdict.Yes, ScmVerdict.No) => "read_only",
            _ => null,
        };

    /// <summary>The level in words, with the scopes that are missing.</summary>
    public string Summary =>
        (Read, Write) switch
        {
            (ScmVerdict.No, _) => $"Cannot read all that agents need: {Missing(MissingToRead)}."
                + (
                    MissingToWrite.Count > 0
                        ? $" Commenting and creating merge requests also needs {Names(MissingToWrite)}."
                        : ""
                ),
            (ScmVerdict.Yes, ScmVerdict.Yes) =>
                "Read and write: works for reading, commenting and creating merge requests.",
            (ScmVerdict.Yes, ScmVerdict.No) when WritesPartly =>
                $"Works for reading, but not for all writing (comments, merge requests): {Missing(MissingToWrite)}.",
            (ScmVerdict.Yes, ScmVerdict.No) =>
                $"Read only: works for reading. Cannot comment or create merge requests: {Missing(MissingToWrite)}.",
            (ScmVerdict.Yes, _) => $"Works for reading. Writing is not verified: {Reason}.",
            (_, ScmVerdict.Yes) => $"Works for writing. Reading is not verified: {Reason}.",
            (_, ScmVerdict.No) =>
                $"Reading is not verified: {Reason}. Cannot do all writing: {Missing(MissingToWrite)}.",
            _ => $"Reading and writing are not verified: {Reason}.",
        };

    private static string Missing(IReadOnlyList<string> scopes) =>
        Names(scopes) + (scopes.Count is 1 ? " is missing" : " are missing");

    private static string Names(IReadOnlyList<string> scopes) =>
        string.Join(" and ", scopes.Select(scope => $"`{scope}`"));
}

/// <summary>When a token expires: at an instant, or never. An unknown expiry is a null reference.</summary>
public sealed record ScmTokenExpiry
{
    /// <summary>From this many days before the expiry date harness warns.</summary>
    public const int WarnDays = 14;

    private const string NeverText = "never";
    private const string DayFormat = "yyyy-MM-dd";

    private ScmTokenExpiry() { }

    public static ScmTokenExpiry Never { get; } = new();

    /// <summary>The instant from which the token no longer works, in UTC; null when it never expires.</summary>
    public DateTimeOffset? At { get; private init; }

    /// <summary>Expiry at an instant, kept to the second (the precision it is stored with).</summary>
    public static ScmTokenExpiry On(DateTimeOffset at) =>
        new() { At = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds()) };

    /// <summary>
    /// Reads "never", a date (GitLab's, which means midnight UTC as that day starts) or an ISO 8601 time; null for
    /// anything else.
    /// </summary>
    public static ScmTokenExpiry? Parse(string? text) =>
        text?.Trim() switch
        {
            NeverText => Never,
            { } value
                when DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var at
                ) => On(at),
            _ => null,
        };

    /// <summary>The expiry date in UTC (2027-03-01); null when it never expires.</summary>
    public string? Date => At?.ToString(DayFormat, CultureInfo.InvariantCulture);

    /// <summary>Days left, a started one counted; 0 once expired, null when it never expires.</summary>
    public int? DaysLeft(DateTimeOffset now) =>
        At is { } at ? (int)Math.Max(0, Math.Ceiling((at - now).TotalDays)) : null;

    public bool Expired(DateTimeOffset now) => At <= now;

    /// <summary>Whether it has expired or does so within <see cref="WarnDays" /> days.</summary>
    public bool Warns(DateTimeOffset now) => DaysLeft(now) <= WarnDays;

    /// <summary>"expires 2027-03-01 (61 days left)", "expired 2026-12-01", "no expiry date" or "expiry date unknown".</summary>
    public static string Describe(ScmTokenExpiry? expiry, DateTimeOffset now) =>
        expiry switch
        {
            null => "expiry date unknown",
            { At: null } => "no expiry date",
            _ when expiry.Expired(now) => $"expired {expiry.Date}",
            _ => string.Create(
                CultureInfo.InvariantCulture,
                $"expires {expiry.Date} ({expiry.DaysLeft(now)} {(expiry.DaysLeft(now) is 1 ? "day" : "days")} left)"
            ),
        };

    /// <summary>The form <see cref="Parse" /> reads: "never", the date, or the time when it is not midnight UTC.</summary>
    public override string ToString() =>
        At switch
        {
            null => NeverText,
            { TimeOfDay.Ticks: 0 } => Date!,
            { } at => at.ToString(DayFormat + "'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
}
