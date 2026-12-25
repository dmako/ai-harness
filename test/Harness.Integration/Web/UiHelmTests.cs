using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Integration.Registries;
using Harness.Integration.Sync;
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
