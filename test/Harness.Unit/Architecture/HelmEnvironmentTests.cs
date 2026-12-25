using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>The environments of charts shaped like the author's (TASK-0305), and what is not one.</summary>
public sealed class HelmEnvironmentTests
{
    private const string Chart = "name: shop\nversion: 1.0.0\n";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HelmDeploymentReader Reader(HelmFixture fixture) =>
        new(new HelmRenderer(), new HelmChartCache(Path.Combine(fixture.Root, "no-cache")));

    /// <summary>Each as <c>id kind files</c>, with what a layer lies over.</summary>
    private static string[] Environments(HelmFixture fixture) =>
        [
            .. Reader(fixture)
                .Charts(fixture.Repository, Token)
                .Charts.Should()
                .ContainSingle()
                .Subject.Environments.Select(one =>
                    $"{one.Id} {one.Kind} {string.Join(',', one.ValueFiles)}{(one.Over is null ? "" : " over " + one.Over)}"
                ),
        ];

    /// <summary>A chart at the root, without values.yaml, whose environments are folders of files, one per app.</summary>
    [Fact]
    public async Task FoldersOfValueFilesAreEnvironmentsAndABaseIsALayerOverTheFolderItChanges()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write(
            "templates/all.yaml",
            """
            kind: ConfigMap
            apiVersion: v1
            metadata: {name: all, namespace: {{ .Values.namespace }}}
            data: {state: "{{ .Values.applications.orders.enabled }}{{ .Values.applications.mail.enabled }}"}
            """
        );
        // written out of order: the files count by name
        fixture.Write("dev/values.yaml", "namespace: dev\n");
        fixture.Write("dev/orders.yaml", "applications: {orders: {enabled: true}}\n");
        fixture.Write("dev/mail.yaml", "applications: {mail: {enabled: true}}\n");
        fixture.Write("test-cdc/values.yaml", "namespace: test\n");
        fixture.Write("test-cdc/orders.yaml", "applications: {orders: {enabled: true}}\n");
        fixture.Write(
            "ephemeral/base.yaml",
            "namespace: preview\napplications: {orders: {enabled: false}, mail: {enabled: false}}\n"
        );
        fixture.Write(".forgejo/workflows/pipeline.yml", "namespace: no\n");
        fixture.Write(".forgejo/values.yaml", "namespace: no\n");
        fixture.Write("dev/notes.md", "no YAML");

        Environments(fixture)
            .Should()
            .Equal(
                "default defaults ",
                "dev/ folder dev/mail.yaml,dev/orders.yaml,dev/values.yaml",
                "test-cdc/ folder test-cdc/orders.yaml,test-cdc/values.yaml",
                "ephemeral/ layer dev/mail.yaml,dev/orders.yaml,dev/values.yaml,ephemeral/base.yaml over dev/"
            );

        var layered = await Reader(fixture).ReadAsync(fixture.Repository, "", "ephemeral/", Token);
        layered.Deployment.Namespace.Should().Be("preview");
        layered.Resource("ConfigMap/all")!.Yaml.Should().Contain("state: falsefalse");
    }

    [Fact]
    public void ValueFilesBesideAChartInAFolderAreEnvironmentsAndFilesATemplateReadsAreNot()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Stack/Chart.yaml", Chart);
        fixture.Write("Stack/values.yaml", "alerting: {enabled: true}\n");
        fixture.Write("Stack/values-local.yaml", "alerting: {enabled: false}\n");
        fixture.Write("Stack/values-doks-eu.yaml", "alerting: {enabled: true}\n");
        fixture.Write(
            "Stack/templates/rules.yaml",
            """{{ range $path, $_ := .Files.Glob "alerting/*.yaml" }}{{ end }}"""
        );
        fixture.Write("Stack/alerting/rules.yaml", "alerting: 1\ngroups: []\n");
        fixture.Write("Hosts/exporter/compose.yaml", "services: {}\n");
        fixture.Write("values-elsewhere.yaml", "alerting: {}\n");

        Environments(fixture)
            .Should()
            .Equal(
                "default defaults ",
                "values-doks-eu.yaml file Stack/values-doks-eu.yaml",
                "values-local.yaml file Stack/values-local.yaml"
            );
    }

    [Fact]
    public void BothSpellingsOfAValueFileCount()
    {
        using var fixture = new HelmFixture();
        fixture.Write("chart/Chart.yaml", Chart);
        fixture.Write("chart/values-dev.yaml", "a: 1\n");
        fixture.Write("chart/values.prod.yml", "a: 1\n");
        fixture.Write("chart/values.schema.json", "{}");
        fixture.Write("chart/my-values.yaml", "a: 1\n");

        Environments(fixture)
            .Should()
            .Equal(
                "default defaults ",
                "values-dev.yaml file chart/values-dev.yaml",
                "values.prod.yml file chart/values.prod.yml"
            );
        Reader(fixture)
            .Charts(fixture.Repository, Token)
            .Charts[0]
            .Environments.Select(one => one.Name)
            .Should()
            .Equal("default", "dev", "prod");
    }

    [Theory]
    [InlineData("manifests of their own", "k8s/a.yaml", "kind: ConfigMap\napiVersion: v1\nimage: x\n")]
    [InlineData("nothing the chart knows", "rules/a.yaml", "groups: []\n")]
    [InlineData("a chart of its own", "other/values.yaml", "image: x\n")]
    [InlineData("the chart's definitions", "crds/a.yaml", "image: x\n")]
    [InlineData("a folder below", "deep/dev/a.yaml", "image: x\n")]
    public void OtherFoldersWithYamlAreNotEnvironments(string why, string path, string text)
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("values.yaml", "image: y\n");
        fixture.Write(path, text);
        if (path.StartsWith("other/", StringComparison.Ordinal))
        {
            fixture.Write("other/Chart.yaml", Chart);
        }

        Reader(fixture).Charts(fixture.Repository, Token).Charts[0].Environments.Should().ContainSingle(why);
    }

    [Fact]
    public async Task ABrokenValueFileLeavesItsEnvironmentWhichThenSaysWhatIsWrong()
    {
        using var fixture = new HelmFixture();
        fixture.Write("Chart.yaml", Chart);
        fixture.Write("values.yaml", "image: y\n");
        fixture.Write("dev/a.yaml", "image: x\n");
        fixture.Write("dev/b.yaml", "image: [\n");

        Environments(fixture).Should().Contain("dev/ folder dev/a.yaml,dev/b.yaml");
        var read = await Reader(fixture).ReadAsync(fixture.Repository, "", "dev/", Token);
        read.Deployment.Failures.Should().ContainSingle().Which.File.Should().Be("dev/b.yaml");
    }

    [Theory]
    [InlineData("../secret.yaml")]
    [InlineData("secret.yaml")]
    [InlineData("chart/values-dev.yaml")]
    [InlineData("values-dev")]
    public async Task AnEnvironmentIsOnlyOneOfThoseFoundAndNeverAPath(string id)
    {
        using var fixture = new HelmFixture();
        fixture.Write("chart/Chart.yaml", Chart);
        fixture.Write("chart/values-dev.yaml", "a: 1\n");
        fixture.Write("secret.yaml", "a: 1\n");

        await FluentActions
            .Awaiting(() => Reader(fixture).ReadAsync(fixture.Repository, "chart", id, Token))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage("*has no environment*");
        await FluentActions
            .Awaiting(() => Reader(fixture).ReadAsync(fixture.Repository, "../chart", "", Token))
            .Should()
            .ThrowAsync<ArgumentException>()
            .WithMessage("There is no chart*");
    }

    [Fact]
    public async Task FailedTemplatesAndMissingDependenciesStandBesideWhatRendered()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "Chart.yaml",
            Chart + "dependencies: [{name: cache, version: 1.x, repository: 'https://charts.example.test/a'}]\n"
        );
        fixture.Write(
            "templates/good.yaml",
            "kind: ConfigMap\napiVersion: v1\nmetadata: {name: '{{ .Release.Name }}'}\n"
        );
        fixture.Write("templates/needs.yaml", """a: {{ required "set image.tag" .Values.tag }}""");
        fixture.Write("templates/library.yaml", """a: {{ include "cache.name" . }}""");
        fixture.Write("templates/loose.yaml", "a: 1\n");

        var deployment = (await Reader(fixture).ReadAsync(fixture.Repository, "", "", Token)).Deployment;

        deployment.Release.Should().Be("shop");
        deployment.Resources.Should().ContainSingle().Which.Id.Should().Be("ConfigMap/shop");
        deployment.Resources[0].File.Should().Be("templates/good.yaml");
        deployment.Resources[0].Path.Should().Be("templates/good.yaml");
        deployment
            .Failures.Select(one => $"{one.File} {one.Kind}")
            .Should()
            .BeEquivalentTo(
                "templates/needs.yaml chart",
                "templates/library.yaml dependency",
                "templates/loose.yaml unknown"
            );
        deployment.Failures.Should().Contain(one => one.Reason.Contains("set image.tag"));
        deployment.Failures.Should().Contain(one => one.Reason.Contains("has no kind"));
        deployment.Dependencies.Should().ContainSingle().Which.State.Should().Be(HelmDependencyStates.Missing);
        deployment.Downloads.Should().ContainSingle().Which.Host.Should().Be("charts.example.test");
    }
}
