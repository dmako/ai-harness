using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Kubernetes;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>Resources and links read from YAML documents, whoever made them (TASK-0305).</summary>
public sealed class KubernetesReaderTests
{
    private const string Web = """
        apiVersion: apps/v1
        kind: Deployment
        metadata: {name: web, namespace: shop}
        spec:
          replicas: 2
          template:
            metadata: {labels: {app: web, tier: front}}
            spec: {containers: [{name: web, image: "web:1"}]}
        """;

    internal static KubernetesSet Read(params string[] documents) => Read(null, documents);

    internal static KubernetesSet Read(KubernetesLimits? limits, params string[] documents) =>
        KubernetesReader.Read(
            documents
                .SelectMany(text => text.ReplaceLineEndings("\n").Split("\n---\n"))
                .Select(text => new KubernetesDocument("a.yaml", text)),
            "shop",
            limits,
            TestContext.Current.CancellationToken
        );

    private static string[] Links(KubernetesSet set) =>
        [.. set.Links.Select(link => $"{link.From} {link.Kind} {link.To}{(link.Optional ? " optional" : "")}")];

    private static KubernetesResource One(KubernetesSet set, string id) => set.Resources.Single(one => one.Id == id);

    [Fact]
    public void AResourceHasTheFactsAReaderAsksFor()
    {
        var set = Read(
            """
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: web, annotations: {helm.sh/hook: pre-install}}
            spec:
              replicas: 3
              template:
                spec:
                  initContainers: [{name: migrate, image: "tool:2"}]
                  containers:
                  - name: web
                    image: registry.example/web:1.2
                    ports: [{name: http, containerPort: 8080}, {containerPort: 53, protocol: UDP}]
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: web}
            spec: {ports: [{port: 80, targetPort: http}, {name: dns, port: 53, protocol: UDP}]}
            ---
            apiVersion: networking.k8s.io/v1
            kind: Ingress
            metadata: {name: web}
            spec: {rules: [{host: a.example}, {host: b.example}, {}], tls: [{hosts: [a.example, c.example]}]}
            ---
            apiVersion: batch/v1
            kind: CronJob
            metadata: {name: nightly}
            spec: {schedule: "0 3 * * *", jobTemplate: {spec: {template: {spec: {containers: [{name: a, image: b}]}}}}}
            ---
            apiVersion: v1
            kind: PersistentVolumeClaim
            metadata: {name: data}
            spec: {resources: {requests: {storage: 8Gi}}}
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: settings}
            data: {b.conf: x, a.conf: y}
            """
        );

        var web = One(set, "Deployment.apps/web");
        web.Group.Should().Be(KubernetesGroups.Workload);
        web.Replicas.Should().Be("3");
        web.Hook.Should().Be("pre-install");
        web.Images.Should()
            .Equal(new KubernetesImage("migrate", "tool:2", true), new("web", "registry.example/web:1.2", false));
        web.Ports.Should()
            .Equal(
                new KubernetesPort("http", "8080", "TCP") { Container = "web" },
                new("", "53", "UDP") { Container = "web" }
            );
        var service = One(set, "Service/web");
        service.Type.Should().Be("ClusterIP");
        service
            .Ports.Should()
            .Equal(new KubernetesPort("", "80", "TCP") { Target = "http" }, new("dns", "53", "UDP") { Target = "53" });
        One(set, "Ingress.networking.k8s.io/web").Hosts.Should().Equal("a.example", "b.example", "c.example");
        One(set, "CronJob.batch/nightly").Schedule.Should().Be("0 3 * * *");
        One(set, "CronJob.batch/nightly").Images.Should().ContainSingle();
        One(set, "PersistentVolumeClaim/data").Storage.Should().Be("8Gi");
        One(set, "ConfigMap/settings").Keys.Should().Equal("a.conf", "b.conf");
        set.Resources.Should().OnlyContain(one => one.Known && one.Origin == KubernetesOrigins.Declared);
        set.Yaml.Should().HaveCount(set.Resources.Count);
    }

    [Theory]
    [InlineData("v1", "Service", "service")]
    [InlineData("traefik.io/v1alpha1", "IngressRoute", "entry")]
    [InlineData("gateway.networking.k8s.io/v1", "HTTPRoute", "entry")]
    [InlineData("apps/v1", "StatefulSet", "workload")]
    [InlineData("v1", "Secret", "configuration")]
    [InlineData("external-secrets.io/v1", "ExternalSecret", "configuration")]
    [InlineData("v1", "PersistentVolumeClaim", "storage")]
    [InlineData("rbac.authorization.k8s.io/v1", "Role", "access")]
    [InlineData("networking.k8s.io/v1", "NetworkPolicy", "access")]
    [InlineData("apiextensions.k8s.io/v1", "CustomResourceDefinition", "other")]
    public void AKindHasItsGroup(string version, string kind, string group)
    {
        var one = Read($"apiVersion: {version}\nkind: {kind}\nmetadata: {{name: a}}\n").Resources[0];
        one.Group.Should().Be(group);
        one.Known.Should().BeTrue();
    }

    [Fact]
    public void AnUnknownKindIsKeptAndMarkedAndItsPodsAreLinked()
    {
        var set = Read(
            """
            apiVersion: example.test/v1
            kind: Gadget
            metadata: {name: one}
            ---
            apiVersion: example.test/v1
            kind: Runner
            metadata: {name: two}
            spec:
              template:
                metadata: {labels: {app: runner}}
                spec: {containers: [{name: a, image: "b:1", envFrom: [{configMapRef: {name: settings}}]}]}
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: runner}
            spec: {selector: {app: runner}}
            """
        );

        var gadget = One(set, "Gadget.example.test/one");
        (gadget.Known, gadget.Group).Should().Be((false, KubernetesGroups.Other));
        var runner = One(set, "Runner.example.test/two");
        (runner.Known, runner.Group).Should().Be((false, KubernetesGroups.Workload));
        Links(set)
            .Should()
            .Equal("Runner.example.test/two uses ConfigMap/settings", "Service/runner selects Runner.example.test/two");
    }

    /// <summary>Every link that is supported, by the reference that makes it.</summary>
    public static TheoryData<string, string, string, string> References =>
        new()
        {
            // entries
            {
                "networking.k8s.io/v1",
                "Ingress",
                "{rules: [{http: {paths: [{backend: {service: {name: a}}}]}}]}",
                "routes Service/a"
            },
            { "networking.k8s.io/v1", "Ingress", "{defaultBackend: {service: {name: a}}}", "routes Service/a" },
            { "networking.k8s.io/v1", "Ingress", "{tls: [{secretName: a}]}", "uses Secret/a" },
            {
                "extensions/v1beta1",
                "Ingress",
                "{rules: [{http: {paths: [{backend: {serviceName: a}}]}}]}",
                "routes Service/a"
            },
            { "traefik.io/v1alpha1", "IngressRoute", "{routes: [{services: [{name: a}]}]}", "routes Service/a" },
            {
                "traefik.io/v1alpha1",
                "IngressRoute",
                "{routes: [{services: [{name: a, namespace: far}]}]}",
                "routes Service/far/a"
            },
            {
                "traefik.io/v1alpha1",
                "IngressRoute",
                "{routes: [{services: [{name: a, kind: TraefikService}]}]}",
                "routes TraefikService.traefik.io/a"
            },
            {
                "traefik.containo.us/v1alpha1",
                "IngressRoute",
                "{routes: [{middlewares: [{name: a}]}]}",
                "routes Middleware.traefik.io/a"
            },
            { "traefik.io/v1alpha1", "IngressRouteTCP", "{tls: {secretName: a}}", "uses Secret/a" },
            {
                "traefik.io/v1alpha1",
                "IngressRouteTCP",
                "{routes: [{middlewares: [{name: a}]}]}",
                "routes MiddlewareTCP.traefik.io/a"
            },
            { "traefik.io/v1alpha1", "IngressRouteUDP", "{routes: [{services: [{name: a}]}]}", "routes Service/a" },
            { "traefik.io/v1alpha1", "TraefikService", "{mirroring: {mirrors: [{name: a}]}}", "routes Service/a" },
            { "traefik.io/v1alpha1", "TraefikService", "{weighted: {services: [{name: a}]}}", "routes Service/a" },
            { "traefik.io/v1alpha1", "TraefikService", "{mirroring: {name: a}}", "routes Service/a" },
            {
                "gateway.networking.k8s.io/v1",
                "HTTPRoute",
                "{rules: [{backendRefs: [{name: a}]}]}",
                "routes Service/a"
            },
            {
                "gateway.networking.k8s.io/v1",
                "GRPCRoute",
                "{rules: [{backendRefs: [{name: a, namespace: far}]}]}",
                "routes Service/far/a"
            },
            {
                "gateway.networking.k8s.io/v1",
                "HTTPRoute",
                "{parentRefs: [{name: a}]}",
                "routes Gateway.gateway.networking.k8s.io/a"
            },
            { "gateway.networking.k8s.io/v1", "TLSRoute", "{rules: [{backendRefs: [{name: a}]}]}", "routes Service/a" },
            { "gateway.networking.k8s.io/v1", "TCPRoute", "{rules: [{backendRefs: [{name: a}]}]}", "routes Service/a" },
            { "gateway.networking.k8s.io/v1", "UDPRoute", "{rules: [{backendRefs: [{name: a}]}]}", "routes Service/a" },
            {
                "gateway.networking.k8s.io/v1",
                "Gateway",
                "{listeners: [{tls: {certificateRefs: [{name: a}]}}]}",
                "uses Secret/a"
            },
            // what pods read and run with
            { "apps/v1", "Deployment", Pod("volumes: [{configMap: {name: a}}]"), "uses ConfigMap/a" },
            {
                "apps/v1",
                "DaemonSet",
                Pod("volumes: [{secret: {secretName: a, optional: true}}]"),
                "uses Secret/a optional"
            },
            {
                "apps/v1",
                "StatefulSet",
                Pod("volumes: [{persistentVolumeClaim: {claimName: a}}]"),
                "uses PersistentVolumeClaim/a"
            },
            {
                "apps/v1",
                "Deployment",
                Pod("volumes: [{projected: {sources: [{configMap: {name: a}}]}}]"),
                "uses ConfigMap/a"
            },
            {
                "apps/v1",
                "Deployment",
                Pod("volumes: [{projected: {sources: [{secret: {name: a}}]}}]"),
                "uses Secret/a"
            },
            { "apps/v1", "Deployment", Pod("volumes: [{csi: {nodePublishSecretRef: {name: a}}}]"), "uses Secret/a" },
            { "apps/v1", "Deployment", Pod("imagePullSecrets: [{name: a}]"), "uses Secret/a" },
            { "apps/v1", "Deployment", Pod("serviceAccountName: a"), "uses ServiceAccount/a" },
            { "apps/v1", "Deployment", Pod("serviceAccount: a"), "uses ServiceAccount/a" },
            { "batch/v1", "Job", Pod("initContainers: [{envFrom: [{secretRef: {name: a}}]}]"), "uses Secret/a" },
            { "batch/v1", "Job", Pod("initContainers: [{envFrom: [{configMapRef: {name: a}}]}]"), "uses ConfigMap/a" },
            {
                "apps/v1",
                "Deployment",
                Pod("initContainers: [{env: [{valueFrom: {secretKeyRef: {name: a}}}]}]"),
                "uses Secret/a"
            },
            {
                "apps/v1",
                "Deployment",
                Pod("initContainers: [{env: [{valueFrom: {configMapKeyRef: {name: a}}}]}]"),
                "uses ConfigMap/a"
            },
            {
                "batch/v1",
                "CronJob",
                "{jobTemplate: {spec: " + Pod("serviceAccountName: a") + "}}",
                "uses ServiceAccount/a"
            },
            { "v1", "Pod", "{containers: [], serviceAccountName: a}", "uses ServiceAccount/a" },
            // autoscalers
            {
                "autoscaling/v2",
                "HorizontalPodAutoscaler",
                "{scaleTargetRef: {apiVersion: apps/v1, kind: Deployment, name: a}}",
                "scales Deployment.apps/a"
            },
            {
                "autoscaling/v1",
                "HorizontalPodAutoscaler",
                "{scaleTargetRef: {kind: StatefulSet, name: a}}",
                "scales StatefulSet.apps/a"
            },
            {
                "autoscaling.k8s.io/v1",
                "VerticalPodAutoscaler",
                "{targetRef: {apiVersion: apps/v1, kind: Deployment, name: a}}",
                "scales Deployment.apps/a"
            },
            { "keda.sh/v1alpha1", "ScaledObject", "{scaleTargetRef: {name: a}}", "scales Deployment.apps/a" },
            // what makes something
            { "external-secrets.io/v1", "ExternalSecret", "{target: {name: a}}", "makes Secret/a" },
            { "external-secrets.io/v1", "ExternalSecret", "{}", "makes Secret/it" },
            {
                "external-secrets.io/v1",
                "ExternalSecret",
                "{target: {creationPolicy: None}, secretStoreRef: {name: a, kind: ClusterSecretStore}}",
                "uses ClusterSecretStore.external-secrets.io/a"
            },
            { "cert-manager.io/v1", "Certificate", "{secretName: a}", "makes Secret/a" },
            { "cert-manager.io/v1", "Certificate", "{issuerRef: {name: a}}", "uses Issuer.cert-manager.io/a" },
            {
                "cert-manager.io/v1",
                "Certificate",
                "{issuerRef: {name: a, kind: ClusterIssuer}}",
                "uses ClusterIssuer.cert-manager.io/a"
            },
            { "bitnami.com/v1alpha1", "SealedSecret", "{template: {metadata: {name: a}}}", "makes Secret/a" },
            {
                "apps/v1",
                "StatefulSet",
                "{volumeClaimTemplates: [{metadata: {name: data}}]}",
                "makes PersistentVolumeClaim/data-it-*"
            },
            { "v1", "PersistentVolumeClaim", "{volumeName: a}", "uses PersistentVolume/a" },
        };

    private static string Pod(string fields) => "{template: {spec: {containers: [], " + fields + "}}}";

    [Theory]
    [MemberData(nameof(References))]
    public void AReferenceLinksToItsTargetWhichIsMarkedWhenItIsNotThere(
        string version,
        string kind,
        string spec,
        string expected
    )
    {
        // another resource puts the main namespace beyond doubt
        var set = Read(Web, $"apiVersion: {version}\nkind: {kind}\nmetadata: {{name: it}}\nspec: {spec}\n");

        var link = Links(set).Should().ContainSingle().Subject;
        link[(link.IndexOf(' ', StringComparison.Ordinal) + 1)..].Should().Be(expected);
        var target = One(set, set.Links[0].To);
        target
            .Origin.Should()
            .Be(set.Links[0].Kind is KubernetesLinkKinds.Makes ? KubernetesOrigins.Made : KubernetesOrigins.External);
        target.File.Should().BeEmpty();
        set.Yaml.Should().NotContainKey(target.Id);
    }

    [Fact]
    public void AServiceAccountUsesItsSecretsInTheOrderItNamesThem() =>
        Links(
                Read(
                    "apiVersion: v1\nkind: ServiceAccount\nmetadata: {name: it}\n"
                        + "secrets: [{name: b}]\nimagePullSecrets: [{name: a}]\n"
                )
            )
            .Should()
            .Equal("ServiceAccount/it uses Secret/a", "ServiceAccount/it uses Secret/b");

    [Fact]
    public void ATraefikServiceRoutesToItsWeightedThenItsMirrorsThenTheMirrored() =>
        Links(
                Read(
                    "apiVersion: traefik.io/v1alpha1\nkind: TraefikService\nmetadata: {name: it}\n"
                        + "spec: {mirroring: {name: c, mirrors: [{name: b}]}, weighted: {services: [{name: a}]}}\n"
                )
            )
            .Should()
            .Equal(
                "TraefikService.traefik.io/it routes Service/a",
                "TraefikService.traefik.io/it routes Service/b",
                "TraefikService.traefik.io/it routes Service/c"
            );

    [Theory]
    [InlineData("example.test/v1", "Ingress", "{defaultBackend: {service: {name: a}}}")]
    [InlineData("example.test/v1", "Service", "{selector: {app: web}}")]
    [InlineData("v1", "Endpoints", "{volumeName: a}")]
    [InlineData("example.test/v1", "Certificate", "{secretName: a, issuerRef: {name: b}}")]
    [InlineData("autoscaling/v2", "HorizontalPodAutoscaler", "{}")]
    public void AKindOfAnotherApiOrWithoutATargetRefersToNothing(string version, string kind, string spec) =>
        Links(Read(Web, $"apiVersion: {version}\nkind: {kind}\nmetadata: {{name: it}}\nspec: {spec}\n"))
            .Should()
            .BeEmpty();

    [Fact]
    public void ReferencesFindWhatIsThereAndWhatIsMade()
    {
        var set = Read(
            Web,
            """
            apiVersion: apps/v1
            kind: StatefulSet
            metadata: {name: db, namespace: shop}
            spec:
              template:
                metadata: {labels: {app: db}}
                spec:
                  serviceAccountName: db
                  containers: [{name: db, image: "db:1", envFrom: [{secretRef: {name: login}}, {secretRef: {name: tls, optional: true}}]}]
            ---
            apiVersion: v1
            kind: ServiceAccount
            metadata: {name: db, namespace: shop}
            imagePullSecrets: [{name: pull}]
            ---
            apiVersion: external-secrets.io/v1
            kind: ExternalSecret
            metadata: {name: login, namespace: shop}
            ---
            apiVersion: cert-manager.io/v1
            kind: Certificate
            metadata: {name: cert, namespace: shop}
            spec: {secretName: tls}
            """
        );

        Links(set)
            .Should()
            .BeEquivalentTo(
                "StatefulSet.apps/db uses Secret/login",
                "StatefulSet.apps/db uses Secret/tls optional",
                "StatefulSet.apps/db uses ServiceAccount/db",
                "ServiceAccount/db uses Secret/pull",
                "ExternalSecret.external-secrets.io/login makes Secret/login",
                "Certificate.cert-manager.io/cert makes Secret/tls"
            );
        One(set, "Secret/login").Origin.Should().Be(KubernetesOrigins.Made);
        One(set, "Secret/pull").Origin.Should().Be(KubernetesOrigins.External);
        One(set, "ServiceAccount/db").Origin.Should().Be(KubernetesOrigins.Declared);
    }

    [Theory]
    [InlineData("{app: web}", true)]
    [InlineData("{app: web, tier: front}", true)]
    [InlineData("{app: web, tier: back}", false)]
    [InlineData("{app: web, other: x}", false)]
    public void AServiceSelectsPodsThatHaveAllItsLabels(string selector, bool fits)
    {
        var set = Read(
            Web,
            $"apiVersion: v1\nkind: Service\nmetadata: {{name: web, namespace: shop}}\nspec: {{selector: {selector}}}\n"
        );

        var target = One(set, set.Links.Should().ContainSingle().Subject.To);
        target
            .Id.Should()
            .Be(
                fits
                    ? "Deployment.apps/web"
                    : "Pod/"
                        + selector
                            .Trim('{', '}')
                            .Replace(": ", "=", StringComparison.Ordinal)
                            .Replace(", ", ",", StringComparison.Ordinal)
            );
        target.Origin.Should().Be(fits ? KubernetesOrigins.Declared : KubernetesOrigins.External);
    }

    [Theory]
    [InlineData(
        "{matchLabels: {app: web}, matchExpressions: [{key: tier, operator: In, values: [back, front]}]}",
        true
    )]
    [InlineData("{matchLabels: {app: web}, matchExpressions: [{key: tier, operator: NotIn, values: [front]}]}", false)]
    [InlineData("{matchExpressions: [{key: tier, operator: Exists}, {key: canary, operator: DoesNotExist}]}", true)]
    [InlineData("{matchExpressions: [{key: tier, operator: DoesNotExist}]}", false)]
    [InlineData("{}", true)]
    public void ADisruptionBudgetAndANetworkPolicySelectWithExpressionsToo(string selector, bool fits)
    {
        var set = Read(
            Web,
            $$"""
            apiVersion: policy/v1
            kind: PodDisruptionBudget
            metadata: {name: web, namespace: shop}
            spec: {selector: {{selector}}}
            ---
            apiVersion: networking.k8s.io/v1
            kind: NetworkPolicy
            metadata: {name: web, namespace: shop}
            spec: {podSelector: {{selector}}}
            """
        );

        string[] expected = fits
            ?
            [
                "PodDisruptionBudget.policy/web protects Deployment.apps/web",
                "NetworkPolicy.networking.k8s.io/web restricts Deployment.apps/web",
            ]
            : [];
        Links(set)
            .Where(link => link.EndsWith(" Deployment.apps/web", StringComparison.Ordinal))
            .Should()
            .Equal(expected);
    }

    [Fact]
    public void WhatSelectsNothingHasNoLink() =>
        Links(
                Read(
                    Web,
                    "apiVersion: v1\nkind: Service\nmetadata: {name: a, namespace: shop}\nspec: {type: ExternalName}\n",
                    "apiVersion: v1\nkind: Service\nmetadata: {name: b, namespace: shop}\nspec: {selector: {}}\n",
                    "apiVersion: policy/v1\nkind: PodDisruptionBudget\nmetadata: {name: c, namespace: shop}\nspec: {}\n"
                )
            )
            .Should()
            .BeEmpty();

    [Fact]
    public void NothingLinksIntoAnotherNamespaceUnlessTheReferenceNamesIt()
    {
        var set = Read(
            Web,
            """
            apiVersion: v1
            kind: Service
            metadata: {name: web, namespace: far}
            spec: {selector: {app: web}}
            ---
            apiVersion: networking.k8s.io/v1
            kind: Ingress
            metadata: {name: web, namespace: shop}
            spec: {defaultBackend: {service: {name: web, namespace: far}}}
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: settings, namespace: far}
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: api, namespace: shop}
            spec: {template: {spec: {containers: [{name: a, envFrom: [{configMapRef: {name: settings}}]}]}}}
            ---
            apiVersion: autoscaling/v2
            kind: HorizontalPodAutoscaler
            metadata: {name: web, namespace: far}
            spec: {scaleTargetRef: {apiVersion: apps/v1, kind: Deployment, name: web}}
            ---
            apiVersion: traefik.io/v1alpha1
            kind: IngressRoute
            metadata: {name: web, namespace: shop}
            spec: {routes: [{match: "Host(`a.example`) || Host(`b.example`)", services: [{name: web, namespace: far}]}]}
            """
        );

        Links(set)
            .Should()
            .BeEquivalentTo(
                "Service/far/web selects Pod/far/app=web",
                "Ingress.networking.k8s.io/web routes Service/web",
                "Deployment.apps/api uses ConfigMap/settings",
                "HorizontalPodAutoscaler.autoscaling/far/web scales Deployment.apps/far/web",
                "IngressRoute.traefik.io/web routes Service/far/web"
            );
        foreach (
            var missing in new[] { "Pod/far/app=web", "Service/web", "ConfigMap/settings", "Deployment.apps/far/web" }
        )
        {
            One(set, missing).Origin.Should().Be(KubernetesOrigins.External, missing);
        }

        One(set, "Service/far/web").Origin.Should().Be(KubernetesOrigins.Declared);
        One(set, "IngressRoute.traefik.io/web").Hosts.Should().Equal("a.example", "b.example");
    }

    [Fact]
    public void BindingsLeadToTheirRoleAndAccounts()
    {
        var set = Read(
            Web,
            """
            apiVersion: rbac.authorization.k8s.io/v1
            kind: RoleBinding
            metadata: {name: one, namespace: shop}
            roleRef: {apiGroup: rbac.authorization.k8s.io, kind: ClusterRole, name: view}
            subjects: [{kind: ServiceAccount, name: web}, {kind: User, name: someone}]
            ---
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRoleBinding
            metadata: {name: two}
            roleRef: {apiGroup: rbac.authorization.k8s.io, kind: ClusterRole, name: reader}
            subjects: [{kind: ServiceAccount, name: web, namespace: far}]
            ---
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRole
            metadata: {name: reader}
            """
        );

        Links(set)
            .Should()
            .BeEquivalentTo(
                "RoleBinding.rbac.authorization.k8s.io/one binds ClusterRole.rbac.authorization.k8s.io/view",
                "RoleBinding.rbac.authorization.k8s.io/one binds ServiceAccount/web",
                "ClusterRoleBinding.rbac.authorization.k8s.io/two binds ClusterRole.rbac.authorization.k8s.io/reader",
                "ClusterRoleBinding.rbac.authorization.k8s.io/two binds ServiceAccount/far/web"
            );
        One(set, "ClusterRole.rbac.authorization.k8s.io/reader").Namespace.Should().BeNull();
        One(set, "ClusterRole.rbac.authorization.k8s.io/view").Origin.Should().Be(KubernetesOrigins.External);
    }

    [Fact]
    public void IdsLeaveOutTheMainNamespaceAndStayApart()
    {
        static string[] Ids(string space) =>
            [
                .. Read(
                    Web.Replace("shop", space, StringComparison.Ordinal),
                    $"apiVersion: v1\nkind: ConfigMap\nmetadata: {{name: a, namespace: {space}}}\n",
                    "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: a, namespace: elsewhere}\n",
                    $"apiVersion: v1\nkind: ConfigMap\nmetadata: {{name: a, namespace: {space}}}\n"
                )
                    .Resources.Select(one => one.Id),
            ];

        Ids("dev").Should().Equal("Deployment.apps/web", "ConfigMap/a", "ConfigMap/elsewhere/a", "ConfigMap/a~2");
        Ids("prod").Should().Equal(Ids("dev"));
    }

    [Fact]
    public void ListsAreTakenApart()
    {
        var set = Read(
            """
            apiVersion: v1
            kind: List
            items:
            - {apiVersion: v1, kind: ConfigMap, metadata: {name: a}}
            - {apiVersion: v1, kind: List, items: [{apiVersion: v1, kind: Service, metadata: {name: b}}]}
            ---
            apiVersion: v1
            kind: ConfigMapList
            items: [{metadata: {name: c}}]
            """
        );

        set.Resources.Select(one => one.Id).Should().Equal("ConfigMap/a", "Service/b", "ConfigMap/c");
    }

    [Fact]
    public void WhatIsNoResourceIsNamedAndTheOthersStay()
    {
        var set = Read(Web, "a: 1", "- a", "# nothing", "a: b: c", "kind: Oddity\nmetadata: text\nspec: [1]\n");

        set.Resources.Select(one => one.Id).Should().Equal("Deployment.apps/web", "Oddity/(unnamed)");
        set.Failures.Should().HaveCount(3).And.OnlyContain(one => one.Kind == HelmFailureKinds.Unknown);
    }

    [Fact]
    public void ResourcesAndLinksAreBounded()
    {
        string[] many =
        [
            .. Enumerable
                .Range(0, 50)
                .Select(at =>
                    Web.Replace("name: web, namespace", $"name: web{at}, namespace", StringComparison.Ordinal)
                ),
        ];
        const string Service =
            "apiVersion: v1\nkind: Service\nmetadata: {name: a, namespace: shop}\nspec: {selector: {app: web}}\n";

        var resources = Read(new() { Resources = 20 }, many);
        resources.Resources.Should().HaveCount(20);
        resources.Cut.Should().BeTrue();
        resources.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Limit);
        var links = Read(new() { Links = 10 }, [.. many, Service]);
        links.Links.Should().HaveCount(10);
        links.Cut.Should().BeTrue();
    }

    [Fact]
    public void AliasesThatMultiplyEndAtTheLimitAndNotInMemory()
    {
        var text = new StringBuilder(
            "kind: ConfigMap\napiVersion: v1\nmetadata: {name: a}\nx0: &x0 [a, a, a, a, a, a, a, a, a, a]\n"
        );
        for (var at = 1; at < 12; at++)
        {
            text.Append($"x{at}: &x{at} [").AppendJoin(',', Enumerable.Repeat($"*x{at - 1}", 10)).Append("]\n");
        }

        var watch = Stopwatch.StartNew();
        var set = Read(text.ToString(), Web);

        set.Cut.Should().BeTrue();
        set.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Limit);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public void ACancelledTokenEndsTheReading()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        FluentActions
            .Invoking(() => KubernetesReader.Read([new("a", Web)], "shop", null, stopped.Token))
            .Should()
            .Throw<OperationCanceledException>();
    }

    [Fact]
    public void AComparisonNamesWhatWasAddedRemovedAndChanged()
    {
        const string Rest = """
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: settings, namespace: NS}
            data: {same: x}
            """;
        var dev = Read(
            Web.Replace("shop", "dev", StringComparison.Ordinal),
            Rest.Replace("NS", "dev", StringComparison.Ordinal),
            "apiVersion: v1\nkind: Service\nmetadata: {name: old, namespace: dev}\n",
            "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: moved, namespace: tools-dev}\n"
        );
        var prod = Read(
            Web.Replace("shop", "prod", StringComparison.Ordinal)
                .Replace("web:1", "web:2", StringComparison.Ordinal)
                .Replace("replicas: 2", "minReadySeconds: 5", StringComparison.Ordinal)
                .Replace("}]}", "}, {name: side, image: s}]}", StringComparison.Ordinal),
            Rest.Replace("NS", "prod", StringComparison.Ordinal),
            "apiVersion: v1\nkind: Service\nmetadata: {name: new, namespace: prod}\n",
            "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: moved, namespace: tools-prod}\n"
        );

        var (changes, same, _) = KubernetesComparer.Compare(dev, prod, TestContext.Current.CancellationToken);

        same.Should().Be(1, "the namespace of the environment alone is no change");
        changes
            .Select(one => $"{one.State} {one.FromId} {one.ToId}")
            .Should()
            .Equal(
                "changed Deployment.apps/web Deployment.apps/web",
                "removed Service/old ",
                "changed ConfigMap/tools-dev/moved ConfigMap/tools-prod/moved",
                "added  Service/new"
            );
        changes[0]
            .Fields.Should()
            .Equal(
                new KubernetesFieldChange("spec.minReadySeconds", null, "5"),
                new("spec.replicas", "2", null),
                new("spec.template.spec.containers[web].image", "web:1", "web:2"),
                new("spec.template.spec.containers[side]", null, """{"image":"s","name":"side"}""")
            );
        changes[2].Fields.Should().Equal(new KubernetesFieldChange("metadata.namespace", "tools-dev", "tools-prod"));
    }

    [Fact]
    public void LongTextsAreComparedFromWhereTheyPartAndFieldsAreBounded()
    {
        static string Map(string text, int keys) =>
            "apiVersion: v1\nkind: ConfigMap\nmetadata: {name: a}\ndata:\n  \"file.conf\": "
            + new string('a', 5_000)
            + text
            + "\n"
            + string.Concat(Enumerable.Range(0, keys).Select(at => $"  k{at:000}: {text}\n"));

        var one = KubernetesComparer
            .Compare(Read(Map("left", 0)), Read(Map("right", 0)), TestContext.Current.CancellationToken)
            .Changes.Should()
            .ContainSingle()
            .Subject;
        one.Fields.Should()
            .Equal(
                new KubernetesFieldChange(
                    "data[file.conf]",
                    "…" + new string('a', 40) + "left",
                    "…" + new string('a', 40) + "right"
                )
            );

        var many = KubernetesComparer
            .Compare(Read(Map("left", 300)), Read(Map("right", 300)), TestContext.Current.CancellationToken)
            .Changes[0];
        many.Fields.Should().HaveCount(100);
        many.Cut.Should().BeTrue();
    }
}
