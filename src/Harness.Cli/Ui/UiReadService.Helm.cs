using System.Text.Json.Nodes;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>
    /// GET helm/dependencies?chart=path&amp;values=file,…: where each dependency of a chart stands with these value files,
    /// and which hosts a download would ask for which charts (TASK-0304). It reads the repository and the user's cache
    /// of charts and sends no request.
    /// </summary>
    private async Task<JsonNode?> HelmDependenciesAsync(
        JsonObject project,
        UiReadRequest request,
        CancellationToken token
    )
    {
        var repository = await AnalysisRepository.OpenAsync(UiProjectCatalog.Text(project, "root"), token);
        var chart = HelmRequest(request.Parameter("chart"), Split(request.Parameter("values")));
        return UiJson.Node(new HelmDependencyReader(HelmCharts).Read(repository, chart, token));
    }

    /// <summary>
    /// POST helm/download with {"chart", "values", "hosts"}: downloads the chart's missing dependencies into the user's
    /// cache, from the hosts that helm/dependencies named and the user agreed to. The one place harness ui asks a chart
    /// repository; closing the request stops it.
    /// </summary>
    private async Task<JsonNode?> HelmDownloadAsync(JsonObject project, UiWriteRequest request, CancellationToken token)
    {
        var fields = new UiWriteBody(request.Body, "chart", "values", "hosts");
        var root = UiProjectCatalog.Text(project, "root");
        if (!PackagesEnabled(root))
        {
            throw new UiRequestException(
                400,
                "package lookups are off ([architecture.packages] enabled = false), so no chart is downloaded"
            );
        }

        var repository = await AnalysisRepository.OpenAsync(root, token);
        try
        {
            return UiJson.Node(
                await new HelmChartDownloader(HelmCharts).DownloadAsync(
                    repository,
                    HelmRequest(fields.Text("chart"), fields.List("values")),
                    fields.List("hosts"),
                    token
                )
            );
        }
        catch (HelmHostsException error)
        {
            throw new UiRequestException(409, error.Message + ": read helm/dependencies again and agree to them");
        }
    }

    private HelmChartCache HelmCharts => HelmChartCache.For(lifecycle.GlobalConfigurationPath);

    private static HelmRenderRequest HelmRequest(string chart, IReadOnlyList<string> values) =>
        new(chart) { ValueFiles = values };
}
