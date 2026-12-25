using System.Text.Json;

namespace Harness.Ui.Api;

/// <summary>What a repository deploys: its Helm charts, applications and manifests, read by the server.</summary>
public sealed partial class HarnessApi
{
    public Task<HelmCharts> HelmChartsAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "helm"), UiJsonContext.Default.HelmCharts, token);

    /// <summary>Which charts of the applications are those of another project on this machine; asks no network.</summary>
    public Task<ArgoProjectLinks> ArgoLinksAsync(string projectId, CancellationToken token) =>
        GetAsync(Project(projectId, "helm/links"), UiJsonContext.Default.ArgoProjectLinks, token);

    public Task<Deployment> DeploymentAsync(string projectId, DeployedFrom from, CancellationToken token) =>
        GetAsync(Project(projectId, "helm/deployment?" + from.Query), UiJsonContext.Default.Deployment, token);

    /// <summary>
    /// One declared resource with its YAML; a Secret's values are not in it. Without a
    /// <paramref name="resource"/> an application's own document, without the values it gives.
    /// </summary>
    public Task<ResourceText> DeployedResourceAsync(
        string projectId,
        DeployedFrom from,
        string? resource,
        CancellationToken token
    ) =>
        GetAsync(
            Project(projectId, $"helm/resource?{from.Query}{(resource is null ? "" : "&id=" + Escape(resource))}"),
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

    /// <summary>Where the charts an application names stand; it asks no chart repository.</summary>
    public Task<HelmDependencyReport> ApplicationChartsAsync(
        string projectId,
        string application,
        CancellationToken token
    ) =>
        GetAsync(
            Project(projectId, "helm/dependencies?application=" + Escape(application)),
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
