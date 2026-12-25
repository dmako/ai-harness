using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>The pods a resource runs: their labels and what they are made of.</summary>
internal sealed record KubernetesPod(Table? Labels, Table Spec)
{
    /// <summary>
    /// Null for a resource that runs none. An unknown kind counts when it has a pod template in the usual place, as
    /// many operators' resources do.
    /// </summary>
    public static KubernetesPod? Of(string kind, Table body)
    {
        var holder = kind switch
        {
            "Pod" => body,
            "CronJob" => body.Map("spec", "jobTemplate", "spec", "template"),
            "PodTemplate" => body.Map("template"),
            _ => body.Map("spec", "template"),
        };
        return holder.Map("spec") is { } spec && spec.At("containers") is List<object?>
            ? new(holder.Map("metadata", "labels"), spec)
            : null;
    }

    public IEnumerable<(Table Container, bool Init)> Containers =>
        Spec.Maps("initContainers")
            .Select(one => (one, true))
            .Concat(Spec.Maps("containers").Select(one => (one, false)));

    public IEnumerable<KubernetesImage> Images =>
        Containers.Select(one => new KubernetesImage(
            one.Container.Text("name"),
            one.Container.Text("image"),
            one.Init
        ));

    public IEnumerable<KubernetesPort> Ports =>
        Containers.SelectMany(one =>
            one.Container.Maps("ports")
                .Select(port => new KubernetesPort(
                    port.Text("name"),
                    port.Text("containerPort"),
                    KubernetesReader.Protocol(port)
                )
                {
                    Container = one.Container.Text("name"),
                })
        );
}

/// <summary>The host names an entry answers for.</summary>
internal static partial class KubernetesHosts
{
    public static IEnumerable<string> Of(string kind, Table? spec) =>
        kind switch
        {
            "Ingress" => spec.Maps("rules")
                .Select(rule => rule.Text("host"))
                .Concat(spec.Maps("tls").SelectMany(tls => tls.List("hosts").Select(KubernetesFields.Text)))
                .Where(host => host.Length > 0),
            "IngressRoute" or "IngressRouteTCP" => spec.Maps("routes").SelectMany(route => Matched(route.At("match"))),
            "HTTPRoute" or "GRPCRoute" or "TLSRoute" => spec.List("hostnames")
                .Select(KubernetesFields.Text)
                .Where(host => host.Length > 0),
            "Gateway" => spec.Maps("listeners")
                .Select(listener => listener.Text("hostname"))
                .Where(host => host.Length > 0),
            _ => [],
        };

    /// <summary>The hosts of a Traefik rule such as <c>Host(`a.example`) &amp;&amp; PathPrefix(`/api`)</c>.</summary>
    private static IEnumerable<string> Matched(object? rule) =>
        rule is string text
            ? Host()
                .Matches(KubernetesFields.Clip(text, 4_000))
                .SelectMany(call => Quoted().Matches(call.Groups[1].Value))
                .Select(name => KubernetesFields.Clip(name.Groups[1].Value))
            : [];

    [GeneratedRegex(@"\bHost(?:SNI)?\(([^)]*)\)", RegexOptions.CultureInvariant)]
    private static partial Regex Host();

    [GeneratedRegex("""[`"']([^`"']+)[`"']""", RegexOptions.CultureInvariant)]
    private static partial Regex Quoted();
}
