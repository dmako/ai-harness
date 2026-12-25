using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>What harness knows of a kind.</summary>
/// <param name="Cluster">Whether its resources are in no namespace.</param>
internal sealed record KubernetesKind(string Group, bool Cluster = false);

/// <summary>The kinds harness knows, by API group (empty for the core one) and name.</summary>
internal static class KubernetesKinds
{
    public const string Networking = "networking.k8s.io";
    public const string Gateway = "gateway.networking.k8s.io";
    public const string Traefik = "traefik.io";
    public const string Rbac = "rbac.authorization.k8s.io";
    public const string ExternalSecrets = "external-secrets.io";
    public const string CertManager = "cert-manager.io";
    public const string SealedSecrets = "bitnami.com";
    public const string Autoscaling = "autoscaling";
    public const string VerticalAutoscaling = "autoscaling.k8s.io";
    public const string Keda = "keda.sh";

    private static readonly Dictionary<(string Api, string Kind), KubernetesKind> Known = Fill();

    private static Dictionary<(string Api, string Kind), KubernetesKind> Fill()
    {
        Dictionary<(string Api, string Kind), KubernetesKind> known = [];
        Add(KubernetesGroups.Entry, Networking, "Ingress", "IngressClass!");
        Add(KubernetesGroups.Entry, Gateway, "Gateway", "GatewayClass!", "HTTPRoute", "GRPCRoute", "TLSRoute");
        Add(KubernetesGroups.Entry, Gateway, "TCPRoute", "UDPRoute", "ReferenceGrant");
        Add(KubernetesGroups.Entry, Traefik, "IngressRoute", "IngressRouteTCP", "IngressRouteUDP", "Middleware");
        Add(KubernetesGroups.Entry, Traefik, "MiddlewareTCP", "TraefikService", "TLSOption", "TLSStore");
        Add(KubernetesGroups.Entry, Traefik, "ServersTransport", "ServersTransportTCP");
        Add(KubernetesGroups.Service, "", "Service", "Endpoints");
        Add(KubernetesGroups.Service, "discovery.k8s.io", "EndpointSlice");
        Add(KubernetesGroups.Workload, "", "Pod", "ReplicationController", "PodTemplate");
        Add(KubernetesGroups.Workload, "apps", "Deployment", "StatefulSet", "DaemonSet", "ReplicaSet");
        Add(KubernetesGroups.Workload, "batch", "Job", "CronJob");
        Add(KubernetesGroups.Workload, "argoproj.io", "Rollout");
        Add(KubernetesGroups.Configuration, "", "ConfigMap", "Secret");
        Add(KubernetesGroups.Configuration, ExternalSecrets, "ExternalSecret", "ClusterExternalSecret!", "PushSecret");
        Add(KubernetesGroups.Configuration, ExternalSecrets, "SecretStore", "ClusterSecretStore!");
        Add(KubernetesGroups.Configuration, SealedSecrets, "SealedSecret");
        Add(KubernetesGroups.Configuration, CertManager, "Certificate", "CertificateRequest", "Issuer");
        Add(KubernetesGroups.Configuration, CertManager, "ClusterIssuer!");
        Add(KubernetesGroups.Storage, "", "PersistentVolumeClaim", "PersistentVolume!");
        Add(KubernetesGroups.Storage, "storage.k8s.io", "StorageClass!", "CSIDriver!", "VolumeAttachment!");
        Add(KubernetesGroups.Storage, "snapshot.storage.k8s.io", "VolumeSnapshot", "VolumeSnapshotClass!");
        Add(KubernetesGroups.Access, "", "ServiceAccount");
        Add(KubernetesGroups.Access, Rbac, "Role", "RoleBinding", "ClusterRole!", "ClusterRoleBinding!");
        Add(KubernetesGroups.Access, Networking, "NetworkPolicy");
        Add(KubernetesGroups.Other, "", "Namespace!", "LimitRange", "ResourceQuota");
        Add(KubernetesGroups.Other, Autoscaling, "HorizontalPodAutoscaler");
        Add(KubernetesGroups.Other, VerticalAutoscaling, "VerticalPodAutoscaler");
        Add(KubernetesGroups.Other, Keda, "ScaledObject");
        Add(KubernetesGroups.Other, "policy", "PodDisruptionBudget");
        Add(KubernetesGroups.Other, "scheduling.k8s.io", "PriorityClass!");
        Add(KubernetesGroups.Other, "node.k8s.io", "RuntimeClass!");
        Add(KubernetesGroups.Other, "coordination.k8s.io", "Lease");
        Add(KubernetesGroups.Other, "apiregistration.k8s.io", "APIService!");
        Add(KubernetesGroups.Other, "apiextensions.k8s.io", "CustomResourceDefinition!");
        Add(KubernetesGroups.Other, "admissionregistration.k8s.io", "MutatingWebhookConfiguration!");
        Add(KubernetesGroups.Other, "admissionregistration.k8s.io", "ValidatingWebhookConfiguration!");
        Add(KubernetesGroups.Other, "admissionregistration.k8s.io", "ValidatingAdmissionPolicy!");
        Add(KubernetesGroups.Other, "admissionregistration.k8s.io", "ValidatingAdmissionPolicyBinding!");
        return known;

        // a mark after the name says that it belongs to the whole cluster
        void Add(string group, string api, params ReadOnlySpan<string> kinds)
        {
            foreach (var kind in kinds)
            {
                known[(api, kind.TrimEnd('!'))] = new(group, kind is [.., '!']);
            }
        }
    }

    public static KubernetesKind? Find(string api, string kind) => Known.GetValueOrDefault((api, kind));

    /// <summary>The API group of an <c>apiVersion</c>; a group that a kind has left counts as its present one.</summary>
    public static string Api(string version, string kind)
    {
        var slash = version.IndexOf('/', StringComparison.Ordinal);
        return (slash < 0 ? "" : version[..slash]) switch
        {
            "extensions" => kind is "Ingress" or "NetworkPolicy" ? Networking : "apps",
            "traefik.containo.us" => Traefik,
            "certmanager.k8s.io" => CertManager,
            var api => api,
        };
    }
}
