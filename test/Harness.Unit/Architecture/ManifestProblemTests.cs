using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>The problems of charts for plain manifests and applications (TASK-0308), and what must stay silent.</summary>
public sealed class ManifestProblemTests
{
    private static async Task<IReadOnlyList<ArchitectureFinding>> FindAsync(
        HelmFixture fixture,
        DeploymentConfiguration? settings = null
    ) =>
        (
            await new ChartProblems(
                new HelmRenderer(),
                new HelmChartCache(Path.Combine(fixture.Root, "no-cache")),
                settings ?? new()
            ).ReadAsync(fixture.Repository, TestContext.Current.CancellationToken)
        ).Findings;

    private static string Web(string image, string name = "web") =>
        $$"""
            apiVersion: apps/v1
            kind: Deployment
            metadata: { name: {{name}} }
            spec:
              selector: { matchLabels: { app: {{name}} } }
              template:
                metadata: { labels: { app: {{name}} } }
                spec: { containers: [{ name: web, image: "{{image}}" }] }
            ---

            """;

    private static string Service(string name, string app) =>
        $"apiVersion: v1\nkind: Service\nmetadata: {{ name: {name} }}\nspec: {{ selector: {{ app: {app} }}, ports: [{{ port: 80 }}] }}\n---\n";

    private const string Ingress = """
        apiVersion: networking.k8s.io/v1
        kind: Ingress
        metadata: { name: web }
        spec: { defaultBackend: { service: { name: missing, port: { number: 80 } } } }
        ---

        """;

    [Fact]
    public async Task WorkloadsOfManifestsHaveTheSmellsOfThoseOfCharts()
    {
        using var fixture = new HelmFixture();
        fixture.Write("k8s/web.yaml", Web("shop:latest") + Service("web", "web"));

        var found = await FindAsync(fixture);

        found
            .Select(one => $"{one.Level} {one.Key} [{one.Project}] {one.Title}")
            .Should()
            .BeEquivalentTo(
                "warn container-image:k8s/web.yaml#Deployment [k8s] Deployment web: shop has the tag latest",
                "info container-resources:k8s/web.yaml#Deployment [k8s] Deployment web: no resource requests or limits",
                "info container-probe:k8s/web.yaml#Deployment [k8s] Deployment web: no readiness probe"
            );
        found.Should().OnlyContain(one => one.Source.Tool == ChartProblems.Tool);
    }

    [Fact]
    public async Task AReferenceIsJudgedOnlyWhereTheFolderHasOthersOfTheKind()
    {
        var settings = new DeploymentConfiguration
        {
            Resources = "off",
            Probe = "off",
            Image = "off",
        };
        using var fixture = new HelmFixture();
        fixture.Write("k8s/ingress.yaml", Ingress);
        (await FindAsync(fixture, settings)).Should().BeEmpty("no other Service is in the folder");

        fixture.Write("k8s/web.yaml", Web("shop:1") + Service("web", "web"));
        var one = (await FindAsync(fixture, settings)).Should().ContainSingle().Subject;
        one.Kind.Should().Be("resource-reference");
        one.Title.Should().Be("Ingress web: Service missing is not there");
        one.Key.Should().StartWith("resource-reference:k8s/ingress.yaml#");

        fixture.Write("other/service.yaml", Service("missing", "x"));
        fixture.Write("other/x.yaml", Web("shop:1", "x"));
        (await FindAsync(fixture, settings)).Should().BeEmpty("another folder declares it");

        fixture.Write("other/service.yaml", Service("found", "x"));
        (await FindAsync(fixture, settings)).Should().ContainSingle();
        fixture.Write(
            "apps/a.yaml",
            ArgoFixture.App(
                "a",
                null,
                "  source: { repoURL: https://c.example, chart: x, targetRevision: 1.0.0 }\n  destination: { namespace: default }"
            )
        );
        (await FindAsync(fixture, settings)).Should().BeEmpty("a chart from elsewhere may bring it into the namespace");
    }

    [Fact]
    public async Task AKustomizationMayAddWhatIsMissing()
    {
        using var fixture = new HelmFixture();
        fixture.Write("k8s/all.yaml", Ingress + Service("web", "nobody") + Web("shop:1"));
        fixture.Write("kustomization.yaml", "resources: [k8s/all.yaml]\n");

        (await FindAsync(fixture)).Should().NotContain(one => one.Kind == "resource-reference");
    }

    [Theory]
    [InlineData("1.2.3", null)]
    [InlineData("v1.2.3", null)]
    [InlineData("main", null)]
    [InlineData("'{{revision}}'", null)]
    [InlineData("'*'", "(*)")]
    [InlineData("1.x", "(1.x)")]
    [InlineData("'1.2'", "(1.2)")]
    [InlineData("'>=1.0.0 <2.0.0'", "(>=1.0.0 <2.0.0)")]
    [InlineData("''", "(it names none)")]
    public async Task AChartsVersionThatCanBecomeAnotherOneIsAProblem(string revision, string? shown)
    {
        using var fixture = new HelmFixture();
        fixture.Write(
            "apps/a.yaml",
            ArgoFixture.App(
                "a",
                null,
                $"  source: {{ repoURL: https://c.example, chart: x, targetRevision: {revision} }}"
            )
        );

        var found = await FindAsync(fixture);

        if (shown is null)
        {
            found.Should().BeEmpty();
            return;
        }

        var one = found.Should().ContainSingle().Subject;
        one.Title.Should().Be("Application a: the version of the chart x is not fixed " + shown);
        one.Key.Should().Be("application-revision:apps/a.yaml#a|x");
        one.Level.Should().Be("warn");
        (await FindAsync(fixture, new() { Revision = "off" })).Should().BeEmpty();
    }

    [Fact]
    public async Task ABranchOfGitIsNoFloatingVersion()
    {
        using var fixture = ArgoFixture.Applications();

        (await FindAsync(fixture)).Should().NotContain(one => one.Kind == ChartProblems.Revision);
    }

    [Fact]
    public async Task PlainCredentialsAreNamedByTheirKeyAndNeverByTheirValue()
    {
        const string Value = "hR7tq2Zp9LxW4";
        using var fixture = new HelmFixture();
        fixture.Write(
            "k8s/s.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata: {{ name: db }}\ndata: {{ password: {Convert.ToBase64String(Encoding.UTF8.GetBytes(Value))} }}\nstringData: {{ user: shop }}\n"
        );
        fixture.Write(
            "apps/a.yaml",
            ArgoFixture.App(
                "a",
                null,
                $$"""
                  source:
                    repoURL: https://robot:{{Value}}@c.example/x
                    chart: x
                    targetRevision: 1.0.0
                    helm:
                      valuesObject: { db: { password: {{Value}} } }
                      parameters: [{ name: mail.password, value: {{Value}} }]
                """
            )
        );
        // none of these is one
        fixture.Write("k8s/s.example.yaml", $"apiVersion: v1\nkind: Secret\nstringData: {{ password: {Value} }}\n");
        fixture.Write("k8s/p.yaml", "apiVersion: v1\nkind: Secret\nstringData: { password: CHANGE_ME, url: a }\n");
        fixture.Write(
            "k8s/e.yaml",
            $"apiVersion: bitnami.com/v1alpha1\nkind: SealedSecret\nspec: {{ encryptedData: {{ password: {Value} }} }}\n"
        );
        fixture.Write(
            "k8s/o.yaml",
            $"apiVersion: v1\nkind: Secret\nstringData: {{ password: \"ENC[{Value}]\" }}\nsops: {{ version: 3 }}\n"
        );

        var found = await FindAsync(fixture);

        found
            .Select(one => one.Key)
            .Should()
            .BeEquivalentTo("chart-credential:k8s/s.yaml#Secret/db", "chart-credential:apps/a.yaml#Application/a");
        found[1].Measure.Should().Be(3);
        HarnessJson.Serialize(found).Should().NotContain(Value).And.NotContain("robot");
    }
}
