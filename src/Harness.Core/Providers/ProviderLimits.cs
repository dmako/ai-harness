namespace Harness.Core.Providers;

/// <summary>Bounds harness keeps on what it asks a provider, which a provider's own limits must allow.</summary>
public static class ProviderLimits
{
    /// <summary>The most calls one walk (code.impact) makes, so a wide fan-out cannot keep a search busy.</summary>
    public const int WalkCalls = 200;
}
