using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Infrastructure.Architecture.Argo;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class ArgoReaderTests : IDisposable
{
    private readonly string _cache = Directory.CreateTempSubdirectory("harness-argo-cache-").FullName;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HelmChartCache Cache => HelmChartCache.For(Path.Combine(_cache, "config.toml"));

    private HelmDeploymentReader Reader => new(new HelmRenderer(), Cache);

    public void Dispose() => Directory.Delete(_cache, recursive: true);

    private void Save(string url, string name, string version, params (string, string)[] files)
    {
        var archive = HelmFixture.Pack([
            (name + "/Chart.yaml", $"apiVersion: v2\nname: {name}\nversion: {version}\n"),
            .. files,
        ]);
        Cache.Save(HelmSource.Parse(url), name, version, HelmChartCache.DigestOf(archive), archive);
    }

    private async Task<HelmRendered> DrawAsync(HelmFixture fixture, string id) =>
        await Reader.ReadApplicationAsync(fixture.Repository, id, Token);

    [Fact]
    public void ListsSevenApplicationsInTheOrderOfTheirWavesWithSourceVersionAndDestination()
    {
        using var fixture = ArgoFixture.Applications();

        var found = Reader.Charts(fixture.Repository, Token).Applications;

        found
            .Select(one =>
                $"{one.Wave} {one.Name} > {one.Namespace}: "
                + string.Join(
                    " + ",
                    one.Sources.Select(source => $"{source.Kind} {source.Chart ?? source.Path} {source.Revision}")
                )
            )
            .Should()
            .Equal(
                "-1 external-secrets > external-secrets: local external-secrets latest",
                "-1 secrets > apps-ns: local secrets latest",
                "-1 traefik > traefik: chart traefik 34.1.0 + values  latest",
                "0 argocd > argocd: local argocd latest",
                "0 external-secrets-config > external-secrets: local external-secrets-config latest",
                "0 monitoring > monitoring: chart monitoring-stack 1.0.0",
                "0 openbao > openbao: local openbao latest"
            );
        found.Should().OnlyContain(one => one.Automated && one.Prune && one.SelfHeal && one.Project == "platform");
        found.SelectMany(one => one.Sources).Should().NotContain(one => one.Assumed);
        found.Single(one => one.Name is "argocd").Sources[0].Holds.Should().Be("chart");
        found.Single(one => one.Name is "openbao").Sources[0].Holds.Should().Be("manifests");
        found.Single(one => one.Name is "traefik").Sources[0].Inline.Should().BeTrue();
    }

    [Fact]
    public void NoValueOfAnApplicationIsInTheListOrItsOwnText()
    {
        using var fixture = ArgoFixture.Applications();
        fixture.Write(
            "apps/login.yaml",
            ArgoFixture.App(
                "login",
                null,
                $"""
                  source:
                    repoURL: https://robot:{ArgoFixture.Planted}@git.other.example/x/y.git
                    path: deploy
                    helm:
                      values: |
                        plain: {ArgoFixture.Planted}
                      parameters: [{"{"} name: key, value: {ArgoFixture.Planted}, forceString: true {"}"}]
                    plugin: {"{"} env: [{"{"} name: X, value: {ArgoFixture.Planted} {"}"}] {"}"}
                """
            )
        );
        var repository = fixture.Repository;

        var list = Reader.Charts(repository, Token);
        var texts = list
            .Applications.Select(one => HelmDeploymentReader.ApplicationText(repository, one.Id, Token)!.Yaml)
            .ToList();

        string.Join("\n", texts.Append(HarnessJson.Serialize(list))).Should().NotContain(ArgoFixture.Planted);
        texts.Should().Contain(text => text.Contains("password: (hidden)", StringComparison.Ordinal));
        var login = texts.Single(text => text.Contains("name: login", StringComparison.Ordinal));
        login.Should().Contain("repoURL: https://git.other.example/x/y.git").And.Contain("name: key");
        list.Applications.Single(one => one.Name is "login").Sources[0].Repository.Should().NotContain("robot");
    }

    [Fact]
    public async Task ALocalPathDrawsItsManifestsOrItsChartWithTheApplicationsValues()
    {
        using var fixture = ArgoFixture.Applications();

        var bao = (await DrawAsync(fixture, "openbao")).Deployment;
        var argo = await DrawAsync(fixture, "argocd");

        bao.Resources.Select(one => one.Id).Should().Contain(["Service/bao", "StatefulSet.apps/bao"]);
        bao.Resources[0].Path.Should().Be("openbao/bao.yaml");
        bao.Links.Should().Contain(link => link.Kind == KubernetesLinkKinds.Selects);
        bao.Namespace.Should().Be("openbao");
        bao.Application.Should().Be("openbao");
        var server = argo.Deployment.Resources.Single(one => one.Kind is "Deployment");
        (server.Name, server.Namespace, server.Replicas).Should().Be(("argo-server", "argocd", "2"));
        server.Path.Should().Be("argocd/templates/server.yaml");
    }

    [Fact]
    public async Task AChartOfARegistryIsNamedWithItsHostUntilItIsThereAndThenTakesTheInlineValues()
    {
        using var fixture = ArgoFixture.Applications();

        var before = (await DrawAsync(fixture, "traefik")).Deployment;
        before.Resources.Should().BeEmpty();
        before.Downloads.Should().ContainSingle().Which.Host.Should().Be("charts.acme.example");
        before.Dependencies.Should().ContainSingle().Which.State.Should().Be(HelmDependencyStates.Missing);

        Save(
            "https://charts.acme.example/traefik",
            "traefik",
            "34.1.0",
            ("traefik/values.yaml", "deployment: { replicas: 1 }\nservice: { type: ClusterIP }\ndashboard: {}\n"),
            (
                "traefik/templates/all.yaml",
                """
                apiVersion: apps/v1
                kind: Deployment
                metadata: { name: "{{ .Release.Name }}" }
                spec: { replicas: {{ .Values.deployment.replicas }}, template: { spec: { containers: [] } } }
                ---
                apiVersion: v1
                kind: Service
                metadata: { name: web }
                spec: { type: {{ .Values.service.type }} }
                ---
                apiVersion: v1
                kind: Secret
                metadata: { name: dashboard }
                stringData: { password: "{{ .Values.dashboard.password }}" }
                """
            )
        );
        var after = await DrawAsync(fixture, "traefik");

        after.Deployment.Failures.Should().BeEmpty();
        after.Deployment.Downloads.Should().BeEmpty();
        after.Deployment.Resources.Single(one => one.Kind is "Deployment").Replicas.Should().Be("3");
        after.Deployment.Resources.Single(one => one.Kind is "Service").Type.Should().Be("LoadBalancer");
        after.Deployment.Resources[0].File.Should().Be("traefik-34.1.0.tgz/templates/all.yaml");
        string.Concat(after.Set.Yaml.Values.Select(Encoding.UTF8.GetString))
            .Should()
            .Contain("(hidden)")
            .And.NotContain(ArgoFixture.Planted);
    }

    [Fact]
    public async Task ARegistryWithoutASchemeIsOneAndItsValueFilesAreInTheChart()
    {
        using var fixture = ArgoFixture.Applications();
        Save(
            "oci://registry.acme.example/platform/charts",
            "monitoring-stack",
            "1.0.0",
            ("monitoring-stack/values-eu.yaml", "region: eu\n"),
            (
                "monitoring-stack/templates/map.yaml",
                "apiVersion: v1\nkind: ConfigMap\nmetadata: { name: \"in-{{ .Values.region }}\" }\n"
            )
        );

        var found = (await DrawAsync(fixture, "monitoring")).Deployment;

        found.Failures.Should().BeEmpty();
        found.Resources.Should().ContainSingle().Which.Name.Should().Be("in-eu");
    }

    [Theory]
    [InlineData("../outside", "external", "leads out of the repository")]
    [InlineData("/etc", "external", "leads out of the repository")]
    [InlineData("C:/secrets", "external", "leads out of the repository")]
    [InlineData("openbao/../../x", "external", "leads out of the repository")]
    [InlineData("nowhere", "external", null)]
    [InlineData("./openbao/", "local", null)]
    public void APathStaysInTheRepository(string path, string kind, string? note)
    {
        using var fixture = ArgoFixture.Applications();
        fixture.Write(
            "apps/other.yaml",
            ArgoFixture.App(
                "other",
                null,
                $"  source: {{ repoURL: https://git.other.example/a/b.git, path: \"{path}\" }}"
            )
        );

        var source = Reader.Charts(fixture.Repository, Token).Applications.Single(one => one.Name is "other").Sources[
            0
        ];

        source.Kind.Should().Be(kind);
        if (note is null)
        {
            source.Note.Should().BeNull();
        }
        else
        {
            source.Note.Should().Contain(note);
        }

        // the address is another one: it counts as local for its path, and the answer says so
        source.Assumed.Should().Be(kind is "local");
    }

    [Fact]
    public async Task AnApplicationSetIsListedWithItsGeneratorsAndNotExpanded()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "sets/all.yaml",
            """
            apiVersion: argoproj.io/v1alpha1
            kind: ApplicationSet
            metadata: { name: teams }
            spec:
              generators:
                - git: { repoURL: https://git.acme.example/x/y.git, directories: [{ path: teams/* }] }
              template:
                metadata: { name: "{{path.basename}}" }
                spec:
                  source: { repoURL: https://git.acme.example/x/y.git, path: "{{path}}" }
                  destination: { namespace: "{{path.basename}}" }
            """
        );

        var one = Reader.Charts(fixture.Repository, Token).Applications.Should().ContainSingle().Subject;
        var drawn = (await DrawAsync(fixture, "teams")).Deployment;

        (one.Kind, one.Sources[0].Kind).Should().Be(("ApplicationSet", "external"));
        one.Generators.Should().Equal("git");
        drawn.Resources.Should().BeEmpty();
        drawn.Notes.Should().ContainSingle().Which.Should().Contain("ApplicationSet");
    }

    [Fact]
    public async Task AKustomizationGivesTheFilesItListsAndSaysWhatIsNotApplied()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "app.yaml",
            ArgoFixture.App("web", null, "  source: { repoURL: https://git.acme.example/a/b.git, path: overlays/prod }")
        );
        fixture.Write(
            "overlays/prod/kustomization.yaml",
            "resources: [../../base, https://robot:pw@git.acme.example/x, ../../../out]\npatches: [{ path: p.yaml }]\n"
        );
        fixture.Write("overlays/prod/p.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata: { name: patch }\n");
        fixture.Write("base/kustomization.yml", "resources: [map.yaml]\n");
        fixture.Write("base/map.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata: { name: web }\n");

        var drawn = (await DrawAsync(fixture, "web")).Deployment;

        drawn.Resources.Should().ContainSingle().Which.Name.Should().Be("web");
        drawn.Notes.Should().Contain(note => note.Contains("patches", StringComparison.Ordinal));
        string.Join("\n", drawn.Notes).Should().NotContain("pw@").And.Contain("not in this repository");
    }

    [Fact]
    public void AnAppOfAppsNamesWhatItsFolderDeclaresAndNamesThatOccurTwiceGetTheirFile()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "root.yaml",
            ArgoFixture.App("root", null, "  source: { repoURL: https://git.acme.example/a/b.git, path: apps }")
        );
        fixture.Write("apps/a.yaml", ArgoFixture.App("web", 2, "  source: { repoURL: oci://r.example/x, path: x }"));
        fixture.Write("apps/b.yaml", ArgoFixture.App("web", 1, "  source: { repoURL: oci://r.example/x, path: x }"));

        var found = Reader.Charts(fixture.Repository, Token).Applications;

        found.Select(one => one.Id).Should().Equal("root", "apps/b.yaml#web", "apps/a.yaml#web");
        found[0].Deploys.Should().BeEquivalentTo("apps/a.yaml#web", "apps/b.yaml#web");
    }

    [Fact]
    public void ParametersAreSetAsHelmDoes()
    {
        Dictionary<string, object?> values = new(StringComparer.Ordinal)
        {
            ["list"] = new List<object?> { "a" },
            ["keep"] = "k",
        };
        foreach (
            var (name, value, literal) in new[]
            {
                ("a.b\\.c", "1", false),
                ("a.text", "1", true),
                ("list[1].name", "true", false),
                ("many", "{x,2}", false),
                ("zero", "007", false),
            }
        )
        {
            new HelmParameter(name, value, literal).Apply(values, HelmValuesTests.Budget(new()));
        }

        HelmValuesTests
            .Json(values)!
            .ToJsonString()
            .Should()
            .Be("""{"list":["a",{"name":true}],"keep":"k","a":{"b.c":1,"text":"1"},"many":["x",2],"zero":"007"}""");
        var wrong = () =>
            new HelmParameter("a[", ArgoFixture.Planted, false).Apply(values, HelmValuesTests.Budget(new()));
        wrong.Should().Throw<HelmException>().Which.Message.Should().NotContain(ArgoFixture.Planted);
    }

    [Theory]
    // the same owner and domain; a wrapper of the chart is not it
    [InlineData("oci://registry.acme.example/platform/charts", "9.9.9", "git.acme.example/platform/stack", true)]
    [InlineData("https://platform.github.io/charts", "1.0.0", "github.com/platform/stack", true)]
    [InlineData("https://platform.github.io/charts", "2.0.0", "github.com/platform/stack", false)]
    [InlineData("oci://registry.acme.example/other/charts", "1.0.0", "git.acme.example/platform/stack", true)]
    [InlineData("oci://registry.acme.example/other/charts", "~1.0.0", "git.acme.example/platform/stack", false)]
    [InlineData("https://charts.vendor.example/x", "1.0.0", "git.acme.example/platform/stack", false)]
    public void AChartIsAProjectsOnlyWithTwoSignsBesideItsName(
        string repository,
        string revision,
        string remote,
        bool links
    )
    {
        ArgoApplication application = new("a", "Application", "a", "a.yaml")
        {
            Sources = [new("chart", repository) { Chart = "stack", Revision = revision }],
        };
        ArgoProject project = new("p1", "stack", [remote], [new("deploy", "stack", "1.0.0")]);
        ArgoProject wrapper = new(
            "p2",
            "wrapper",
            [remote],
            [new("", "stack", "1.0.0") { Dependencies = [new("stack", "1.0.0", repository)] }]
        );

        ProjectCharts
            .Find([application], [project, wrapper])
            .Select(one => (one.Application, one.Project, one.Chart))
            .Should()
            .Equal(links ? [("a", "p1", "deploy")] : Array.Empty<(string, string, string)>());
        ProjectCharts.Find([application], [project, project with { Id = "copy" }]).Should().BeEmpty();
    }

    [Theory]
    [InlineData("git@git.example.org:Team/App.git")]
    [InlineData("ssh://git@git.example.org:2222/team/app")]
    [InlineData("https://user:pw@git.example.org/team/app.git/")]
    [InlineData("oci://git.example.org:443/team/app")]
    public void OneRepositoryHasManyAddresses(string address) =>
        RepositoryAddress.Of(address).Should().Be("git.example.org/team/app");
}
