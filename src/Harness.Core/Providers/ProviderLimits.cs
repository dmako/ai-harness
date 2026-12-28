namespace Harness.Core.Providers;

/// <summary>Bounds harness keeps on what it asks a provider, which a provider's own limits must allow.</summary>
public static class ProviderLimits
{
    /// <summary>The most calls one walk (code.impact) makes, so a wide fan-out cannot keep a search busy.</summary>
    public const int WalkCalls = 200;

    /// <summary>
    /// How long a shared server's broker holds a background call back for questions, at most (TASK-0322): then it goes
    /// through all the same, so background work ends also when questions never pause.
    /// </summary>
    public static TimeSpan BackgroundHold { get; } = TimeSpan.FromMinutes(5);
}
