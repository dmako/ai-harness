using System.Text.Json.Nodes;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Projects;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>GET helm: the repository's charts, each with the environments it can be rendered for (TASK-0305).</summary>
    private async Task<JsonNode?> HelmChartsAsync(JsonObject project, CancellationToken token)
    {
        var member = HelmProject(project);
        async Task<JsonNode?> ReadAsync() =>
            UiJson.Node(HelmReader.Charts(await AnalysisRepository.OpenAsync(member.Root, token), token));
        return views is null
            ? await ReadAsync()
            : await views.TreeViewAsync("helm:" + member.Id, [member], ReadAsync, token);
    }

    /// <summary>
    /// GET helm/deployment?chart=path&amp;environment=id: what the chart deploys there, its resources and links without
    /// their YAML, beside the templates that failed and the dependencies.
    /// </summary>
    private async Task<JsonNode?> HelmDeploymentAsync(
        JsonObject project,
        UiReadRequest request,
        CancellationToken token
    ) => UiJson.Node((await RenderedAsync(project, request, "environment", token)).Deployment);

    /// <summary>GET helm/resource?chart=path&amp;environment=id&amp;id=resource: one resource with its YAML.</summary>
    private async Task<JsonNode?> HelmResourceAsync(
        JsonObject project,
        UiReadRequest request,
        CancellationToken token
    ) =>
        UiJson.Node(
            (await RenderedAsync(project, request, "environment", token)).Resource(request.Parameter("id"))
                ?? throw new UiRequestException(404, "the chart renders no resource with that id")
        );

    /// <summary>GET helm/compare?chart=path&amp;from=id&amp;to=id: what differs between two environments of a chart.</summary>
    private async Task<JsonNode?> HelmCompareAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        var from = RenderedAsync(project, request, "from", token);
        var to = RenderedAsync(project, request, "to", token);
        await Task.WhenAll(from, to);
        return UiJson.Node(HelmRendered.Compare(await from, await to, token));
    }

    /// <summary>
    /// The chart rendered for the environment that a parameter names: from the view cache while the repository and the
    /// downloaded charts are unchanged. The environment is looked up among those found, so no request names a file.
    /// </summary>
    private async Task<HelmRendered> RenderedAsync(
        JsonObject project,
        UiReadRequest request,
        string parameter,
        CancellationToken token
    )
    {
        var member = HelmProject(project);
        var (chart, environment) = (request.Parameter("chart"), request.Parameter(parameter));
        async Task<HelmRendered> RenderAsync(CancellationToken stop) =>
            await HelmReader.ReadAsync(await AnalysisRepository.OpenAsync(member.Root, stop), chart, environment, stop);
        return views is null
            ? await RenderAsync(token)
            : await views.HelmAsync(member, chart + "\n" + environment, HelmCharts.State(), RenderAsync, token);
    }

    private static ViewMember HelmProject(JsonObject project) =>
        new(UiProjectCatalog.Text(project, "id"), UiProjectCatalog.Text(project, "root"), "");

    private HelmDeploymentReader HelmReader => new(new HelmRenderer(), HelmCharts);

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
