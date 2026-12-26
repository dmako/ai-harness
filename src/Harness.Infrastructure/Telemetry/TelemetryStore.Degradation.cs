using Harness.Core.Telemetry;

namespace Harness.Infrastructure.Telemetry;

public sealed partial class TelemetryStore
{
    /// <summary>
    /// The providers whose calls in the last <see cref="ProviderDegradation.WindowHours"/> hours mostly fail (TASK-0267),
    /// by name, with the dominant error; one provider only when <paramref name="provider"/> is given. This is the one
    /// place the rule is applied: provider_status, doctor and harness ui all read it. Harness's own registry lookups do
    /// not count: they are not the provider's calls (TASK-0321).
    /// </summary>
    public IReadOnlyDictionary<string, ProviderDegradation> Degraded(DateTimeOffset now, string? provider = null)
    {
        var since = Stamp(now.AddHours(-ProviderDegradation.WindowHours));
        var rows = provider is null
            ? Query(
                "SELECT provider,at,error,timeout,result FROM provider_calls WHERE at >= $from AND "
                    + NotRegistry
                    + " ORDER BY id DESC",
                ("$from", since)
            )
            : Query(
                "SELECT provider,at,error,timeout,result FROM provider_calls WHERE provider=$provider AND at >= $from AND "
                    + NotRegistry
                    + " ORDER BY id DESC",
                ("$provider", provider),
                ("$from", since)
            );
        var result = new Dictionary<string, ProviderDegradation>(StringComparer.Ordinal);
        foreach (var group in rows.GroupBy(row => Text(row[0]), StringComparer.Ordinal))
        {
            var samples = group
                .Select(row => new ProviderCallSample(
                    Text(row[1]),
                    row[2] as string,
                    Int(row[3]) is not 0,
                    Text(row[4]) is ProviderCallResults.Skipped
                ))
                .ToList();
            if (ProviderDegradation.Assess(samples) is { } degraded)
            {
                result[group.Key] = degraded;
            }
        }

        return result;
    }
}
