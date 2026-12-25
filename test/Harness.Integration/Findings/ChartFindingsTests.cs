using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Findings;
using Harness.Infrastructure.Findings;
using Harness.Integration.Providers;
using Harness.Integration.Registries;
using Harness.Integration.Sync;
using Harness.Integration.Web;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Integration.Findings;

/// <summary>
/// Problems of charts from a sync to every reader (TASK-0307), over the real processes: a repository with nothing but a
/// chart, whose value file has a planted credential.
/// </summary>
[Collection("Provider processes")]
public sealed class ChartFindingsTests
{
    private const string Planted = "Pl4nted-9f3aB17cD2-value";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private const string Web = """
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: web}
        spec:
          template:
            metadata: {labels: {app: web}}
            spec:
              containers:
              - name: web
                image: registry.example/web:latest
                args: ["--password={{ .Values.mail.password }}"]
                env: [{name: MAIL_PASSWORD, value: "{{ .Values.mail.password }}"}]
        ---
        apiVersion: v1
        kind: ConfigMap
        metadata: {name: mail, annotations: {login: "{{ .Values.mail.password }}"}}
        data: {login: "{{ .Values.mail.password }}"}
        """;

    private static async Task<SyncFixture> ChartOnlyAsync(string chart = "")
    {
        var fixture = await SyncFixture.CreateAsync();
        File.Delete(Path.Combine(fixture.Root, "a.cs"));
        File.Delete(Path.Combine(fixture.Root, "b.cs"));
        fixture.Write("deploy/Chart.yaml", "name: shop\nversion: 1.0.0\n" + chart);
        fixture.Write("deploy/templates/web.yaml", Web);
        // it fails with a text that quotes the value
        fixture.Write(
            "deploy/templates/job.yaml",
            "a: {{ if .Values.strict }}{{ fail (printf \"bad login %s\" .Values.mail.password) }}{{ end }}\n"
        );
        fixture.Write("deploy/values-dev.yaml", $"mail: {{password: {Planted}}}\nstrict: true\n");
        fixture.Write("deploy/values-prod.yaml", "mail: {password: \"\"}\n");
        await fixture.CommitAsync("chart");
        return fixture;
    }

    private static IReadOnlyList<Finding> Stored(SyncFixture fixture)
    {
        using var database = fixture.Database();
        return [.. new FindingStore(database).Current(Token).Findings.Where(one => one.Status is not "gone")];
    }

    [Fact]
    public async Task ASyncFindsThemWithoutARequestAndEveryReaderShowsThemWithoutTheCredential()
    {
        await using var charts = new ChartServer();
        ChartFiles.Repository(charts, "/charts", "library", "1.4.0");
        using var fixture = await ChartOnlyAsync(
            $"dependencies:\n- name: library\n  version: 1.4.x\n  repository: {charts.Url}/charts\n"
        );

        var sync = await fixture.CliAsync("sync");
        sync.Code.Should().Be(0, sync.Error);
        sync.Output.Should().Contain("Charts    5 problems in 1 chart");
        charts.Requests.Should().BeEmpty("a sync downloads nothing");
        var stored = Stored(fixture);
        stored
            .Select(one => one.Kind)
            .Should()
            .BeEquivalentTo(
                "chart-dependency",
                "chart-credential",
                "chart-template",
                "container-image",
                "container-resources"
            );
        stored
            .Single(one => one.Kind is "chart-credential")
            .Title.Should()
            .Be("mail.password: looks like a plain credential in deploy/values-dev.yaml");

        StringBuilder answers = new(sync.Output + sync.Error);
        await using (var client = await ClientAsync(fixture))
        {
            var found = await CallAsync(client, "architecture_findings", new() { ["snippets"] = true });
            found.Should().Contain("chart-credential:deploy/Chart.yaml#mail.password").And.Contain("(hidden)");
            answers.Append(found);
            var context = await CallAsync(
                client,
                "get_context",
                new() { ["task"] = "change the deployment of web in deploy/templates/web.yaml" }
            );
            context.Should().Contain("container-image:deploy/templates/web.yaml#Deployment");
            answers.Append(context);
        }

        await using (var server = await UiFixture.StartAsync(fixture))
        {
            var projects = JsonNode.Parse(await server.Client.GetStringAsync("/api/projects", Token))!;
            var root = "/api/projects/" + projects["projects"]![0]!["id"];
            var structure = await server.Client.GetStringAsync(root + "/structure", Token);
            answers.Append(structure);
            var node = JsonNode.Parse(structure)!;
            node["known"]!.GetValue<bool>().Should().BeFalse();
            node["deployment"]!.GetValue<string>().Should().Be("helm");
            node["findings"]!.AsArray().Should().HaveCount(5);
            node["snapshot"].Should().NotBeNull();
            node["architecture"].Should().BeNull("there are no layers or packages to show");
            foreach (var evidence in stored.SelectMany(one => one.Evidence ?? []))
            {
                answers.Append(
                    await server.Client.GetStringAsync(root + "/snippet?at=" + Uri.EscapeDataString(evidence), Token)
                );
            }
        }

        answers.ToString().Should().NotContain(Planted).And.NotContain(Planted[..8]).And.NotContain(Planted[8..]);
        // the database with its journal, the caches and the logs
        foreach (
            var file in Directory
                .EnumerateFiles(Path.Combine(fixture.Root, ".harness"), "*", SearchOption.AllDirectories)
                .Concat(Directory.EnumerateFiles(fixture.Global, "*", SearchOption.AllDirectories))
        )
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var memory = new MemoryStream();
            await stream.CopyToAsync(memory, Token);
            var bytes = memory.ToArray();
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Planted[..8])).Should().Be(-1, file);
            bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Planted[8..])).Should().Be(-1, file);
        }
    }

    [Fact]
    public async Task AMarkSurvivesAnEditThatMovesTheLinesAndTheConfigurationSwitchesAKindOff()
    {
        using var fixture = await ChartOnlyAsync();
        await fixture.RunAsync();
        var key = "container-image:deploy/templates/web.yaml#Deployment";
        var before = Stored(fixture);
        before.Should().Contain(one => one.Key == key);
        fixture.Sql(
            $"insert into finding_marks (key, state, reason, level, measure, marked_by, marked_at) values ('{key}', 'by_design', 'pinned by the mirror', 'warn', 1, 'test', '2026-01-01T00:00:00Z')"
        );

        fixture.Write("deploy/templates/web.yaml", "\n\n{{/* moved */}}\n" + Web);
        await fixture.CommitAsync("moved");
        await fixture.RunAsync();
        var after = Stored(fixture);
        after.Select(one => one.Key).Should().BeEquivalentTo(before.Select(one => one.Key));
        after.Should().NotContain(one => one.Status == "changed");
        after.Single(one => one.Key == key).Mark!.State.Should().Be("by_design");

        fixture.Write(".harness/config.toml", "[architecture.deployment]\nimage = \"off\"\ncredential = \"problem\"\n");
        await fixture.RunAsync();
        var changed = Stored(fixture);
        changed.Should().NotContain(one => one.Kind == "container-image");
        changed.Single(one => one.Kind == "chart-credential").Level.Should().Be("problem");

        fixture.Write(".harness/config.toml", "[architecture.deployment]\nenabled = false\n");
        await fixture.RunAsync();
        Stored(fixture).Should().BeEmpty();
    }

    /// <summary>The findings go with the last chart, although nothing else is known of the repository.</summary>
    [Fact]
    public async Task WithoutTheChartItsFindingsAreGone()
    {
        using var fixture = await ChartOnlyAsync();
        await fixture.RunAsync();
        Stored(fixture).Should().NotBeEmpty();
        Directory.Delete(Path.Combine(fixture.Root, "deploy"), true);
        await fixture.CommitAsync("no chart");
        await fixture.RunAsync();
        Stored(fixture).Should().BeEmpty();
    }

    /// <summary>A chart that cannot be rendered in time never fails the sync, and what was found before stands.</summary>
    [Fact]
    public async Task AChartThereIsNoTimeForKeepsItsFindings()
    {
        using var fixture = await ChartOnlyAsync();
        await fixture.RunAsync();
        var before = Stored(fixture).Select(one => one.Key).ToArray();

        fixture.Write(".harness/config.toml", "[architecture.deployment]\ntimeout_ms = 1\n");
        var result = await fixture.RunAsync();
        result.Findings.Should().OnlyContain(one => one.Error.Length == 0);
        result.Charts.Should().NotBeEmpty();
        Stored(fixture).Select(one => one.Key).Should().BeEquivalentTo(before);
    }

    private static async Task<McpClient> ClientAsync(SyncFixture fixture)
    {
#if DEBUG
        const string Configuration = "Debug";
#else
        const string Configuration = "Release";
#endif
        var binary = Path.Combine(
            ProviderFixture.RepositoryRoot,
            "src",
            "Harness.Cli",
            "bin",
            Configuration,
            TestDirectory.TargetFramework,
            "harness.dll"
        );
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["HARNESS_CONFIG_DIR"] = fixture.Global;
        return await McpClient.CreateAsync(
            new StdioClientTransport(
                new()
                {
                    Command = "dotnet",
                    Arguments = [binary, "mcp", "--project", fixture.Root],
                    WorkingDirectory = fixture.Root,
                    EnvironmentVariables = environment,
                    InheritEnvironmentVariables = false,
                }
            ),
            cancellationToken: Token
        );
    }

    private static async Task<string> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments)
    {
        var response = await client.CallToolAsync(tool, arguments, cancellationToken: Token);
        var text = string.Join('\n', response.Content.OfType<TextContentBlock>().Select(block => block.Text));
        response.IsError.Should().NotBe(true, text);
        return text;
    }
}
