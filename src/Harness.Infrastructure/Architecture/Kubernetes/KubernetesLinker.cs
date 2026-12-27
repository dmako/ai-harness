using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// Finds the links between resources from what their documents say. A name leads only to the resource of that kind in the
/// namespace the reference means; what is not there becomes an external resource, so that nothing is lost.
/// </summary>
internal sealed class KubernetesLinker
{
    private const string Pods = "Pod";

    private readonly record struct Key(string Api, string Kind, string Space, string Name);

    /// <summary>What a resource of a kind refers to, beyond what its pods need.</summary>
    private static readonly Dictionary<
        (string Kind, string Api),
        Action<KubernetesLinker, KubernetesItem, Table?>
    > References = new()
    {
        [("Ingress", KubernetesKinds.Networking)] = static (linker, item, spec) => linker.Ingress(item, spec),
        [("IngressRoute", KubernetesKinds.Traefik)] = static (linker, item, spec) => linker.IngressRoute(item, spec),
        [("IngressRouteTCP", KubernetesKinds.Traefik)] = static (linker, item, spec) => linker.IngressRoute(item, spec),
        [("IngressRouteUDP", KubernetesKinds.Traefik)] = static (linker, item, spec) => linker.IngressRoute(item, spec),
        [("TraefikService", KubernetesKinds.Traefik)] = static (linker, item, spec) =>
            linker.TraefikService(item, spec),
        [("HTTPRoute", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.GatewayRoute(item, spec),
        [("GRPCRoute", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.GatewayRoute(item, spec),
        [("TLSRoute", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.GatewayRoute(item, spec),
        [("TCPRoute", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.GatewayRoute(item, spec),
        [("UDPRoute", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.GatewayRoute(item, spec),
        [("Gateway", KubernetesKinds.Gateway)] = static (linker, item, spec) => linker.Listeners(item, spec),
        [("Service", "")] = static (linker, item, spec) =>
            linker.Select(item, KubernetesLinkKinds.Selects, KubernetesSelector.Labels(spec.Map("selector"))),
        [("PodDisruptionBudget", "policy")] = static (linker, item, spec) =>
            linker.Select(item, KubernetesLinkKinds.Protects, KubernetesSelector.Full(spec.Map("selector"))),
        [("NetworkPolicy", KubernetesKinds.Networking)] = static (linker, item, spec) =>
            linker.Select(item, KubernetesLinkKinds.Restricts, KubernetesSelector.Full(spec.Map("podSelector") ?? [])),
        [("HorizontalPodAutoscaler", KubernetesKinds.Autoscaling)] = static (linker, item, spec) =>
            linker.Scale(item, spec.Map("scaleTargetRef")),
        [("ScaledObject", KubernetesKinds.Keda)] = static (linker, item, spec) =>
            linker.Scale(item, spec.Map("scaleTargetRef")),
        [("VerticalPodAutoscaler", KubernetesKinds.VerticalAutoscaling)] = static (linker, item, spec) =>
            linker.Scale(item, spec.Map("targetRef")),
        [("RoleBinding", KubernetesKinds.Rbac)] = static (linker, item, _) => linker.Binding(item),
        [("ClusterRoleBinding", KubernetesKinds.Rbac)] = static (linker, item, _) => linker.Binding(item),
        [("ServiceAccount", "")] = static (linker, item, _) => linker.AccountSecrets(item),
        [("ExternalSecret", KubernetesKinds.ExternalSecrets)] = static (linker, item, spec) =>
            linker.Named(item, spec.Map("secretStoreRef"), KubernetesKinds.ExternalSecrets, "SecretStore"),
        [("Certificate", KubernetesKinds.CertManager)] = static (linker, item, spec) =>
            linker.Named(item, spec.Map("issuerRef"), KubernetesKinds.CertManager, "Issuer"),
        [("PersistentVolumeClaim", "")] = static (linker, item, spec) =>
            linker.Use(item, "PersistentVolume", spec.Text("volumeName")),
    };

    private readonly IReadOnlyList<KubernetesItem> _items;
    private readonly KubernetesIds _ids;
    private readonly KubernetesLimits _limits;
    private readonly HelmBudget _budget;
    private readonly Dictionary<Key, string> _index = [];
    private readonly Dictionary<KubernetesLink, bool> _links = [];
    private readonly ILookup<string, (KubernetesItem Item, KubernetesPod Pod)> _pods;

    public KubernetesLinker(
        IReadOnlyList<KubernetesItem> items,
        KubernetesIds ids,
        KubernetesLimits limits,
        HelmBudget budget
    )
    {
        (_items, _ids, _limits, _budget) = (items, ids, limits, budget);
        foreach (var item in items)
        {
            var one = item.Resource;
            _index.TryAdd(new(item.Api, one.Kind, one.Namespace ?? "", one.Name), one.Id);
        }

        _pods = items
            .Select(item => (Item: item, Pod: KubernetesPod.Of(item.Resource.Kind, item.Body)))
            .Where(one => one.Pod is not null)
            .ToLookup(one => one.Item.Resource.Namespace ?? "", one => (one.Item, one.Pod!), StringComparer.Ordinal);
    }

    /// <summary>Resources that are not in the documents: made by one of them, or external.</summary>
    public List<KubernetesResource> Added { get; } = [];

    public IReadOnlyList<KubernetesLink> Links() =>
        [.. _links.Select(link => link.Value ? link.Key with { Optional = true } : link.Key)];

    public bool Cut { get; private set; }

    public void Run()
    {
        // first what the documents make, so that a reference to it does not count as external
        foreach (var item in _items)
        {
            Makes(item);
        }

        foreach (var item in _items)
        {
            _budget.Check();
            One(item);
            if (KubernetesPod.Of(item.Resource.Kind, item.Body) is { } pod)
            {
                Workload(item, pod);
            }
        }
    }

    private void Makes(KubernetesItem item)
    {
        var (spec, name) = (item.Body.Map("spec"), item.Resource.Name);
        switch (item.Resource.Kind, item.Api)
        {
            case ("ExternalSecret", KubernetesKinds.ExternalSecrets)
                when spec.Text("target", "creationPolicy") is not "None":
                Make(item, "Secret", KubernetesFields.Filled(spec.Text("target", "name")) ?? name);
                break;
            case ("Certificate", KubernetesKinds.CertManager):
                Make(item, "Secret", spec.Text("secretName"));
                break;
            case ("SealedSecret", KubernetesKinds.SealedSecrets):
                Make(item, "Secret", KubernetesFields.Filled(spec.Text("template", "metadata", "name")) ?? name);
                break;
            case ("StatefulSet", "apps"):
                foreach (var claim in spec.Maps("volumeClaimTemplates"))
                {
                    // one for each pod: data-web-0, data-web-1
                    Make(
                        item,
                        "PersistentVolumeClaim",
                        $"{claim.Text("metadata", "name")}-{name}-*",
                        KubernetesFields.Filled(claim.Text("spec", "resources", "requests", "storage"))
                    );
                }

                break;
        }
    }

    private void Make(KubernetesItem item, string kind, string name, string? storage = null)
    {
        if (name.Length > 0)
        {
            Link(
                item,
                KubernetesLinkKinds.Makes,
                Target("", kind, item.Resource.Namespace, name, KubernetesOrigins.Made, storage)
            );
        }
    }

    private void One(KubernetesItem item)
    {
        if (References.TryGetValue((item.Resource.Kind, item.Api), out var refer))
        {
            refer(this, item, item.Body.Map("spec"));
        }
    }

    private void TraefikService(KubernetesItem item, Table? spec)
    {
        Traefik(item, spec.Maps("weighted", "services"));
        Traefik(item, spec.Maps("mirroring", "mirrors"));
        Traefik(item, spec.Map("mirroring") is { } mirrored ? [mirrored] : []);
    }

    private void Listeners(KubernetesItem item, Table? spec)
    {
        foreach (var secret in spec.Maps("listeners").SelectMany(one => one.Maps("tls", "certificateRefs")))
        {
            Refer(item, KubernetesLinkKinds.Uses, "", "Secret", secret, foreign: true);
        }
    }

    private void AccountSecrets(KubernetesItem item)
    {
        foreach (var secret in item.Body.Maps("imagePullSecrets").Concat(item.Body.Maps("secrets")))
        {
            Refer(item, KubernetesLinkKinds.Uses, "", "Secret", secret);
        }
    }

    private void Ingress(KubernetesItem item, Table? spec)
    {
        IEnumerable<Table?> backends =
        [
            spec.Map("defaultBackend"),
            spec.Map("backend"),
            .. spec.Maps("rules").SelectMany(rule => rule.Maps("http", "paths")).Select(path => path.Map("backend")),
        ];
        foreach (var backend in backends)
        {
            // the second one is from before networking.k8s.io/v1
            Route(item, backend.Text("service", "name"));
            Route(item, backend.Text("serviceName"));
        }

        foreach (var tls in spec.Maps("tls"))
        {
            Use(item, "Secret", tls.Text("secretName"));
        }
    }

    private void Route(KubernetesItem item, string service)
    {
        if (service.Length > 0)
        {
            Link(item, KubernetesLinkKinds.Routes, Target("", "Service", item.Resource.Namespace, service));
        }
    }

    private void IngressRoute(KubernetesItem item, Table? spec)
    {
        foreach (var route in spec.Maps("routes"))
        {
            Traefik(item, route.Maps("services"));
            foreach (var middleware in route.Maps("middlewares"))
            {
                Refer(
                    item,
                    KubernetesLinkKinds.Routes,
                    KubernetesKinds.Traefik,
                    item.Resource.Kind is "IngressRouteTCP" ? "MiddlewareTCP" : "Middleware",
                    middleware,
                    foreign: true
                );
            }
        }

        Use(item, "Secret", spec.Text("tls", "secretName"));
    }

    private void Traefik(KubernetesItem item, IEnumerable<Table> services)
    {
        foreach (var service in services)
        {
            var own = service.Text("kind") is "TraefikService";
            Refer(
                item,
                KubernetesLinkKinds.Routes,
                own ? KubernetesKinds.Traefik : "",
                own ? "TraefikService" : "Service",
                service,
                foreign: true
            );
        }
    }

    private void GatewayRoute(KubernetesItem item, Table? spec)
    {
        foreach (var backend in spec.Maps("rules").SelectMany(rule => rule.Maps("backendRefs")))
        {
            Refer(
                item,
                KubernetesLinkKinds.Routes,
                backend.Text("group"),
                KubernetesFields.Filled(backend.Text("kind")) ?? "Service",
                backend,
                foreign: true
            );
        }

        foreach (var parent in spec.Maps("parentRefs"))
        {
            Refer(
                item,
                KubernetesLinkKinds.Routes,
                parent.ContainsKey("group") ? parent.Text("group") : KubernetesKinds.Gateway,
                KubernetesFields.Filled(parent.Text("kind")) ?? "Gateway",
                parent,
                foreign: true
            );
        }
    }

    private void Scale(KubernetesItem item, Table? target)
    {
        if (target is null)
        {
            return;
        }

        var kind = KubernetesFields.Filled(target.Text("kind")) ?? "Deployment";
        var version = KubernetesFields.Filled(target.Text("apiVersion"));
        var api =
            version is null && KubernetesKinds.Find("apps", kind) is not null
                ? "apps"
                : KubernetesKinds.Api(version ?? "", kind);
        Refer(item, KubernetesLinkKinds.Scales, api, kind, target);
    }

    private void Binding(KubernetesItem item)
    {
        if (item.Body.Map("roleRef") is { } role)
        {
            Refer(item, KubernetesLinkKinds.Binds, KubernetesKinds.Rbac, role.Text("kind"), role);
        }

        // users and groups are no resources
        foreach (var subject in item.Body.Maps("subjects").Where(one => one.Text("kind") is "ServiceAccount"))
        {
            Refer(item, KubernetesLinkKinds.Binds, "", "ServiceAccount", subject, foreign: true);
        }
    }

    /// <summary>A reference that may choose the kind it means, such as an issuer or a secret store.</summary>
    private void Named(KubernetesItem item, Table? reference, string api, string kind)
    {
        if (reference is not null)
        {
            Refer(
                item,
                KubernetesLinkKinds.Uses,
                KubernetesFields.Filled(reference.Text("group")) ?? api,
                KubernetesFields.Filled(reference.Text("kind")) ?? kind,
                reference
            );
        }
    }

    private void Workload(KubernetesItem item, KubernetesPod pod)
    {
        foreach (var volume in pod.Spec.Maps("volumes"))
        {
            Need(item, volume.Map("configMap"), "ConfigMap");
            Need(item, volume.Map("secret"), "Secret", "secretName");
            Need(item, volume.Map("persistentVolumeClaim"), "PersistentVolumeClaim", "claimName");
            Need(item, volume.Map("csi", "nodePublishSecretRef"), "Secret");
            foreach (var source in volume.Maps("projected", "sources"))
            {
                Need(item, source.Map("configMap"), "ConfigMap");
                Need(item, source.Map("secret"), "Secret");
            }
        }

        foreach (var (container, _) in pod.Containers)
        {
            foreach (var source in container.Maps("envFrom"))
            {
                Need(item, source.Map("configMapRef"), "ConfigMap");
                Need(item, source.Map("secretRef"), "Secret");
            }

            foreach (var source in container.Maps("env").Select(one => one.Map("valueFrom")))
            {
                Need(item, source.Map("configMapKeyRef"), "ConfigMap");
                Need(item, source.Map("secretKeyRef"), "Secret");
            }
        }

        foreach (var secret in pod.Spec.Maps("imagePullSecrets"))
        {
            Need(item, secret, "Secret");
        }

        var account = KubernetesFields.Filled(pod.Spec.Text("serviceAccountName")) ?? pod.Spec.Text("serviceAccount");
        // every namespace has the default one
        if (
            account is not "default"
            || _index.ContainsKey(new("", "ServiceAccount", item.Resource.Namespace ?? "", account))
        )
        {
            Use(item, "ServiceAccount", account);
        }
    }

    /// <summary>A reference of a pod to something in its own namespace.</summary>
    private void Need(KubernetesItem item, Table? reference, string kind, string field = "name") =>
        Use(item, kind, reference.Text(field), reference.At("optional") is true);

    private void Use(KubernetesItem item, string kind, string name, bool optional = false)
    {
        if (name.Length > 0)
        {
            Link(item, KubernetesLinkKinds.Uses, Target("", kind, item.Resource.Namespace, name), optional);
        }
    }

    /// <param name="item">The resource that refers.</param>
    /// <param name="link">What the link says.</param>
    /// <param name="api">The API group of the target.</param>
    /// <param name="kind">Its kind.</param>
    /// <param name="reference">Holds its name.</param>
    /// <param name="foreign">Whether the reference may name another namespace; otherwise it means its own.</param>
    private void Refer(KubernetesItem item, string link, string api, string kind, Table reference, bool foreign = false)
    {
        var name = reference.Text("name");
        if (name.Length is 0 || kind.Length is 0)
        {
            return;
        }

        var space = foreign ? KubernetesFields.Filled(reference.Text("namespace")) : null;
        Link(item, link, Target(api, kind, space ?? item.Resource.Namespace, name));
    }

    private void Select(KubernetesItem item, string link, KubernetesSelector? selector)
    {
        if (selector is null)
        {
            return;
        }

        var found = false;
        foreach (var (target, pod) in _pods[item.Resource.Namespace ?? ""])
        {
            _budget.Step();
            if (selector.Fits(pod.Labels))
            {
                found = true;
                Link(item, link, target.Resource.Id);
            }
        }

        if (!found && !selector.All)
        {
            var text = KubernetesFields.Clip(selector.ToString());
            Link(item, link, Target("", Pods, item.Resource.Namespace, text));
        }
    }

    /// <summary>The id of a resource, which is added when the documents do not have it.</summary>
    private string Target(
        string api,
        string kind,
        string? space,
        string name,
        string origin = KubernetesOrigins.External,
        string? storage = null
    )
    {
        var known = KubernetesKinds.Find(api, kind);
        space = known is { Cluster: true } ? null : space;
        var key = new Key(api, kind, space ?? "", name);
        if (_index.TryGetValue(key, out var id))
        {
            return id;
        }

        if (_items.Count + Added.Count >= 2 * _limits.Resources)
        {
            Cut = true;
            return "";
        }

        id = _ids.New(api, kind, space, name);
        _index.Add(key, id);
        Added.Add(
            new(id, kind, name, known?.Group ?? KubernetesGroups.Other)
            {
                Namespace = space,
                Origin = origin,
                Known = known is not null,
                Storage = storage,
            }
        );
        return id;
    }

    private void Link(KubernetesItem from, string kind, string to, bool optional = false)
    {
        if (to.Length is 0 || to.Equals(from.Resource.Id, StringComparison.Ordinal))
        {
            return;
        }

        var link = new KubernetesLink(from.Resource.Id, to, kind);
        if (_links.TryGetValue(link, out var before))
        {
            // one reference that needs the target is enough
            _links[link] = before && optional;
        }
        else if (_links.Count >= _limits.Links)
        {
            Cut = true;
        }
        else
        {
            _links.Add(link, optional);
        }
    }
}
