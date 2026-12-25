using System.Text.Json;

namespace Harness.Ui.Api;

/// <summary>What a repository deploys: its Helm charts, rendered by the server for an environment.</summary>
public sealed partial class HarnessApi
{
    public Task<HelmCharts> HelmChartsAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "helm"), UiJsonContext.Default.HelmCharts, token);

    public Task<Deployment> DeploymentAsync(
        string projectId,
        string chart,
        string environment,
        CancellationToken token
    ) =>
        GetAsync(
            Project(projectId, $"helm/deployment?chart={Escape(chart)}&environment={Escape(environment)}"),
            UiJsonContext.Default.Deployment,
            token
        );

    /// <summary>One declared resource with its YAML; a Secret's values are not in it.</summary>
    public Task<ResourceText> DeployedResourceAsync(
        string projectId,
        string chart,
        string environment,
        string resource,
        CancellationToken token
    ) =>
        GetAsync(
            Project(
                projectId,
                $"helm/resource?chart={Escape(chart)}&environment={Escape(environment)}&id={Escape(resource)}"
            ),
            UiJsonContext.Default.ResourceText,
            token
        );

    /// <summary>What is added, removed or changed in <paramref name="to"/>, seen from <paramref name="from"/>.</summary>
    public Task<DeploymentComparison> CompareDeploymentsAsync(
        string projectId,
        string chart,
        string from,
        string to,
        CancellationToken token
    ) =>
        GetAsync(
            Project(projectId, $"helm/compare?chart={Escape(chart)}&from={Escape(from)}&to={Escape(to)}"),
            UiJsonContext.Default.DeploymentComparison,
            token
        );

    /// <summary>Where the chart's dependencies stand with these value files; it asks no chart repository.</summary>
    public Task<HelmDependencyReport> HelmDependenciesAsync(
        string projectId,
        string chart,
        IReadOnlyList<string> values,
        CancellationToken token
    ) =>
        GetAsync(
            Project(projectId, $"helm/dependencies?chart={Escape(chart)}&values={Escape(string.Join(',', values))}"),
            UiJsonContext.Default.HelmDependencyReport,
            token
        );

    /// <summary>
    /// Downloads the missing dependencies from the hosts the user agreed to; refused with status 409 when a chart would
    /// come from another one. Cancelling the token ends the download.
    /// </summary>
    public async Task<HelmDownloadAnswer> DownloadChartsAsync(
        string projectId,
        HelmDownloadRequest request,
        CancellationToken token
    )
    {
        var answer = await PostAsync(
            Project(projectId, "helm/download"),
            request,
            UiJsonContext.Default.HelmDownloadRequest,
            token,
            Longest
        );
        return answer.ValueKind is JsonValueKind.Object
            ? JsonSerializer.Deserialize(answer, UiJsonContext.Default.HelmDownloadAnswer)
                ?? throw new HarnessApiException("helm/download: empty answer")
            : throw new HarnessApiException("helm/download: empty answer");
    }

    private static string Escape(string text) => Uri.EscapeDataString(text);
}
