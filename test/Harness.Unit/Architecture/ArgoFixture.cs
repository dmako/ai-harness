namespace Harness.Unit.Architecture;

/// <summary>
/// A repository as teams keep one for Argo CD: seven applications in six files, manifests and one chart that wraps
/// another. Nothing of it is real.
/// </summary>
internal static class ArgoFixture
{
    public const string Planted = "planted-value-7f3a";

    public static HelmFixture Applications()
    {
        var fixture = new HelmFixture();
        fixture.Write(
            ".git/config",
            """
            [remote "origin"]
                url = git@git.acme.example:platform/gitops-prod.git
            """,
            listed: false
        );
        fixture.Write(
            "apps/secrets.yaml",
            App("external-secrets", -1, Oci("external-secrets", "external-secrets"))
                + "---\n"
                + App("secrets", -1, Oci("secrets", "apps-ns"))
        );
        fixture.Write(
            "apps/traefik.yaml",
            App(
                "traefik",
                -1,
                $$"""
                  sources:
                    - repoURL: https://charts.acme.example/traefik
                      chart: traefik
                      targetRevision: 34.1.0
                      helm:
                        valueFiles: ["$values/traefik/values-prod.yaml"]
                        valuesObject:
                          deployment: { replicas: 3 }
                          dashboard: { password: {{Planted}} }
                    - repoURL: oci://registry.acme.example/platform/gitops-prod
                      targetRevision: latest
                      ref: values
                  destination: { name: in-cluster, namespace: traefik }
                """
            )
        );
        fixture.Write("traefik/values-prod.yaml", "service: { type: LoadBalancer }\n");
        fixture.Write(
            "apps/argocd.yaml",
            App(
                "argocd",
                null,
                """
                  source:
                    repoURL: oci://registry.acme.example/platform/gitops-prod
                    targetRevision: latest
                    path: argocd
                    helm: { releaseName: argo, valueFiles: [values-prod.yaml] }
                  destination: { server: https://kubernetes.default.svc, namespace: argocd }
                """
            )
        );
        fixture.Write("argocd/Chart.yaml", "apiVersion: v2\nname: argocd\nversion: 0.1.0\n");
        fixture.Write("argocd/values.yaml", "replicas: 1\n");
        fixture.Write("argocd/values-prod.yaml", "replicas: 2\n");
        fixture.Write(
            "argocd/templates/server.yaml",
            """
            apiVersion: apps/v1
            kind: Deployment
            metadata: { name: "{{ .Release.Name }}-server", namespace: "{{ .Release.Namespace }}" }
            spec:
              replicas: {{ .Values.replicas }}
              selector: { matchLabels: { app: server } }
              template:
                metadata: { labels: { app: server } }
                spec: { containers: [{ name: server, image: "argo:1.0" }] }
            """
        );
        fixture.Write("apps/openbao.yaml", App("openbao", null, Oci("openbao", "openbao")));
        fixture.Write(
            "apps/gateway.yaml",
            App("external-secrets-config", null, Oci("external-secrets-config", "external-secrets"))
        );
        fixture.Write(
            "apps/monitoring.yaml",
            App(
                "monitoring",
                null,
                """
                  source:
                    repoURL: registry.acme.example/platform/charts
                    chart: monitoring-stack
                    targetRevision: 1.0.0
                    helm: { valueFiles: [values-eu.yaml] }
                  destination: { server: https://kubernetes.default.svc, namespace: monitoring }
                """
            )
        );
        fixture.Write(
            "external-secrets/store.yaml",
            "apiVersion: external-secrets.io/v1\nkind: ClusterSecretStore\nmetadata: { name: bao }\n"
        );
        fixture.Write(
            "external-secrets-config/config.yaml",
            "apiVersion: v1\nkind: ConfigMap\nmetadata: { name: eso }\ndata: { a: b }\n"
        );
        fixture.Write(
            "secrets/pull.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata: {{ name: pull }}\nstringData:\n  token: {Planted}\n"
        );
        fixture.Write(
            "openbao/bao.yaml",
            """
            apiVersion: v1
            kind: Service
            metadata: { name: bao }
            spec: { selector: { app: bao }, ports: [{ port: 8200 }] }
            ---
            apiVersion: apps/v1
            kind: StatefulSet
            metadata: { name: bao }
            spec:
              serviceName: bao
              selector: { matchLabels: { app: bao } }
              template:
                metadata: { labels: { app: bao } }
                spec: { containers: [{ name: bao, image: "bao:2.1" }] }
            """
        );
        return fixture;
    }

    private static string Oci(string path, string space) =>
        $$"""
              source:
                repoURL: oci://registry.acme.example/platform/gitops-prod
                targetRevision: latest
                path: {{path}}
              destination: { server: https://kubernetes.default.svc, namespace: {{space}} }
            """;

    public static string App(string name, int? wave, string spec) =>
        $"""
            apiVersion: argoproj.io/v1alpha1
            kind: Application
            metadata:
              name: {name}
              namespace: argocd
            {(wave is null ? "" : $"  annotations: {{ argocd.argoproj.io/sync-wave: \"{wave}\" }}")}
            spec:
              project: platform
            {spec}
              syncPolicy: {"{ automated: { prune: true, selfHeal: true } }"}

            """;
}
