using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Argo;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Projects;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>
    /// GET helm: the repository's charts, each with the environments it can be rendered for (TASK-0305), and its Argo CD
    /// applications and folders of plain manifests (TASK-0308).
    /// </summary>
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
    /// GET helm/links: which sources of the repository's applications are a chart of a registered project. It reads the
    /// charts and the Git configuration of the projects on this machine, and sends no request.
    /// </summary>
    private async Task<JsonNode?> HelmLinksAsync(JsonObject project, CancellationToken token)
    {
        var applications = Applications(await HelmChartsAsync(project, token));
        if (!applications.SelectMany(one => one.Sources).Any(ProjectCharts.Asks))
        {
            return UiJson.Node(new ArgoProjectLinks([]));
        }

        using var few = new SemaphoreSlim(4);
        async Task<ArgoProject?> ReadAsync(JsonObject one)
        {
            await few.WaitAsync(token);
            try
            {
                var charts = (await HelmChartsAsync(one, token))?["charts"]?.AsArray() ?? [];
                return ArgoProject.Of(
                    UiProjectCatalog.Text(one, "id"),
                    NameOf(one),
                    UiProjectCatalog.Text(one, "root"),
                    [
                        .. charts
                            .Select(chart => HarnessJson.Deserialize<HelmChartInfo>(chart?["chart"], UiJson.Options))
                            .OfType<HelmChartInfo>(),
                    ]
                );
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // a project that is gone or cannot be read has no link, and takes none from the others
                return null;
            }
            finally
            {
                few.Release();
            }
        }

        var projects = await Task.WhenAll(catalog.Registered().Select(ReadAsync));
        return UiJson.Node(new ArgoProjectLinks(ProjectCharts.Find(applications, [.. projects.OfType<ArgoProject>()])));
    }

    /// <summary>What the page calls a project: its title, its short name, else its folder's name.</summary>
    private static string NameOf(JsonObject project) =>
        new[]
        {
            UiProjectCatalog.Text(project, "title"),
            UiProjectCatalog.Text(project, "name"),
            Path.GetFileName(Path.TrimEndingDirectorySeparator(UiProjectCatalog.Text(project, "root"))),
        }.FirstOrDefault(name => name.Length > 0)
        ?? "";

    private static IReadOnlyList<ArgoApplication> Applications(JsonNode? list) =>
        [
            .. (list?["applications"]?.AsArray() ?? [])
                .Select(one => HarnessJson.Deserialize<ArgoApplication>(one, UiJson.Options))
                .OfType<ArgoApplication>(),
        ];

    /// <summary>
    /// GET helm/deployment?chart=path&amp;environment=id, or ?application=id, or ?manifests=folder (. for the root):
    /// what the chart deploys there, the application, or the folder; its resources and links without their YAML, beside
    /// what failed and the dependencies.
    /// </summary>
    private async Task<JsonNode?> HelmDeploymentAsync(
        JsonObject project,
        UiReadRequest request,
        CancellationToken token
    ) => UiJson.Node((await RenderedAsync(project, request, "environment", token)).Deployment);

    /// <summary>
    /// GET helm/resource with the parameters of helm/deployment and id=resource: one resource with its YAML. With an
    /// application and no id it is the application's own document, without the values it gives.
    /// </summary>
    private async Task<JsonNode?> HelmResourceAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        var id = request.Parameter("id");
        if (id.Length is 0 && request.Parameter("application") is { Length: > 0 } application)
        {
            var repository = await AnalysisRepository.OpenAsync(UiProjectCatalog.Text(project, "root"), token);
            return UiJson.Node(
                HelmDeploymentReader.ApplicationText(repository, application, token)
                    ?? throw new UiRequestException(404, "harness cannot read the application's document")
            );
        }

        return UiJson.Node(
            (await RenderedAsync(project, request, "environment", token)).Resource(id)
                ?? throw new UiRequestException(404, "nothing deployed has that id")
        );
    }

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
        var (application, folder) = (request.Parameter("application"), request.Parameter("manifests"));
        var (chart, environment) = (request.Parameter("chart"), request.Parameter(parameter));
        async Task<HelmRendered> RenderAsync(CancellationToken stop)
        {
            var repository = await AnalysisRepository.OpenAsync(member.Root, stop);
            return (application, folder) switch
            {
                ({ Length: > 0 }, _) => await HelmReader.ReadApplicationAsync(repository, application, stop),
                (_, { Length: > 0 }) => HelmDeploymentReader.ReadManifests(
                    repository,
                    folder is "." ? "" : folder,
                    stop
                ),
                _ => await HelmReader.ReadAsync(repository, chart, environment, stop),
            };
        }

        var name = (application, folder) switch
        {
            ({ Length: > 0 }, _) => "application\n" + application,
            (_, { Length: > 0 }) => "manifests\n" + folder,
            _ => chart + "\n" + environment,
        };
        return views is null
            ? await RenderAsync(token)
            : await views.HelmAsync(member, name, HelmCharts.State(), RenderAsync, token);
    }

    private static ViewMember HelmProject(JsonObject project) =>
        new(UiProjectCatalog.Text(project, "id"), UiProjectCatalog.Text(project, "root"), "");

    private HelmDeploymentReader HelmReader => new(new HelmRenderer(), HelmCharts);

    /// <summary>
    /// GET helm/dependencies?chart=path&amp;values=file,…: where each dependency of a chart stands with these value files,
    /// and which hosts a download would ask for which charts (TASK-0304); with ?application=id the same for the charts
    /// that an application names. It reads the repository and the user's cache
    /// of charts and sends no request.
    /// </summary>
    private async Task<JsonNode?> HelmDependenciesAsync(
        JsonObject project,
        UiReadRequest request,
        CancellationToken token
    )
    {
        var repository = await AnalysisRepository.OpenAsync(UiProjectCatalog.Text(project, "root"), token);
        if (request.Parameter("application") is { Length: > 0 } application)
        {
            return UiJson.Node(HelmReader.ApplicationCharts(repository, application, token));
        }

        var chart = HelmRequest(request.Parameter("chart"), Split(request.Parameter("values")));
        return UiJson.Node(new HelmDependencyReader(HelmCharts).Read(repository, chart, token));
    }

    /// <summary>
    /// POST helm/download with {"chart", "values", "hosts"}, or {"application", "hosts"}: downloads the chart's missing
    /// dependencies, or the charts an application names in its file (no request names a repository), into the user's
    /// cache, from the hosts that helm/dependencies named and the user agreed to. The one place harness ui asks a chart
    /// repository; closing the request stops it.
    /// </summary>
    private async Task<JsonNode?> HelmDownloadAsync(JsonObject project, UiWriteRequest request, CancellationToken token)
    {
        var fields = new UiWriteBody(request.Body, "chart", "values", "hosts", "application");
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
            var downloader = new HelmChartDownloader(HelmCharts);
            if (fields.Text("application") is { Length: > 0 } application)
            {
                return UiJson.Node(
                    await downloader.DownloadApplicationAsync(repository, application, fields.List("hosts"), token)
                );
            }

            return UiJson.Node(
                await downloader.DownloadAsync(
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
