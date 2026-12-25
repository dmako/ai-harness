using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>The rows of a deployment graph, from what lets traffic in to what is stored.</summary>
public static class KubernetesGroups
{
    /// <summary>Lets traffic in: Ingress, Traefik's IngressRoute, the Gateway API's gateways and routes.</summary>
    public const string Entry = "entry";
    public const string Service = "service";

    /// <summary>What runs containers, also of a kind harness does not know but that has a pod template.</summary>
    public const string Workload = "workload";

    /// <summary>ConfigMaps, Secrets, and what makes Secrets, such as ExternalSecret and Certificate.</summary>
    public const string Configuration = "configuration";
    public const string Storage = "storage";

    /// <summary>Accounts, roles, their bindings, and network policies.</summary>
    public const string Access = "access";

    /// <summary>The rest: autoscalers, disruption budgets, definitions, namespaces and every unknown kind.</summary>
    public const string Other = "other";
}

/// <summary>Where a resource of the graph comes from.</summary>
public static class KubernetesOrigins
{
    /// <summary>One of the documents read.</summary>
    public const string Declared = "declared";

    /// <summary>Not in the documents, but one of them makes it in the cluster: a Secret of an ExternalSecret.</summary>
    public const string Made = "made";

    /// <summary>Only referred to: it has to be in the cluster already, or is missing.</summary>
    public const string External = "external";
}

/// <summary>What a link says; it goes from the resource that names or selects to the one it needs.</summary>
public static class KubernetesLinkKinds
{
    /// <summary>An entry to the Service, and to other entries (a middleware, a gateway) it goes through.</summary>
    public const string Routes = "routes";

    /// <summary>A Service to the workloads its selector fits.</summary>
    public const string Selects = "selects";

    /// <summary>A resource to a ConfigMap, Secret, claim or account it reads or runs with.</summary>
    public const string Uses = "uses";

    /// <summary>An autoscaler to its target.</summary>
    public const string Scales = "scales";

    /// <summary>A disruption budget to the workloads it covers.</summary>
    public const string Protects = "protects";

    /// <summary>A NetworkPolicy to the workloads whose traffic it limits.</summary>
    public const string Restricts = "restricts";

    /// <summary>A binding to its role, and to the accounts that get it.</summary>
    public const string Binds = "binds";

    /// <summary>To what the resource creates: the Secret of an ExternalSecret or a Certificate, a claim of a StatefulSet.</summary>
    public const string Makes = "makes";
}

/// <summary>A container of a workload.</summary>
/// <param name="Init">Whether it runs before the others.</param>
public sealed record KubernetesImage(
    [property: JsonPropertyName("container")] string Container,
    [property: JsonPropertyName("image")] string Image,
    [property: JsonPropertyName("init")] bool Init
);

/// <summary>A port of a Service, a container or a gateway.</summary>
/// <param name="Port">Its number, or what the document says instead of one.</param>
public sealed record KubernetesPort(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("port")] string Port,
    [property: JsonPropertyName("protocol")] string Protocol
)
{
    /// <summary>The port of the pod that a Service's port leads to.</summary>
    [JsonPropertyName("target"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }

    /// <summary>The container that listens on it.</summary>
    [JsonPropertyName("container"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Container { get; init; }
}

/// <summary>
/// A Kubernetes resource with the facts a reader asks for first, wherever its YAML came from. It never holds a value of
/// a Secret.
/// </summary>
/// <param name="Id">
/// <c>Kind.group/name</c>, such as <c>Deployment.apps/web</c> or <c>Service/web</c>; <c>Kind.group/namespace/name</c>
/// outside the set's main namespace. The same resource has the same id in every environment.
/// </param>
/// <param name="Group">One of <see cref="KubernetesGroups"/>.</param>
public sealed record KubernetesResource(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("group")] string Group
)
{
    [JsonPropertyName("api_version")]
    public string ApiVersion { get; init; } = "";

    /// <summary>Null for a resource of the whole cluster.</summary>
    [JsonPropertyName("namespace"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; init; }

    /// <summary>One of <see cref="KubernetesOrigins"/>; only a declared one has a file and YAML.</summary>
    [JsonPropertyName("origin")]
    public string Origin { get; init; } = KubernetesOrigins.Declared;

    /// <summary>Whether harness knows the kind; of one it does not, only a pod template is looked at.</summary>
    [JsonPropertyName("known")]
    public bool Known { get; init; } = true;

    /// <summary>The file it came from, as the source names it: a chart's template relative to the chart.</summary>
    [JsonPropertyName("file")]
    public string File { get; init; } = "";

    /// <summary>The same file relative to the repository; null when it is not there, as in a packed dependency.</summary>
    [JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    /// <summary>When Helm runs it, such as <c>pre-install</c>; null for what is not a hook.</summary>
    [JsonPropertyName("hook"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Hook { get; init; }

    /// <summary>The type of a Service or a Secret.</summary>
    [JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; init; }

    /// <summary>As written; null when the document does not say, which Kubernetes takes as one.</summary>
    [JsonPropertyName("replicas"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Replicas { get; init; }

    /// <summary>When a CronJob runs.</summary>
    [JsonPropertyName("schedule"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Schedule { get; init; }

    /// <summary>The size a volume claim asks for.</summary>
    [JsonPropertyName("storage"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Storage { get; init; }

    [JsonPropertyName("images")]
    public IReadOnlyList<KubernetesImage> Images { get; init; } = [];

    [JsonPropertyName("ports")]
    public IReadOnlyList<KubernetesPort> Ports { get; init; } = [];

    /// <summary>The host names an entry answers for.</summary>
    [JsonPropertyName("hosts")]
    public IReadOnlyList<string> Hosts { get; init; } = [];

    /// <summary>The keys of a ConfigMap or Secret, without their values.</summary>
    [JsonPropertyName("keys")]
    public IReadOnlyList<string> Keys { get; init; } = [];
}

/// <summary>A link between two resources, by their ids.</summary>
/// <param name="Kind">One of <see cref="KubernetesLinkKinds"/>.</param>
public sealed record KubernetesLink(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("kind")] string Kind
)
{
    /// <summary>The document says that it also works without the target.</summary>
    [JsonPropertyName("optional"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Optional { get; init; }
}

/// <summary>A field that differs between two versions of a resource; a side that does not have it is null.</summary>
/// <param name="Path">Such as <c>spec.template.spec.containers[web].image</c>.</param>
public sealed record KubernetesFieldChange(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("from")] string? From,
    [property: JsonPropertyName("to")] string? To
);

/// <summary>A resource that is not the same in two sets.</summary>
/// <param name="State"><c>added</c>, <c>removed</c> or <c>changed</c>.</param>
public sealed record KubernetesChange(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("group")] string Group
)
{
    /// <summary>Its id in the first set; null for an added one.</summary>
    [JsonPropertyName("from_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FromId { get; init; }

    /// <summary>Its id in the second set; null for a removed one.</summary>
    [JsonPropertyName("to_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToId { get; init; }

    [JsonPropertyName("fields")]
    public IReadOnlyList<KubernetesFieldChange> Fields { get; init; } = [];

    /// <summary>Whether more fields differ than are listed.</summary>
    [JsonPropertyName("cut"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Cut { get; init; }
}
