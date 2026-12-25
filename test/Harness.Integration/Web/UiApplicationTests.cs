using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Infrastructure.Findings;
using Harness.Integration.Registries;
using Harness.Integration.Sync;
using Harness.Ui.Api;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// Argo CD applications and plain manifests of a repository without a chart, over a real sync and a real harness ui
/// (TASK-0308): what is asked of the network, what is answered, and that no planted value or login gets anywhere.
/// </summary>
[Collection("Provider processes")]
public sealed class UiApplicationTests
{
    private const string Planted = "Pl4nted-Value-9";
    private const string Login = "r0b0t-l0gin-7";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Web = """
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: web}
        spec:
          replicas: {{ .Values.replicas }}
          template:
            metadata: {labels: {app: web}}
            spec: {containers: [{name: web, image: "web:1", envFrom: [{secretRef: {name: login}}]}]}
        ---
        apiVersion: v1
        kind: Secret
        metadata: {name: login}
        stringData: {password: "{{ .Values.password }}"}
        """;

    private static async Task<SyncFixture> PlatformAsync(string repository)
    {
        var fixture = await SyncFixture.CreateAsync();
        File.Delete(Path.Combine(fixture.Root, "a.cs"));
        File.Delete(Path.Combine(fixture.Root, "b.cs"));
        fixture.Write(
            "apps/web.yaml",
            Application(
                "web",
                2,
                $$"""{repoURL: "{{repository}}", chart: web, targetRevision: 1.x, helm: {valuesObject: {replicas: 3, password: {{Planted}} }, parameters: [{name: token, value: {{Planted}} }]} }"""
            )
        );
        fixture.Write(
            "apps/elsewhere.yaml",
            Application(
                "elsewhere",
                0,
                $$"""{repoURL: "https://robot:{{Login}}@git.example.test/team/other.git", path: deploy}"""
            )
        );
        fixture.Write(
            "apps/config.yaml",
            Application("config", -1, """{repoURL: "https://git.example.test/team/platform.git", path: config}""")
        );
        fixture.Write(
            "config/all.yaml",
            $$"""
            apiVersion: v1
            kind: Secret
            metadata:
              name: pull
              annotations: {kubectl.kubernetes.io/last-applied-configuration: '{"a":"{{Planted}}"}' }
            data: {token: {{Convert.ToBase64String(Encoding.UTF8.GetBytes(Planted))}} }
            stringData:
              other: {{Planted}}
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: proxy}
            spec:
              template:
                metadata: {labels: {app: proxy} }
                spec: {containers: [{name: proxy, image: "proxy:latest", envFrom: [{secretRef: {name: pull} }]}]}
            """
        );
        fixture.Write("config/broken.yaml", $"apiVersion: v1\nkind: Secret\nstringData: {{a: *{Planted}\n");
        fixture.Write("compose.yaml", "services: {db: {image: postgres}}\n");
        fixture.Write(".github/workflows/ci.yaml", "on: push\njobs: {}\n");
        (
            await fixture.ProcessAsync(
                "git",
                [
                    "-C",
                    fixture.Root,
                    "remote",
                    "add",
                    "origin",
                    $"https://robot:{Login}@git.example.test/team/platform.git",
                ]
            )
        )
            .Code.Should()
            .Be(0);
        await fixture.CommitAsync("platform");
        return fixture;
    }

    private static string Application(string name, int wave, string source) =>
        $$"""
            apiVersion: argoproj.io/v1alpha1
            kind: Application
            metadata: {name: {{name}}, annotations: {argocd.argoproj.io/sync-wave: "{{wave}}"} }
            spec:
              project: default
              source: {{source}}
              destination: {server: https://kubernetes.default.svc, namespace: {{name}} }
            """;

    [Fact]
    public async Task ApplicationsAreDrawnOnlyAfterAnAgreedDownloadAndNoValueOrLoginGetsOut()
    {
        await using var charts = new ChartServer();
        ChartFiles.Repository(charts, "/charts", "web", "1.4.0", ChartFiles.Install("web", "1.4.0", Web));
        using var fixture = await PlatformAsync(charts.Url + "/charts");
        var sync = await fixture.CliAsync("sync");
        sync.Code.Should().Be(0, sync.Error);
        using var http = new SocketsHttpHandler();
        using var answers = new RecordingHandler(http);
        await using var server = await UiFixture.StartAsync(fixture);
        using var client = new HttpClient(answers) { BaseAddress = server.Client.BaseAddress };
        var api = new HarnessApi(client) { Origin = "http://" + server.Client.BaseAddress!.Authority };
        var id = (await api.ProjectsAsync(Token))[0].Id;

        var structure = await api.StructureAsync(id, Token);
        (structure.Deployment, structure.HasCode).Should().Be(("kubernetes", false));
        var list = await api.HelmChartsAsync(id, Token);
        list.Charts.Should().BeEmpty();
        list.Applications.Select(one => $"{one.Wave} {one.Name} {one.Sources[0].Kind}")
            .Should()
            .Equal("-1 config local", "0 elsewhere external", "2 web chart");
        list.Applications[1].Sources[0].Repository.Should().Be("https://git.example.test/team/other.git");
        list.Manifests.Should().ContainSingle().Which.Path.Should().Be("config");
        (await api.ArgoLinksAsync(id, Token)).Links.Should().BeEmpty();

        // a local path is drawn, whatever one broken file does; and as a folder of manifests the same
        foreach (var from in new[] { App("config"), new DeployedFrom(DeployedKind.Manifests, "config") })
        {
            var config = await api.DeploymentAsync(id, from, Token);
            config.Resources.Select(one => one.Id).Should().BeEquivalentTo("Secret/pull", "Deployment.apps/proxy");
            config.Links.Should().ContainSingle();
            config.Failures.Should().ContainSingle().Which.File.Should().Be("config/broken.yaml");
            var secret = await api.DeployedResourceAsync(id, from, "Secret/pull", Token);
            secret.Resource.Keys.Should().BeEquivalentTo("token", "other");
            secret.Yaml.Should().Contain("(hidden)");
        }

        (await api.DeploymentAsync(id, App("elsewhere"), Token)).Resources.Should().BeEmpty();
        var own = await api.DeployedResourceAsync(id, App("web"), null, Token);
        own.Yaml.Should().Contain("kind: Application").And.Contain("replicas: (hidden)");
        await api.DeployedResourceAsync(id, App("elsewhere"), null, Token);

        // a registry's chart: named, asked for, agreed to, drawn
        var before = await api.DeploymentAsync(id, App("web"), Token);
        before.Resources.Should().BeEmpty();
        before.Dependencies.Should().ContainSingle().Which.State.Should().Be("missing");
        var host = before.Downloads.Should().ContainSingle().Subject.Host;
        host.Should().Be(charts.Host);
        var refused = async () =>
            await api.DownloadChartsAsync(id, new() { Application = "web", Hosts = ["other.example.test"] }, Token);
        (await refused.Should().ThrowAsync<HarnessApiException>())
            .Which.Status.Should()
            .Be((int)HttpStatusCode.Conflict);
        charts.Requests.Should().BeEmpty("neither a sync nor a page nor a refused request asks a repository");
        (await api.ApplicationChartsAsync(id, "web", Token)).Downloads.Should().ContainSingle();
        var answer = await api.DownloadChartsAsync(id, new() { Application = "web", Hosts = [host] }, Token);
        answer.Downloaded.Should().Equal("web 1.4.0");
        charts.Requests.Should().HaveCount(2);
        var after = await api.DeploymentAsync(id, App("web"), Token);
        after.Resources.Select(one => one.Id).Should().BeEquivalentTo("Deployment.apps/web", "Secret/login");
        after.Resources.Single(one => one.Kind is "Deployment").Replicas.Should().Be("3", "the inline values are used");
        (await api.DeployedResourceAsync(id, App("web"), "Secret/login", Token)).Yaml.Should().Contain("(hidden)");
        charts.Requests.Should().HaveCount(2);

        // findings, and the lines they point at
        using (var database = fixture.Database())
        {
            var findings = new FindingStore(database).Current(Token).Findings;
            findings.Select(one => one.Kind).Should().Contain(["application-revision", "container-image"]);
            foreach (var evidence in findings.SelectMany(one => one.Evidence ?? []))
            {
                await client.GetStringAsync($"/api/projects/{id}/snippet?at={Uri.EscapeDataString(evidence)}", Token);
            }
        }

        foreach (var file in new[] { "config/all.yaml:9", "apps/web.yaml:6", "apps/elsewhere.yaml:6" })
        {
            await client.GetStringAsync($"/api/projects/{id}/snippet?at={Uri.EscapeDataString(file)}", Token);
        }

        answers.Bodies.Should().HaveCountGreaterThan(15);
        answers
            .Bodies.Append(sync.Output)
            .Append(sync.Error)
            .Append(await server.StopAsync())
            .Where(Leaks)
            .Should()
            .BeEmpty();
        // the user's folder with the caches, and the project's state with its database and logs
        foreach (
            var file in new[] { fixture.Global, Path.Combine(fixture.Root, ".harness") }.SelectMany(folder =>
                Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            )
        )
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Token);
            Leaks(Encoding.UTF8.GetString(bytes.ToArray())).Should().BeFalse(file);
        }
    }

    [Fact]
    public async Task AChartOfARegisteredProjectIsLinkedAndOneThatOnlyHasItsNameIsNot()
    {
        await using var charts = new ChartServer();
        using var fixture = await PlatformAsync("https://charts.example.test/team");
        var second = Path.Combine(fixture.DirectoryRoot, "web");
        Directory.CreateDirectory(Path.Combine(second, "deploy", "templates"));
        await File.WriteAllTextAsync(
            Path.Combine(second, "deploy", "Chart.yaml"),
            "apiVersion: v2\nname: web\nversion: 1.4.0\n",
            Token
        );
        (await fixture.ProcessAsync("git", ["-C", second, "init", "-b", "main"])).Code.Should().Be(0);
        await fixture.Lifecycle.InitAsync(second, cancellationToken: Token);
        await using var server = await UiFixture.StartAsync(fixture);
        var api = new HarnessApi(server.Client);
        var projects = await api.ProjectsAsync(Token);
        var id = projects.Single(one => Path.GetFileName(one.Root) == Path.GetFileName(fixture.Root)).Id;

        (await api.ArgoLinksAsync(id, Token)).Links.Should().BeEmpty("a name alone proves nothing");
        await RemoteAsync("https://git.other.test/people/web.git");
        (await api.ArgoLinksAsync(id, Token)).Links.Should().BeEmpty();
        await fixture.ProcessAsync("git", ["-C", second, "remote", "remove", "origin"]);
        await RemoteAsync("git@git.example.test:team/web.git");
        var link = (await api.ArgoLinksAsync(id, Token)).Links.Should().ContainSingle().Subject;
        (link.Application, link.Source, link.Name, link.Chart).Should().Be(("web", 0, "web", "deploy"));
        link.Project.Should().Be(projects.Single(one => one.Id != id).Id);
        charts.Requests.Should().BeEmpty();

        async Task RemoteAsync(string address) =>
            (await fixture.ProcessAsync("git", ["-C", second, "remote", "add", "origin", address])).Code.Should().Be(0);
    }

    private static DeployedFrom App(string id) => new(DeployedKind.Application, id);

    private static bool Leaks(string text) =>
        text.Contains(Planted, StringComparison.Ordinal)
        || text.Contains(Login, StringComparison.Ordinal)
        || text.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(Planted)), StringComparison.Ordinal);

    /// <summary>Keeps every answer as it came.</summary>
    private sealed class RecordingHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync(cancellationToken);
            Bodies.Add(await response.Content.ReadAsStringAsync(cancellationToken));
            return response;
        }
    }
}
