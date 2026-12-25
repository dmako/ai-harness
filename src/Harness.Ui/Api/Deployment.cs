namespace Harness.Ui.Api;

// What a repository deploys (UiReadService.Helm): GET /api/projects/{id}/helm, helm/deployment, helm/resource,
// helm/compare, helm/dependencies, and POST helm/download. The server renders and reads the YAML; no answer has a value
// of a Secret. All texts come from the charts: they are shown as plain text only.
// Required members are always in the server's answer.

/// <summary>GET …/helm: the repository's charts, each with the environments it can be rendered for.</summary>
public sealed class HelmCharts
{
    public required IReadOnlyList<HelmChartEntry> Charts { get; init; }
}

public sealed class HelmChartEntry
{
    public required HelmChart Chart { get; init; }

    /// <summary>The first one is always the chart's own values.</summary>
    public required IReadOnlyList<HelmEnvironment> Environments { get; init; }
}

public sealed class HelmChart
{
    /// <summary>Its folder relative to the repository; empty for the root.</summary>
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Version { get; init; }
    public string Description { get; init; } = "";

    /// <summary>It only offers templates to other charts and renders nothing itself.</summary>
    public bool Library { get; init; }

    /// <summary>Why its Chart.yaml could not be read.</summary>
    public string? Error { get; init; }
}

/// <summary>An environment: <c>default</c>, a value file beside the chart, a folder of them, or a layer over one.</summary>
public sealed class HelmEnvironment
{
    public required string Id { get; init; }
    public required string Name { get; init; }

    /// <summary>defaults, file, folder or layer.</summary>
    public required string Kind { get; init; }
    public IReadOnlyList<string> ValueFiles { get; init; } = [];

    /// <summary>The id of the environment a layer lies over.</summary>
    public string? Over { get; init; }
}

/// <summary>GET …/helm/deployment: what a chart deploys in one environment, without YAML.</summary>
public sealed class Deployment
{
    public required string Chart { get; init; }
    public required HelmEnvironment Environment { get; init; }

    /// <summary>The release's name harness assumed: the chart's.</summary>
    public required string Release { get; init; }

    /// <summary>The namespace most resources are in.</summary>
    public required string Namespace { get; init; }
    public required IReadOnlyList<DeployedResource> Resources { get; init; }
    public required IReadOnlyList<DeployedLink> Links { get; init; }

    /// <summary>There are more resources or links than harness lists.</summary>
    public bool Cut { get; init; }
    public IReadOnlyList<HelmDependency> Dependencies { get; init; } = [];
    public IReadOnlyList<HelmDownloadHost> Downloads { get; init; } = [];
    public IReadOnlyList<HelmFailure> Failures { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>A Kubernetes resource with its facts; the id is the same in every environment.</summary>
public sealed class DeployedResource
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }

    /// <summary>entry, service, workload, configuration, storage, access or other.</summary>
    public required string Group { get; init; }
    public string ApiVersion { get; init; } = "";
    public string? Namespace { get; init; }

    /// <summary>declared, made (another resource creates it) or external (only referred to).</summary>
    public string Origin { get; init; } = "declared";
    public bool Known { get; init; } = true;

    /// <summary>The template it came from, relative to the chart.</summary>
    public string File { get; init; } = "";

    /// <summary>The same file relative to the repository; null when it is not there, as in a packed dependency.</summary>
    public string? Path { get; init; }
    public string? Hook { get; init; }
    public string? Type { get; init; }
    public string? Replicas { get; init; }
    public string? Schedule { get; init; }
    public string? Storage { get; init; }
    public IReadOnlyList<DeployedImage> Images { get; init; } = [];
    public IReadOnlyList<DeployedPort> Ports { get; init; } = [];
    public IReadOnlyList<string> Hosts { get; init; } = [];

    /// <summary>The keys of a ConfigMap or Secret, never their values.</summary>
    public IReadOnlyList<string> Keys { get; init; } = [];
}

public sealed class DeployedImage
{
    public required string Container { get; init; }
    public required string Image { get; init; }
    public bool Init { get; init; }
}

public sealed class DeployedPort
{
    public required string Name { get; init; }
    public required string Port { get; init; }
    public required string Protocol { get; init; }
    public string? Target { get; init; }
    public string? Container { get; init; }
}

/// <summary>A link from the resource that names or selects to the one it needs.</summary>
public sealed class DeployedLink
{
    public required string From { get; init; }
    public required string To { get; init; }

    /// <summary>routes, selects, uses, scales, protects, restricts, binds or makes.</summary>
    public required string Kind { get; init; }
    public bool Optional { get; init; }
}

/// <summary>A template or value file that failed.</summary>
public sealed class HelmFailure
{
    public required string File { get; init; }

    /// <summary>chart, unsupported, dependency, limit or unknown; only chart is the chart's fault.</summary>
    public required string Kind { get; init; }
    public required string Reason { get; init; }
}

/// <summary>A chart the chart needs, and where it stands.</summary>
public sealed class HelmDependency
{
    public required string Name { get; init; }
    public required string Range { get; init; }
    public string Repository { get; init; } = "";
    public string? Alias { get; init; }
    public string? Version { get; init; }

    /// <summary>vendored, cached, missing, wrong-version or disabled.</summary>
    public required string State { get; init; }

    /// <summary>The chart that declares it, relative to the rendered one; empty for the chart itself.</summary>
    public string Parent { get; init; } = "";
    public string? Host { get; init; }
    public HelmDependencyProblem? Problem { get; init; }
}

/// <summary>Why a dependency cannot be downloaded, or why its download failed.</summary>
public sealed class HelmDependencyProblem
{
    public required string Kind { get; init; }
    public required string Reason { get; init; }
    public required string Fix { get; init; }
}

/// <summary>What a download would ask one host for.</summary>
public sealed class HelmDownloadHost
{
    public required string Host { get; init; }
    public required IReadOnlyList<string> Charts { get; init; }
}

/// <summary>GET …/helm/dependencies: where a chart's dependencies stand, told without any request.</summary>
public sealed class HelmDependencyReport
{
    public required IReadOnlyList<HelmDependency> Dependencies { get; init; }
    public IReadOnlyList<HelmDownloadHost> Downloads { get; init; } = [];
    public IReadOnlyList<HelmFailure> Failures { get; init; } = [];
}

/// <summary>POST …/helm/download: the chart, its value files and the hosts the user agreed to.</summary>
public sealed class HelmDownloadRequest
{
    public required string Chart { get; init; }
    public required IReadOnlyList<string> Values { get; init; }
    public required IReadOnlyList<string> Hosts { get; init; }
}

/// <summary>What a download did; a dependency that failed says why in the report.</summary>
public sealed class HelmDownloadAnswer
{
    public required HelmDependencyReport Report { get; init; }
    public IReadOnlyList<string> Downloaded { get; init; } = [];
    public IReadOnlyList<string> Contacted { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>GET …/helm/resource: one declared resource with its YAML, a Secret's values hidden.</summary>
public sealed class ResourceText
{
    public required DeployedResource Resource { get; init; }
    public required string Yaml { get; init; }

    /// <summary>The YAML is longer than harness answers.</summary>
    public bool Cut { get; init; }
}

/// <summary>GET …/helm/compare: what differs between two environments of a chart.</summary>
public sealed class DeploymentComparison
{
    public required string From { get; init; }
    public required string To { get; init; }
    public required IReadOnlyList<ResourceChange> Changes { get; init; }

    /// <summary>How many resources are in both and the same.</summary>
    public int Same { get; init; }

    /// <summary>Secrets in both: their keys were compared, their values were not.</summary>
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>A failure, a missing dependency or a limit may explain a difference.</summary>
    public bool Incomplete { get; init; }
}

/// <summary>A resource that is added, removed or changed.</summary>
public sealed class ResourceChange
{
    public required string State { get; init; }
    public required string Kind { get; init; }
    public required string Name { get; init; }
    public required string Group { get; init; }
    public string? FromId { get; init; }
    public string? ToId { get; init; }
    public IReadOnlyList<FieldChange> Fields { get; init; } = [];
    public bool Cut { get; init; }
}

/// <summary>A field that differs; a side that does not have it is null.</summary>
public sealed class FieldChange
{
    public required string Path { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
}
