using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>Something about a declared resource that is likely to cause trouble in the cluster.</summary>
/// <param name="Kind">One of the constants of <see cref="KubernetesProblems"/>, which are also the kinds of the findings.</param>
/// <param name="Detail">
/// What is wrong, in words. It names kinds and names, never other text of the document: a container's <c>env</c> and
/// <c>args</c>, a ConfigMap's values and annotations can hold a credential.
/// </param>
internal sealed record KubernetesProblem(string Kind, KubernetesResource Resource, string Detail)
{
    /// <summary>The container it is about; empty for the resource as a whole.</summary>
    public string Container { get; init; } = "";

    /// <summary>For a reference: what is not there.</summary>
    public KubernetesResource? Target { get; init; }

    /// <summary>For a reference: one of <see cref="KubernetesLinkKinds"/>.</summary>
    public string Link { get; init; } = "";
}

/// <summary>
/// The rules about resources, whoever declared them: a rendered chart, or plain manifests. Whether everything that
/// belongs together was read is only known to the caller, who then may have to leave out the references.
/// </summary>
internal static partial class KubernetesProblems
{
    public const string Reference = "resource-reference";
    public const string Resources = "container-resources";
    public const string Probe = "container-probe";
    public const string Image = "container-image";

    public const string NoRequests = "no resource requests or limits";
    public const string NoLimits = "no resource limits";

    private const string Pods = "Pod";

    /// <summary>What usually stands beside what refers to it, so that its absence means something.</summary>
    /// <remarks>
    /// Not a Secret: that it is kept out of the documents is how it should be. Not issuers, stores, gateways and
    /// middlewares: one serves many applications.
    /// </remarks>
    private static readonly HashSet<string> Expected = new(StringComparer.Ordinal)
    {
        "Service",
        Pods,
        "Deployment",
        "StatefulSet",
        "DaemonSet",
        "ReplicaSet",
        "Rollout",
        "ConfigMap",
        "PersistentVolumeClaim",
        "ServiceAccount",
        "Role",
    };

    /// <summary>Workloads that keep running; others end, and nothing waits for them to be ready.</summary>
    private static readonly HashSet<string> Lasting = new(StringComparer.Ordinal)
    {
        "Deployment",
        "StatefulSet",
        "DaemonSet",
        "ReplicaSet",
        "Rollout",
    };

    /// <summary>Kinds an operator reads that make no pods, services or accounts of their own.</summary>
    private static readonly string[] Harmless = ["Monitor", "Rule", "Probe", "Policy", "Dashboard", "Endpoint"];

    /// <param name="items">What the documents declare.</param>
    /// <param name="added">What they only refer to or make.</param>
    /// <param name="links">The links between them.</param>
    /// <param name="home">The main namespace.</param>
    public static List<KubernetesProblem> Read(
        IReadOnlyList<KubernetesItem> items,
        IReadOnlyList<KubernetesResource> added,
        IReadOnlyList<KubernetesLink> links,
        string home
    )
    {
        Dictionary<string, KubernetesItem> declared = new(StringComparer.Ordinal);
        foreach (var item in items.Where(item => !IsTest(item.Resource)))
        {
            declared.TryAdd(item.Resource.Id, item);
        }

        var served = links
            .Where(link => link.Kind is KubernetesLinkKinds.Selects)
            .Select(link => link.To)
            .ToHashSet(StringComparer.Ordinal);
        // a default for every container of the namespace
        var limited = items
            .Where(item => item.Resource.Kind is "LimitRange")
            .Select(item => item.Resource.Namespace)
            .ToHashSet(StringComparer.Ordinal);
        List<KubernetesProblem> found = [];
        foreach (var item in items.Where(item => declared.ContainsKey(item.Resource.Id)))
        {
            if (KubernetesPod.Of(item.Resource.Kind, item.Body) is not { } pod)
            {
                continue;
            }

            found.AddRange(Images(item.Resource, pod));
            // a hook runs once while the release is installed
            if (item.Resource.Hook is null)
            {
                if (!limited.Contains(item.Resource.Namespace))
                {
                    found.AddRange(Budgets(item.Resource, pod));
                }

                if (served.Contains(item.Resource.Id) && Lasting.Contains(item.Resource.Kind))
                {
                    found.AddRange(Probes(item.Resource, pod));
                }
            }
        }

        if (!items.Any(MayMake))
        {
            found.AddRange(References(declared, added, links, home));
        }

        return found;
    }

    private static bool IsTest(KubernetesResource resource) =>
        resource.Hook?.Contains("test", StringComparison.Ordinal) is true
        || resource.File.Contains("templates/tests/", StringComparison.Ordinal);

    /// <summary>A resource of an operator: what it makes in the cluster is not known here.</summary>
    private static bool MayMake(KubernetesItem item) =>
        !item.Resource.Known
        && !Array.Exists(Harmless, end => item.Resource.Kind.EndsWith(end, StringComparison.Ordinal));

    private static IEnumerable<KubernetesProblem> Images(KubernetesResource resource, KubernetesPod pod) =>
        from image in pod.Images
        let wrong = Floating(image.Image)
        where wrong is not null
        select new KubernetesProblem(Image, resource, wrong) { Container = image.Container };

    /// <summary>What is wrong with an image that can be another one tomorrow; null for a fixed one.</summary>
    internal static string? Floating(string image)
    {
        image = image.Trim();
        // one without a name, or with nothing after its colon, is refused by the cluster: what deploys it fills it in
        if (image.Length is 0 || image.Contains('@', StringComparison.Ordinal))
        {
            return null;
        }

        var last = image[(image.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
        var colon = last.IndexOf(':', StringComparison.Ordinal);
        var name = colon < 0 ? image : image[..^(last.Length - colon)];
        var shown = Name().IsMatch(name) ? name : "its image";
        return (colon < 0 ? "" : last[(colon + 1)..]) switch
        {
            "" when colon < 0 => $"{shown} has no tag",
            "latest" => $"{shown} has the tag latest",
            _ => null,
        };
    }

    private static IEnumerable<KubernetesProblem> Budgets(KubernetesResource resource, KubernetesPod pod)
    {
        if (Filled(pod.Spec, "limits"))
        {
            yield break; // given for the pod as a whole
        }

        foreach (var (container, init) in pod.Containers)
        {
            // one that runs before the others is short-lived, unless it is a sidecar
            if (Filled(container, "limits") || (init && container.Text("restartPolicy") is not "Always"))
            {
                continue;
            }

            var requests = Filled(container, "requests") || Filled(pod.Spec, "requests");
            yield return new(Resources, resource, requests ? NoLimits : NoRequests)
            {
                Container = container.Text("name"),
            };
        }
    }

    private static bool Filled(Table table, string field) => table.Map("resources", field) is { Count: > 0 };

    /// <summary>
    /// Only of pods that a Service sends traffic to: that is what a readiness probe decides. With several containers,
    /// those that listen on a port.
    /// </summary>
    private static IEnumerable<KubernetesProblem> Probes(KubernetesResource resource, KubernetesPod pod)
    {
        List<Table> containers = [.. pod.Spec.Maps("containers")];
        List<Table> listening = [.. containers.Where(one => one.List("ports").Count > 0)];
        // which one of them listens is not said: one probe is enough
        if (listening.Count is 0 && containers.Exists(one => one.Map("readinessProbe") is not null))
        {
            return [];
        }

        return (listening.Count > 0 ? listening : [.. containers.Take(1)])
            .Where(one => one.Map("readinessProbe") is null)
            .Select(one => new KubernetesProblem(Probe, resource, "no readiness probe")
            {
                Container = one.Text("name"),
            });
    }

    /// <summary>References within the main namespace; another one, named on purpose, says that the target is elsewhere.</summary>
    private static IEnumerable<KubernetesProblem> References(
        Dictionary<string, KubernetesItem> declared,
        IReadOnlyList<KubernetesResource> added,
        IReadOnlyList<KubernetesLink> links,
        string home
    )
    {
        var absent = added
            .Where(one =>
                one.Origin is KubernetesOrigins.External
                && Expected.Contains(one.Kind)
                && home.Equals(one.Namespace, StringComparison.Ordinal)
                // every namespace, and the namespace default, have these
                && (one.Kind, one.Name) is not (("ConfigMap", "kube-root-ca.crt") or ("Service", "kubernetes"))
            )
            .ToDictionary(one => one.Id, StringComparer.Ordinal);
        foreach (var link in links.Where(link => !link.Optional))
        {
            if (absent.TryGetValue(link.To, out var target) && declared.TryGetValue(link.From, out var from))
            {
                yield return new(Reference, from.Resource, Absent(target)) { Target = target, Link = link.Kind };
            }
        }
    }

    private static string Absent(KubernetesResource target)
    {
        if (target.Kind is Pods)
        {
            var labels = Labels().IsMatch(target.Name) ? $" [{target.Name}]" : "";
            return "no workload has the labels it selects" + labels;
        }

        return $"{target.Kind} {(Name().IsMatch(target.Name) ? target.Name : "it names")} is not there";
    }

    /// <summary>A name as Kubernetes and registries allow it; anything else is not repeated.</summary>
    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9._:/-]{0,148}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"\A[A-Za-z0-9._/=,! -]{1,200}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Labels();
}
