using System.Diagnostics;
using System.Globalization;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;

namespace Harness.Infrastructure.Findings;

public sealed partial class FindingSets
{
    /// <summary>What the sync did to the problems of Helm charts (TASK-0307); empty without a chart.</summary>
    public string ChartsSummary { get; private set; } = "";

    /// <summary>Whether a chart was left out for want of time, so that the next sync has to look again.</summary>
    private bool _chartsWait;

    /// <summary>
    /// Problems of the repository's Helm charts, if enabled. Whatever goes wrong with a chart never fails the sync:
    /// then the stored findings stand.
    /// </summary>
    private async Task<IReadOnlyList<ArchitectureFinding>> ChartsAsync(
        ArchitectureReader reader,
        IReadOnlyList<Finding> stored,
        CancellationToken token
    )
    {
        var settings = ArchitectureSettings().Deployment;
        if (!settings.Enabled || root.Length is 0)
        {
            return [];
        }

        var start = Stopwatch.GetTimestamp();
        var before = stored.Where(one => one.Source.Tool is ChartProblems.Tool).ToArray();
        try
        {
            var repository = await reader.RepositoryAsync(Current, token).ConfigureAwait(false);
            if (ArchitectureSections.Deployment(repository).Length is 0)
            {
                return [];
            }

            var charts = new ChartProblems(new HelmRenderer(), HelmChartCache.For(globalConfigurationPath), settings);
            // rendering is work, not waiting: it goes on beside what the providers are asked
            var read = await Task.Run(() => charts.ReadAsync(repository, token), token).ConfigureAwait(false);
            _chartsWait = read.Unread.Count > 0;
            ChartsSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"{read.Findings.Count} problem{(read.Findings.Count is 1 ? "" : "s")} in {read.Charts} chart{(read.Charts is 1 ? "" : "s")}, {Stopwatch.GetElapsedTime(start).TotalSeconds:0.0} s"
            );
            if (_chartsWait)
            {
                ChartsSummary +=
                    "; no time left to render "
                    + string.Join(", ", read.Unread.Select(one => one.Length > 0 ? one : "."));
            }

            var have = read.Findings.Select(one => one.Key).ToHashSet(StringComparer.Ordinal);
            return [.. read.Findings, .. before.Where(one => read.Stands(one) && !have.Contains(one.Key))];
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // the kind of error only: a message can quote a file, and a chart's files can hold secrets
            _chartsWait = true;
            ChartsSummary = $"not read ({error.GetType().Name}); the problems found before stand";
            return before;
        }
    }
}
