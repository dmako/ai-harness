using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Kubernetes;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>What is likely to cause trouble in the cluster (TASK-0307), by the documents alone: no chart is needed.</summary>
public sealed class KubernetesProblemTests
{
    private const string Good =
        "image: web:1, ports: [{containerPort: 80}], readinessProbe: {tcpSocket: {port: 80}}, "
        + "resources: {requests: {cpu: 10m}, limits: {memory: 64Mi}}";

    private static string Workload(
        string containers,
        string kind = "Deployment",
        string spec = "",
        string about = ""
    ) =>
        $$"""
            apiVersion: apps/v1
            kind: {{kind}}
            metadata: { name: web{{about}} }
            spec: {template: {metadata: {labels: {app: web} }, spec: { {{spec}} containers: [{{containers}}]} } }
            """;

    private const string Service = """
        apiVersion: v1
        kind: Service
        metadata: {name: web}
        spec: {selector: {app: web}, ports: [{port: 80}]}
        """;

    /// <summary>Each as <c>kind resource container: detail</c>.</summary>
    private static string[] Problems(params string[] documents) =>
        [
            .. KubernetesReaderTests
                .Read(documents)
                .Problems.Select(one => $"{one.Kind} {one.Resource.Id} {one.Container}: {one.Detail}"),
        ];

    [Fact]
    public void AWorkloadThatHasEverythingHasNoProblem() =>
        Problems(Workload($"{{name: web, {Good}}}"), Service).Should().BeEmpty();

    [Theory]
    [InlineData("web", "web has no tag")]
    [InlineData("registry.example:5000/shop/web", "registry.example:5000/shop/web has no tag")]
    [InlineData("web:latest", "web has the tag latest")]
    [InlineData("we b", "its image has no tag")]
    [InlineData("web:1.2", null)]
    [InlineData("web:latest@sha256:abc", null)]
    [InlineData("registry.example:5000/web:1", null)]
    // what deploys it fills these in; the cluster refuses them as they are
    [InlineData("", null)]
    [InlineData(":", null)]
    [InlineData("web:", null)]
    public void AnImageNeedsAFixedTagOrADigest(string image, string? problem) =>
        KubernetesProblems.Floating(image).Should().Be(problem);

    [Fact]
    public void ContainersWithoutRequestsOrLimitsAreNamed()
    {
        Problems(
                Workload(
                    "{name: none, image: 'a:1'}, {name: half, image: 'a:1', resources: {requests: {cpu: 1}}}, "
                        + "{name: empty, image: 'a:1', resources: {limits: {}}}, "
                        + "{name: full, image: 'a:1', resources: {limits: {memory: 1Gi}}}",
                    spec: "initContainers: [{name: once, image: 'a:1'}, {name: side, image: 'a:1', restartPolicy: Always}],"
                )
            )
            .Should()
            .BeEquivalentTo(
                "container-resources Deployment.apps/web side: no resource requests or limits",
                "container-resources Deployment.apps/web none: no resource requests or limits",
                "container-resources Deployment.apps/web half: no resource limits",
                "container-resources Deployment.apps/web empty: no resource requests or limits"
            );
    }

    [Fact]
    public void LimitsOfThePodOrOfTheNamespaceCount()
    {
        Problems(Workload("{name: web, image: 'a:1'}", spec: "resources: {limits: {memory: 1Gi}},")).Should().BeEmpty();
        Problems(
                Workload("{name: web, image: 'a:1'}"),
                "apiVersion: v1\nkind: LimitRange\nmetadata: {name: all}\nspec: {limits: []}"
            )
            .Should()
            .BeEmpty();
    }

    [Fact]
    public void OnlyWhatAServiceSendsTrafficToNeedsAReadinessProbe()
    {
        const string Limited = "image: 'a:1', resources: {limits: {memory: 1Gi}}";
        Problems(Workload($"{{name: web, {Limited}}}"), Service)
            .Should()
            .Equal("container-probe Deployment.apps/web web: no readiness probe");
        Problems(Workload($"{{name: web, {Limited}}}")).Should().BeEmpty("nothing sends it requests");
        Problems(
                Workload($"{{name: side, {Limited}}}, {{name: web, {Limited}, readinessProbe: {{exec: {{}}}}}}"),
                Service
            )
            .Should()
            .BeEmpty("nobody says which one listens, and one of them is asked");
        Problems(
                Workload($"{{name: side, {Limited}}}, {{name: web, {Limited}, ports: [{{containerPort: 80}}]}}"),
                Service
            )
            .Should()
            .Equal("container-probe Deployment.apps/web web: no readiness probe");
    }

    [Fact]
    public void HooksAndTestsAreNotJudgedAsWhatKeepsRunning()
    {
        Problems(Workload("{name: a, image: 'a:1'}", about: ", annotations: {helm.sh/hook: pre-install}"))
            .Should()
            .BeEmpty();
        Problems(Workload("{name: a, image: a}", about: ", annotations: {helm.sh/hook: test}")).Should().BeEmpty();
    }

    [Fact]
    public void ReferencesToWhatIsNowhereAreNamed()
    {
        Problems(
                """
                apiVersion: networking.k8s.io/v1
                kind: Ingress
                metadata: {name: web}
                spec: {rules: [{http: {paths: [{path: /, pathType: Prefix, backend: {service: {name: gone, port: {number: 80}}}}]}}]}
                """,
                Service,
                """
                apiVersion: autoscaling/v2
                kind: HorizontalPodAutoscaler
                metadata: {name: web}
                spec: {scaleTargetRef: {apiVersion: apps/v1, kind: Deployment, name: other}, maxReplicas: 2}
                """
            )
            .Should()
            .BeEquivalentTo(
                "resource-reference Ingress.networking.k8s.io/web : Service gone is not there",
                "resource-reference Service/web : no workload has the labels it selects [app=web]",
                "resource-reference HorizontalPodAutoscaler.autoscaling/web : Deployment other is not there"
            );
    }

    /// <summary>Optional, a Secret (made elsewhere on purpose), in every namespace, or in another one.</summary>
    [Fact]
    public void WhatIsMeantToBeElsewhereIsNoProblem() =>
        Problems(
                Workload(
                    $"{{name: web, {Good}, envFrom: [{{configMapRef: {{name: may, optional: true}}}}, {{secretRef: {{name: login}}}}]}}",
                    spec: "volumes: [{name: ca, configMap: {name: kube-root-ca.crt}}],"
                ),
                """
                apiVersion: rbac.authorization.k8s.io/v1
                kind: ClusterRoleBinding
                metadata: {name: web}
                roleRef: {apiGroup: rbac.authorization.k8s.io, kind: ClusterRole, name: view}
                subjects: [{kind: ServiceAccount, name: robot, namespace: tools}]
                """
            )
            .Should()
            .BeEmpty();

    [Fact]
    public void WhatAnOperatorMayMakeIsNotMissing()
    {
        const string Selecting = "apiVersion: v1\nkind: Service\nmetadata: {name: db}\nspec: {selector: {cluster: db}}";
        const string Operated = "apiVersion: example.com/v1\nmetadata: {name: db}\nkind: ";
        Problems(Selecting, Operated + "Database").Should().BeEmpty();
        Problems(Selecting, Operated + "ServiceMonitor").Should().ContainSingle("a monitor makes no pods");
    }
}
