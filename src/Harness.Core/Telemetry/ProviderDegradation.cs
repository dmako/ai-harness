namespace Harness.Core.Telemetry;

/// <summary>
/// One recorded provider call as the degraded check sees it; a timeout counts as a failure (TASK-0267), a question
/// harness did not ask (<see cref="ProviderCallResults.Skipped"/>) as no call at all.
/// </summary>
public sealed record ProviderCallSample(string At, string? Error, bool Timeout, bool Skipped = false)
{
    public bool Failed => !Skipped && (Timeout || !string.IsNullOrEmpty(Error));
}

/// <summary>A provider whose recent calls mostly fail: the dominant error, how often it came and when it last did.</summary>
public sealed record ProviderDegradation(int Calls, int Failures, string Error, int ErrorCount, string LastAt)
{
    /// <summary>Fewest calls in the window before a failure share says anything.</summary>
    public const int MinimumCalls = 5;

    /// <summary>The window the calls are taken from, in hours.</summary>
    public const int WindowHours = 24;

    /// <summary>A provider is degraded when strictly more than this share of its calls in the window failed.</summary>
    public const double FailureShare = 0.5;

    /// <summary>It is ready again as soon as this many of its latest calls all succeeded.</summary>
    public const int RecoveryCalls = 3;

    public const string TimeoutText = "timed out";

    public string Detail =>
        $"{Failures} of {Calls} calls in the last {WindowHours} h failed; most often: {Error} ({ErrorCount}x, last {LastAt})";

    /// <summary>
    /// The verdict for a provider's calls in the window, <paramref name="samples"/> (newest call first): null when
    /// there are too few calls to judge, failures are at most the share, or the latest calls succeeded. Skipped ones
    /// are left out before anything is counted.
    /// </summary>
    public static ProviderDegradation? Assess(IReadOnlyList<ProviderCallSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var latestFirst = samples.Where(call => !call.Skipped).ToList();
        if (latestFirst.Count < MinimumCalls || latestFirst.Take(RecoveryCalls).All(call => !call.Failed))
        {
            return null;
        }

        var failed = latestFirst.Where(call => call.Failed).ToList();
        if (failed.Count <= latestFirst.Count * FailureShare)
        {
            return null;
        }

        // ties go to the error that happened last, as the list is newest first
        var dominant = failed
            .Select((call, index) => (Text: Text(call), index))
            .GroupBy(item => item.Text, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Min(item => item.index))
            .First();
        var last = failed.First(call => string.Equals(Text(call), dominant.Key, StringComparison.Ordinal));
        return new(latestFirst.Count, failed.Count, dominant.Key, dominant.Count(), last.At);
    }

    private static string Text(ProviderCallSample call) =>
        string.IsNullOrEmpty(call.Error) ? TimeoutText : call.Error.Trim();
}
