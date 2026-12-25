using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Integration.Registries;
using Harness.Integration.Sync;
using Harness.Ui.Api;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// A chart's dependencies against a real harness ui and a local chart repository (TASK-0304): neither a sync nor a
/// read asks the repository, a requested download does, and only with the protection of harness ui's writes.
/// </summary>
[Collection("Provider processes")]
public sealed class UiHelmTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnlyTheRequestedDownloadAsksTheRepository()
    {
        await using var charts = new ChartServer();
        ChartFiles.Repository(charts, "/charts", "library", "1.4.0");
        using var fixture = await SyncFixture.CreateAsync();
        WriteChart(fixture.Root, charts.Url);
        await fixture.CommitAsync("chart");
        var second = Path.Combine(fixture.DirectoryRoot, "second");
        WriteChart(second, charts.Url);
        (await fixture.ProcessAsync("git", ["-C", second, "init", "-b", "main"])).Code.Should().Be(0);
        await fixture.Lifecycle.InitAsync(second, cancellationToken: Token);

        // a sync, as the CLI runs it
        var sync = await fixture.CliAsync("sync");
        sync.Code.Should().Be(0, sync.Error);

        await using var server = await UiFixture.StartAsync(fixture);
        var projects = (await GetAsync(server, "/api/projects"))!["projects"]!.AsArray();
        var root = "/api/projects/" + projects.Single(one => Is(one!, fixture.Root))!["id"];
        var other = "/api/projects/" + projects.Single(one => Is(one!, second))!["id"];

        // opening pages
        foreach (var page in new[] { "summary", "structure", "architecture", "stack", "health", "packages" })
        {
            await GetAsync(server, $"{root}/{page}");
        }

        const string Read = "/helm/dependencies?chart=deploy&values=deploy/values-test.yaml";
        var before = await GetAsync(server, root + Read);
        States(before!).Should().Equal("library|1.4.x||missing", "optional|1.x||disabled", "folder|1.x||missing");
        before!["downloads"]!.ToJsonString().Should().Be($$"""[{"host":"{{charts.Host}}","charts":["library"]}]""");
        before["dependencies"]![2]!["problem"]!["kind"]!.GetValue<string>().Should().Be("repository");
        charts.Requests.Should().BeEmpty("neither a sync nor opening a page downloads");

        // the same protection as every write, and the hosts the user agreed to
        const string Values = "\"values\":[\"deploy/values-test.yaml\"]";
        var body = $$"""{"chart":"deploy",{{Values}},"hosts":["{{charts.Host}}"]}""";
        (await PostAsync(server, root, body, header: false)).Status.Should().Be(HttpStatusCode.Forbidden);
        (await PostAsync(server, root, body, origin: "http://elsewhere.example.test"))
            .Status.Should()
            .Be(HttpStatusCode.Forbidden);
        (await server.Client.GetAsync(root + "/helm/download", Token)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var unnamed = await PostAsync(server, root, $$"""{"chart":"deploy",{{Values}},"hosts":[]}""");
        unnamed.Status.Should().Be(HttpStatusCode.Conflict);
        unnamed.Body["error"]!.GetValue<string>().Should().Contain(charts.Host);
        (await PostAsync(server, root, """{"chart":"absent","hosts":[]}"""))
            .Status.Should()
            .Be(HttpStatusCode.BadRequest);
        charts.Requests.Should().BeEmpty();

        var status = await StatusAsync(fixture);
        var (code, result) = await PostAsync(server, root, body);

        code.Should().Be(HttpStatusCode.OK, result.ToJsonString());
        result["downloaded"]!.ToJsonString().Should().Be("""["library 1.4.0"]""");
        result["contacted"]!.ToJsonString().Should().Be($"[\"{charts.Host}\"]");
        States(result["report"]!)
            .Should()
            .Equal("library|1.4.x|1.4.0|cached", "optional|1.x||disabled", "folder|1.x||missing");
        charts
            .Requests.Select(one => one.Split(' ')[1])
            .Should()
            .Equal("/charts/index.yaml", "/charts/library-1.4.0.tgz");
        (await StatusAsync(fixture)).Should().Be(status, "nothing is written into the repository");
        Directory
            .EnumerateFiles(Path.Combine(fixture.Global, "cache", "helm"), "*.tgz", SearchOption.AllDirectories)
            .Should()
            .ContainSingle();

        // the next read, a render and another project use the cache
        States((await GetAsync(server, root + Read))!)[0].Should().Be("library|1.4.x|1.4.0|cached");
        States((await GetAsync(server, other + Read))!)[0].Should().Be("library|1.4.x|1.4.0|cached");
        var repository = await AnalysisRepository.OpenAsync(second, Token);
        var reader = new HelmDependencyReader(HelmChartCache.For(Path.Combine(fixture.Global, "config.toml")));
        var request = reader.Supply(repository, new("deploy") { ValueFiles = ["deploy/values-test.yaml"] }, Token);
        var rendered = await new HelmRenderer().RenderAsync(repository, request, Token);
        rendered.Manifests.Should().ContainSingle().Which.Text.Should().Contain("at: 1.4.0");
        charts.Requests.Should().HaveCount(2);

        // lookups turned off: no download either
        await File.AppendAllTextAsync(
            Path.Combine(fixture.Root, ".harness", "config.toml"),
            "\n[architecture.packages]\nenabled = false\n",
            Token
        );
        var off = await PostAsync(server, root, body);
        off.Status.Should().Be(HttpStatusCode.BadRequest);
        off.Body["error"]!.GetValue<string>().Should().Contain("package lookups are off");
    }

    /// <summary>
    /// The charts, a deployment, one resource and a comparison as a page asks for them, with a value of a Secret planted
    /// where it could get out: no answer, output or file of harness has it (TASK-0305).
    /// </summary>
    [Fact]
    public async Task ADeploymentIsAnsweredWithoutYamlAndWithoutAValueOfASecret()
    {
        const string Planted = "Pl4nted-Value-9";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Planted));
        bool Leaks(string text) =>
            text.Contains(Planted, StringComparison.Ordinal) || text.Contains(encoded, StringComparison.Ordinal);
        await using var charts = new ChartServer();
        using var fixture = await SyncFixture.CreateAsync();
        WriteShop(fixture, charts.Url, Planted);
        await fixture.CommitAsync("chart");
        (await fixture.CliAsync("sync")).Code.Should().Be(0);
        await using var server = await UiFixture.StartAsync(fixture);
        var projects = (await GetAsync(server, "/api/projects"))!["projects"]!.AsArray();
        var root = "/api/projects/" + projects.Single(one => Is(one!, fixture.Root))!["id"] + "/helm";
        List<string> answers = [];
        async Task<JsonNode> AskAsync(string path)
        {
            var answer = (await GetAsync(server, root + path))!;
            answers.Add(answer.ToJsonString());
            return answer;
        }

        var list = await AskAsync("");
        list["charts"]![0]!["chart"]!["path"]!.GetValue<string>().Should().Be("chart");
        Texts(list["charts"]![0]!["environments"]!, one => $"{one["id"]}")
            .Should()
            .Equal("default", "values-broken.yaml", "values-dev.yaml", "values-prod.yaml");

        var dev = await AskAsync("/deployment?chart=chart&environment=values-dev.yaml");
        dev["environment"]!["value_files"]!.ToJsonString().Should().Be("""["chart/values-dev.yaml"]""");
        dev["namespace"]!.GetValue<string>().Should().Be("dev");
        Texts(dev["resources"]!, one => $"{one["id"]}")
            .Should()
            .BeEquivalentTo("Deployment.apps/web", "Service/web", "Secret/login");
        Texts(dev["links"]!, one => $"{one["from"]} {one["kind"]} {one["to"]}")
            .Should()
            .BeEquivalentTo("Deployment.apps/web uses Secret/login", "Service/web selects Deployment.apps/web");
        dev["dependencies"]![0]!["state"]!.GetValue<string>().Should().Be("missing");
        dev["downloads"]![0]!["host"]!.GetValue<string>().Should().Be(charts.Host);
        Texts(dev["failures"]!, one => $"{one["file"]} {one["kind"]}")
            .Should()
            .BeEquivalentTo(
                "templates/broken.yaml unknown",
                "templates/fail.yaml chart",
                "templates/library.yaml dependency"
            );
        dev.ToJsonString().Should().NotContain("apiVersion", "the YAML is read on its own").And.NotContain("yaml\":");

        const string One = "/resource?chart=chart&environment=values-dev.yaml&id=";
        var web = await AskAsync(One + "Deployment.apps/web");
        web["yaml"]!.GetValue<string>().Should().StartWith("apiVersion: apps/v1\nkind: Deployment\n");
        web["resource"]!["path"]!.GetValue<string>().Should().Be("chart/templates/web.yaml");
        web["resource"]!["images"]![0]!["image"]!.GetValue<string>().Should().Be("web:1");
        var secret = await AskAsync(One + "Secret/login");
        secret["resource"]!["keys"]!.ToJsonString().Should().Be("""["password","plain"]""");
        secret["yaml"]!.GetValue<string>().Should().Contain("password: (hidden)");

        var compared = await AskAsync("/compare?chart=chart&from=values-dev.yaml&to=values-prod.yaml");
        compared["changes"]!.AsArray().Should().ContainSingle();
        compared["changes"]![0]!["fields"]!
            .ToJsonString()
            .Should()
            .Be("""[{"path":"spec.template.spec.containers[web].image","from":"web:1","to":"web:2"}]""");
        compared["secrets"]!.ToJsonString().Should().Be("""["Secret/login"]""");
        compared["incomplete"]!.GetValue<bool>().Should().BeTrue();

        (await AskAsync("/deployment?chart=chart&environment=values-broken.yaml"))["failures"]!
            .AsArray()
            .Should()
            .ContainSingle();
        await AskAsync("/deployment?chart=chart");
        await AskAsync("/dependencies?chart=chart&values=chart/values-broken.yaml");
        foreach (
            var (path, status) in new[]
            {
                ("/deployment?chart=elsewhere", HttpStatusCode.BadRequest),
                ("/deployment?chart=chart&environment=chart/values-dev.yaml", HttpStatusCode.BadRequest),
                ("/deployment?chart=chart&environment=../secret.yaml", HttpStatusCode.BadRequest),
                (One + "Secret/none", HttpStatusCode.NotFound),
            }
        )
        {
            using var response = await server.Client.GetAsync(root + path, Token);
            response.StatusCode.Should().Be(status, path);
            answers.Add(await response.Content.ReadAsStringAsync(Token));
        }

        charts.Requests.Should().BeEmpty("only a requested download asks a repository");
        answers.Add(await server.StopAsync());
        answers.Where(Leaks).Should().BeEmpty();
        // the user's folder with the registry and caches, and the project's state with its database
        var files = new[] { fixture.Global, Path.Combine(fixture.Root, ".harness") }
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .ToArray();
        files.Select(Path.GetFileName).Should().Contain(Path.GetFileName(fixture.DatabasePath));
        foreach (var file in files)
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, Token);
            Leaks(Encoding.UTF8.GetString(bytes.ToArray())).Should().BeFalse(file);
            Leaks(Encoding.Unicode.GetString(bytes.ToArray())).Should().BeFalse(file);
        }
    }

    /// <summary>The UI's own contracts (strict about what must be there) against what harness ui answers (TASK-0306).</summary>
    [Fact]
    public async Task TheUisContractsReadADeploymentAndDownloadAChart()
    {
        await using var charts = new ChartServer();
        ChartFiles.Repository(charts, "/charts", "library", "1.4.0");
        using var fixture = await SyncFixture.CreateAsync();
        WriteShop(fixture, charts.Url, "planted");
        await fixture.CommitAsync("chart");
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (await GetAsync(server, "/api/projects"))!["projects"]![0]!["id"]!.GetValue<string>();
        var api = new HarnessApi(server.Client) { Origin = "http://" + server.Client.BaseAddress!.Authority };

        var structure = await api.StructureAsync(id, Token);
        (structure.Deployment, structure.HasCode).Should().Be(("helm", true));
        var entry = (await api.HelmChartsAsync(id, Token)).Charts.Should().ContainSingle().Subject;
        entry.Chart.Path.Should().Be("chart");
        entry.Environments.Should().Contain(one => one.Id == "values-dev.yaml");

        var chart = new DeployedFrom(DeployedKind.Chart, "chart", "values-dev.yaml");
        var dev = await api.DeploymentAsync(id, chart, Token);
        dev.Resources.Should().HaveCount(3);
        dev.Links.Should().HaveCount(2);
        dev.Failures.Should().HaveCount(3);
        dev.Dependencies.Should().ContainSingle(one => one.State == "missing");
        var secret = await api.DeployedResourceAsync(id, chart, "Secret/login", Token);
        secret.Yaml.Should().Contain("password: (hidden)");
        var compared = await api.CompareDeploymentsAsync(id, "chart", "values-dev.yaml", "values-prod.yaml", Token);
        compared.Changes.Should().ContainSingle();
        compared.Incomplete.Should().BeTrue();
        compared.Secrets.Should().Equal("Secret/login");

        IReadOnlyList<string> values = dev.Environment.ValueFiles;
        var before = await api.HelmDependenciesAsync(id, "chart", values, Token);
        var host = before.Downloads.Should().ContainSingle().Subject.Host;
        var refused = async () =>
            await api.DownloadChartsAsync(
                id,
                new()
                {
                    Chart = "chart",
                    Values = values,
                    Hosts = [],
                },
                Token
            );
        (await refused.Should().ThrowAsync<HarnessApiException>())
            .Which.Status.Should()
            .Be((int)HttpStatusCode.Conflict);
        charts.Requests.Should().BeEmpty();
        var answer = await api.DownloadChartsAsync(
            id,
            new()
            {
                Chart = "chart",
                Values = values,
                Hosts = [host],
            },
            Token
        );
        answer.Downloaded.Should().Equal("library 1.4.0");
        answer.Report.Dependencies.Should().ContainSingle(one => one.State == "cached");
    }

    /// <summary>
    /// The structure answer says whether a chart is there to show and whether there is code besides (TASK-0306): a
    /// chart's own scripts, tests and vendored files are no code.
    /// </summary>
    [Fact]
    public async Task TheStructureSaysWhetherThereIsAChartAndCode()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(fixture);
        var id = (await GetAsync(server, "/api/projects"))!["projects"]![0]!["id"]!.GetValue<string>();
        async Task<(string, bool)> AnswerAsync()
        {
            var answer = (await GetAsync(server, $"/api/projects/{id}/structure"))!;
            return (answer["deployment"]!.GetValue<string>(), answer["has_code"]!.GetValue<bool>());
        }

        (await AnswerAsync()).Should().Be(("", true));
        File.Delete(Path.Combine(fixture.Root, "a.cs"));
        File.Delete(Path.Combine(fixture.Root, "b.cs"));
        fixture.Write("tests/StoreTests.cs", "class StoreTests;");
        await fixture.CommitAsync("no code");
        (await AnswerAsync()).Should().Be(("", false));
        fixture.Write("deploy/shop/Chart.yaml", "name: shop\nversion: 1.0.0\n");
        fixture.Write("deploy/shop/files/start.py", "print(1)\n");
        await fixture.CommitAsync("a chart with a script of its own");
        (await AnswerAsync()).Should().Be(("helm", false));
        fixture.Write("src/one.ts", "export const a = 1;\n");
        await fixture.CommitAsync("code beside it");
        (await AnswerAsync()).Should().Be(("helm", true));
    }

    private static string[] Texts(JsonNode list, Func<JsonNode, string> text) =>
        [.. list.AsArray().Select(one => text(one!))];

    /// <summary>A chart that uses a value in a Secret, and in every kind of failure.</summary>
    private static void WriteShop(SyncFixture fixture, string repository, string planted)
    {
        fixture.Write(
            "chart/Chart.yaml",
            $"name: shop\nversion: 1.0.0\ndependencies: [{{name: library, version: 1.x, repository: '{repository}/charts'}}]\n"
        );
        fixture.Write("chart/values.yaml", $"image: web:1\npassword: {planted}\nplain: {planted}\n");
        fixture.Write("chart/values-dev.yaml", "namespace: dev\n");
        fixture.Write("chart/values-prod.yaml", $"namespace: prod\nimage: web:2\npassword: other-{planted}\n");
        fixture.Write("chart/values-broken.yaml", $"password: *{planted}\n");
        fixture.Write(
            "chart/templates/web.yaml",
            """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: web, namespace: {{ .Values.namespace }}}
            spec:
              template:
                metadata: {labels: {app: web}}
                spec: {containers: [{name: web, image: "{{ .Values.image }}", envFrom: [{secretRef: {name: login}}]}]}
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: web, namespace: {{ .Values.namespace }}}
            spec: {selector: {app: web}, ports: [{port: 80}]}
            """
        );
        fixture.Write(
            "chart/templates/secrets.yaml",
            """
            apiVersion: v1
            kind: List
            items:
            - apiVersion: v1
              kind: Secret
              metadata:
                name: login
                namespace: {{ .Values.namespace }}
                annotations: {kubectl.kubernetes.io/last-applied-configuration: '{"password":"{{ .Values.password }}"}'}
              data: {password: {{ .Values.password | b64enc }}}
              stringData: {plain: "{{ .Values.password }}"}
            """
        );
        fixture.Write("chart/templates/fail.yaml", """{{ fail (printf "password %s is weak" .Values.password) }}""");
        fixture.Write("chart/templates/broken.yaml", "kind: Secret\nstringData:\n  a: *{{ .Values.plain }}\n");
        fixture.Write("chart/templates/library.yaml", """at: {{ include "library.at" . }}""");
    }

    private static void WriteChart(string root, string repository)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "deploy", "templates")).Parent!.FullName;
        File.WriteAllText(
            Path.Combine(folder, "Chart.yaml"),
            $"""
            name: app
            version: 1.0.0
            dependencies:
            - name: library
              version: 1.4.x
              repository: {repository}/charts/
            - name: optional
              version: 1.x
              repository: {repository}/charts/
              condition: optional.enabled
            - name: folder
              version: 1.x
              repository: file://../folder
            """
        );
        File.WriteAllText(Path.Combine(folder, "values.yaml"), "optional: {enabled: true}\n");
        File.WriteAllText(Path.Combine(folder, "values-test.yaml"), "optional: {enabled: false}\n");
        File.WriteAllText(Path.Combine(folder, "templates", "a.yaml"), "at: {{ include \"library.at\" . }}\n");
    }

    private static bool Is(JsonNode project, string root) =>
        Path.GetFileName(project["root"]!.GetValue<string>()) == Path.GetFileName(root);

    private static string[] States(JsonNode report) =>
        [
            .. report["dependencies"]!
                .AsArray()
                .Select(one => $"{one!["name"]}|{one["range"]}|{one["version"]}|{one["state"]}"),
        ];

    private static async Task<string> StatusAsync(SyncFixture fixture)
    {
        var status = await fixture.ProcessAsync(
            "git",
            ["-C", fixture.Root, "status", "--porcelain", "--untracked-files=all"]
        );
        status.Code.Should().Be(0);
        return status.Output;
    }

    /// <summary>As the page asks: some reads look at more for harness ui's own page than for others.</summary>
    private static async Task<JsonNode?> GetAsync(UiFixture server, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Harness-UI", "1");
        using var response = await server.Client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.Should().Be(HttpStatusCode.OK, path + " " + body);
        return JsonNode.Parse(body);
    }

    private static async Task<(HttpStatusCode Status, JsonNode Body)> PostAsync(
        UiFixture server,
        string root,
        string body,
        bool header = true,
        string? origin = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, root + "/helm/download")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (header)
        {
            request.Headers.Add("X-Harness-UI", "1");
        }

        request.Headers.Add("Origin", origin ?? "http://" + server.Client.BaseAddress!.Authority);
        using var response = await server.Client.SendAsync(request, Token);
        return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!);
    }
}
