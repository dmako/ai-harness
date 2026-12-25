using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Kubernetes;
using Xunit;

namespace Harness.Unit.Architecture;

public sealed class ManifestTests
{
    private const string Planted = ArgoFixture.Planted;

    private const string Map = "apiVersion: v1\nkind: ConfigMap\nmetadata: { name: a }\n";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Folders(HelmFixture fixture) =>
        string.Join(
            " ",
            fixture
                .Repository.Manifests.Manifests.GroupBy(one => one.Folder)
                .Select(one => $"{one.Key}:{one.Sum(file => file.Documents)}")
        );

    [Fact]
    public void ManifestsAreGroupedByFolderWithoutWhatIsNone()
    {
        using var fixture = new HelmFixture();
        fixture.Write("clusters/dev/a.yaml", Map + "---\n# only a comment\n---\n" + Map);
        fixture.Write("clusters/dev/b.yml", "\uFEFF---\r\napiVersion: \"apps/v1\"\r\nkind: 'Deployment'\r\n");
        fixture.Write("root.yaml", Map);
        // none of these is
        fixture.Write("clusters/dev/admin.yaml", "apiVersion: v1\nkind: Config\nusers: []\n");
        fixture.Write("clusters/dev/k0sctl.yaml", "apiVersion: k0sctl.k0sproject.io/v1beta1\nkind: Cluster\n");
        fixture.Write("clusters/dev/kustomization.yaml", "apiVersion: kustomize.config.k8s.io/v1beta1\nkind: X\n");
        fixture.Write(".github/workflows/ci.yaml", Map);
        fixture.Write("compose.yaml", Map);
        fixture.Write("docker-compose.dev.yml", Map);
        fixture.Write("values-dev.yaml", Map);
        fixture.Write("test/fixtures/a.yaml", Map);
        fixture.Write("crds/a.yaml", "apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\n");
        fixture.Write("docs/api.yaml", "info: |\n  apiVersion: v1\n  kind: ConfigMap\n");
        fixture.Write("chart/Chart.yaml", "apiVersion: v2\nname: c\nversion: 1.0.0\n");
        fixture.Write("chart/templates/a.yaml", Map);
        fixture.Write("chart/extra/a.yaml", Map);
        fixture.Write("notyaml.yaml", "apiVersion: v1\nkind: ConfigMap\n: : [\n");

        Folders(fixture).Should().Be("clusters/dev:3 :2");
        fixture.Repository.Manifests.ToolsIn("clusters/dev").Should().HaveCount(2);
    }

    [Fact]
    public void AFolderIsDrawnWithoutSecretValuesAndABrokenFileCostsOnlyItself()
    {
        using var fixture = new HelmFixture();
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(Planted));
        fixture.Write(
            "k8s/all.yaml",
            $"""
            apiVersion: v1
            kind: Secret
            metadata: {"{"} name: s {"}"}
            data: {"{"} a: {encoded} {"}"}
            stringData:
              b: {Planted}
            ---
            {Map}
            """
        );
        fixture.Write("k8s/broken.yaml", $"apiVersion: v1\nkind: Secret\nstringData:\n  a: {Planted}\n b: [\n");
        fixture.Write("k8s/config.yaml", "apiVersion: v1\nkind: Config\n");

        var read = HelmDeploymentReader.ReadManifests(fixture.Repository, "k8s", Token);

        read.Deployment.Resources.Select(one => one.Id).Should().Equal("Secret/s", "ConfigMap/a");
        read.Deployment.Manifests.Should().Be("k8s");
        read.Deployment.Resources[0].Path.Should().Be("k8s/all.yaml");
        read.Deployment.Failures.Should().ContainSingle().Which.File.Should().Be("k8s/broken.yaml");
        read.Deployment.Notes.Should().ContainSingle().Which.Should().Contain("config.yaml");
        (string.Concat(read.Set.Yaml.Values.Select(Encoding.UTF8.GetString)) + read.Deployment)
            .Should()
            .NotContain(Planted)
            .And.NotContain(encoded);
    }

    [Fact]
    public void ARepositoryWithoutAChartDeploysKubernetesAndOneWithAChartStaysAHelmChart()
    {
        using var fixture = new HelmFixture();
        ArchitectureSections.Deployment(fixture.Repository).Should().BeEmpty();
        fixture.Write("a.yaml", Map);
        ArchitectureSections.Deployment(fixture.Repository).Should().Be(ArchitectureSections.Kubernetes);
        fixture.Write("chart/Chart.yaml", "apiVersion: v2\nname: c\nversion: 1.0.0\n");
        ArchitectureSections.Deployment(fixture.Repository).Should().Be(ArchitectureSections.Helm);
    }

    [Fact]
    public void APieceOfAFileShowsNoValueOfASecretOrOfAnApplication()
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "a.yaml",
            $"""
            apiVersion: v1
            kind: Secret
            stringData:
              user: {Planted}
              text: |
                {Planted}
            data: {"{"} a: {Planted} {"}"}
            type: Opaque
            ---
            apiVersion: argoproj.io/v1alpha1
            spec:
              source:
                repoURL: robot:{Planted}@registry.example/charts
                helm:
                  valuesObject:
                    plain: {Planted}
                  parameters:
                  - name: key
                    value: {Planted}
                path: apps
            """.ReplaceLineEndings("\n")
        );

        var lines = EvidenceSnippets.Read(fixture.Repository, new("a.yaml", 0, null, null)).Lines!;

        string.Join('\n', lines).Should().NotContain(Planted);
        lines.Should().Contain("  user: (hidden)").And.Contain("type: Opaque").And.Contain("    path: apps");
        lines.Should().Contain("    repoURL: registry.example/charts").And.Contain("      - name: key");
    }

    /// <summary>Written in braces, or as the whole resource that kubectl keeps in an annotation.</summary>
    [Theory]
    [InlineData("metadata: {annotations: {kubectl.kubernetes.io/last-applied-configuration: '{\"a\":\"#\"}'}}")]
    [InlineData(
        "metadata:\n  annotations:\n    kubectl.kubernetes.io/last-applied-configuration: |\n      {\"a\":\"#\"}"
    )]
    [InlineData("x: {name: b, data: {a: #}}")]
    [InlineData("x: {name: b, data: {a: 1,\n  b: #}}")]
    public void ASecretInAnotherShapeIsHiddenTheSame(string text)
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "a.yaml",
            "kind: Secret\n" + text.Replace("#", Planted, StringComparison.Ordinal) + "\ntype: x\n"
        );
        fixture.Write(
            "b.yaml",
            $"apiVersion: argoproj.io/v1alpha1\nspec: {{source: {{chart: a, helm: {{valuesObject: {{a: {Planted}}}}}}}}}\nb: c\n"
        );

        var secret = EvidenceSnippets.Read(fixture.Repository, new("a.yaml", 0, null, null)).Lines!;
        string.Join('\n', secret).Should().NotContain(Planted);
        secret.Should().Contain("type: x");
        EvidenceSnippets
            .Read(fixture.Repository, new("b.yaml", 0, null, null))
            .Lines.Should()
            .Equal(
                "apiVersion: argoproj.io/v1alpha1",
                "spec: {source: {chart: a, helm: {valuesObject: (hidden)",
                "b: c"
            );
    }

    /// <summary>
    /// A line of a hidden block shows its key only where it has one: a <c>name</c> is a value like any other, and the
    /// lines of a text may look like keys. "@" stands for the planted value.
    /// </summary>
    [Theory]
    [InlineData("kind: Secret\nstringData:\n  name: @\n  \"name\": @")]
    [InlineData("kind: Secret\ndata:\n- name: @\n  value: @")]
    [InlineData("kind: Secret\nstringData:\n  a: |\n    name: @\n    - name: @\n    @:\n\n    @: b")]
    [InlineData("kind: Secret\nstringData:\n  a: >-\n    b\n      @:\n  b: \"c\n    @:\n    @\"")]
    [InlineData("kind: Secret\nstringData:\n  a:\n      \"@:\n    @:\n    name: @\"\n  b: c")]
    [InlineData("kind: Secret\nstringData:\n  a: b\n    @:\n  # @\n  c: # @\n    d")]
    [InlineData("kind: Secret\nstringData: # @\n  name: @")]
    [InlineData("kind: Secret\nstringData: {a: b,\n  @: c,\n  name: @}")]
    [InlineData(
        "kind: Secret\nmetadata: {labels: {argocd.argoproj.io/secret-type: repository}}\nstringData:\n  name: @"
    )]
    [InlineData("kind: Secret\nmetadata: {labels: {argocd.argoproj.io/x: y}}\nenv:\n- name: @\nbinaryData:\n  a: @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nhelm:\n  valuesObject:\n    name: @\n    env:\n    - name: @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nhelm:\n  values: |\n    name: @\n    env:\n    - name: @\n    @:")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nhelm:\n  values: |\n    kind: Secret\n  valuesObject:\n    b: @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nenv:\n- name: a\n  value: |\n    name: @\n    @:\n- name: b # @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nparameters:\n- name: a\n  map:\n    name: @\n  array:\n  - name: @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nparameters:\n  name: @\n  a:\n  - name: @")]
    [InlineData("apiVersion: argoproj.io/v1alpha1\nparameters:\n- name: |\n    @:\n- name: {a: @}\n- - name: @")]
    public void ANameOrALineOfATextInAHiddenBlockIsNotShown(string text)
    {
        Excerpt(text.Replace("@", Planted, StringComparison.Ordinal)).Should().NotContain(Planted);
    }

    [Theory]
    [InlineData("parameters")]
    [InlineData("env")]
    [InlineData("extVars")]
    [InlineData("tlas")]
    public void AParameterOfAnApplicationKeepsItsName(string list) =>
        Excerpt(
                $"apiVersion: argoproj.io/v1alpha1\nspec:\n  {list}:\n    - name: a.b\n      value: {Planted}\n    - value: {Planted}\n      name: c\n  path: d"
            )
            .Should()
            .Be(
                $"apiVersion: argoproj.io/v1alpha1\nspec:\n  {list}:\n    - name: a.b\n      value: (hidden)\n    - value: (hidden)\n      name: c\n  path: d"
            );

    private static string Excerpt(string text)
    {
        using var fixture = new HelmFixture();
        fixture.Write("a.yaml", text);
        return string.Join('\n', EvidenceSnippets.Read(fixture.Repository, new("a.yaml", 0, null, null)).Lines!);
    }
}
