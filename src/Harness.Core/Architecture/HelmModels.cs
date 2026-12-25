using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>Whose fault a file that did not render is; only <see cref="Chart"/> may be shown as a problem of the chart.</summary>
public static class HelmFailureKinds
{
    /// <summary>Helm refuses it too: <c>required</c>, <c>fail</c>, a missing included template, a wrong argument.</summary>
    public const string Chart = "chart";

    /// <summary>Valid Helm, or possibly valid Helm, that harness's renderer does not support.</summary>
    public const string Unsupported = "unsupported";

    /// <summary>It needs a declared dependency that is not in <c>charts/</c>.</summary>
    public const string Dependency = "dependency";

    /// <summary>Rendering was stopped at one of harness's limits (time, size, recursion).</summary>
    public const string Limit = "limit";

    /// <summary>It failed, and harness cannot tell whether the chart or the renderer is at fault.</summary>
    public const string Unknown = "unknown";
}

/// <summary>Where a declared dependency of a chart stands.</summary>
public static class HelmDependencyStates
{
    /// <summary>In the chart's <c>charts/</c> folder.</summary>
    public const string Vendored = "vendored";

    /// <summary>Not in <c>charts/</c>, but supplied with the request: from the user's cache of downloaded charts.</summary>
    public const string Cached = "cached";

    /// <summary>Declared, needed, and neither in <c>charts/</c> nor supplied.</summary>
    public const string Missing = "missing";

    /// <summary>In <c>charts/</c>, but at a version outside the declared range; Helm renders it all the same.</summary>
    public const string WrongVersion = "wrong-version";

    /// <summary>Switched off by its <c>condition</c> or <c>tags</c> with the values rendered.</summary>
    public const string Disabled = "disabled";
}

/// <summary>Why a dependency is not there or cannot be downloaded. No text holds a credential.</summary>
/// <param name="Kind">
/// As for package sources: <c>tls</c>, <c>unreachable</c>, <c>unauthorized</c> (it asks for a login) or <c>invalid</c>
/// (no Helm repository, or an answer that may not be followed). Besides: <c>repository</c> (harness downloads nothing from
/// such a repository), <c>version</c> (no such chart or version there), <c>digest</c>, <c>size</c>, <c>archive</c> (the
/// packed chart is damaged, unsafe or another one), <c>cache</c> (it could not be written), <c>nested</c> (a dependency's
/// own dependency) and <c>wrong-version</c>.
/// </param>
public sealed record HelmDependencyProblem(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("fix")] string Fix
);

/// <summary>A dependency declared in a <c>Chart.yaml</c>.</summary>
/// <param name="Repository">As declared, but without a login, query or fragment that a URL may carry.</param>
public sealed record HelmDependency(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("range")] string Range,
    [property: JsonPropertyName("repository")] string Repository
)
{
    [JsonPropertyName("alias"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alias { get; init; }

    [JsonPropertyName("condition"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Condition { get; init; }

    [JsonPropertyName("tags")]
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>
    /// The version chosen: the one found, else the one <c>Chart.lock</c> names; null when only a download can tell.
    /// </summary>
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Version { get; init; }

    /// <summary>
    /// One of <see cref="HelmDependencyStates"/>. A chart that was only found is never said to have a disabled one:
    /// that takes the values of a render.
    /// </summary>
    [JsonPropertyName("state")]
    public string State { get; init; } = HelmDependencyStates.Missing;

    /// <summary>
    /// The chart that declares it, relative to the rendered one: empty for the chart itself, <c>charts/name</c> for a
    /// dependency's own dependency.
    /// </summary>
    [JsonPropertyName("parent")]
    public string Parent { get; init; } = "";

    /// <summary>Whether <c>Chart.lock</c> names a version that fits the range, which then is the one to use.</summary>
    [JsonPropertyName("locked")]
    public bool Locked { get; init; }

    /// <summary>The host a download asks, with its port when it is not the usual one; null when it names none.</summary>
    [JsonPropertyName("host"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Host { get; init; }

    /// <summary>Why it is missing for good, or why its download failed; null for one that can be downloaded.</summary>
    [JsonPropertyName("problem"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HelmDependencyProblem? Problem { get; init; }
}

/// <summary>What a download would ask one host for.</summary>
/// <param name="Charts">The names of the dependencies that come from its repositories.</param>
public sealed record HelmDownloadHost(
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("charts")] IReadOnlyList<string> Charts
);

/// <summary>Where a chart's dependencies stand with the chosen value files, told without any request.</summary>
public sealed record HelmDependencyReport(
    [property: JsonPropertyName("chart")] string Chart,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<HelmDependency> Dependencies
)
{
    /// <summary>
    /// The hosts a download would ask, and for what; empty when nothing can be downloaded. An index may send it on to
    /// other hosts (<see cref="HelmDownloadReport.Contacted"/>).
    /// </summary>
    [JsonPropertyName("downloads")]
    public IReadOnlyList<HelmDownloadHost> Downloads { get; init; } = [];

    /// <summary>What of the chart or its value files could not be read.</summary>
    [JsonPropertyName("failures")]
    public IReadOnlyList<HelmFailure> Failures { get; init; } = [];
}

/// <summary>What a requested download did.</summary>
/// <param name="Report">How the dependencies stand now; one that failed says why.</param>
public sealed record HelmDownloadReport([property: JsonPropertyName("report")] HelmDependencyReport Report)
{
    /// <summary>The charts now in the cache that were not before, as <c>name version</c>.</summary>
    [JsonPropertyName("downloaded")]
    public IReadOnlyList<string> Downloaded { get; init; } = [];

    /// <summary>Every host that was asked, those of redirects, archives and tokens included.</summary>
    [JsonPropertyName("contacted")]
    public IReadOnlyList<string> Contacted { get; init; } = [];

    /// <summary>What to know about it, such as a repository that gives no digest to check an archive with.</summary>
    [JsonPropertyName("notes")]
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>A chart of a repository: a folder with a <c>Chart.yaml</c>, relative to the root (empty for the root).</summary>
public sealed record HelmChartInfo(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version
)
{
    [JsonPropertyName("app_version")]
    public string AppVersion { get; init; } = "";

    [JsonPropertyName("description")]
    public string Description { get; init; } = "";

    /// <summary>A <c>type: library</c> chart: it only offers templates to other charts and renders nothing itself.</summary>
    [JsonPropertyName("library")]
    public bool Library { get; init; }

    [JsonPropertyName("dependencies")]
    public IReadOnlyList<HelmDependency> Dependencies { get; init; } = [];

    /// <summary>Why the <c>Chart.yaml</c> could not be read, else null.</summary>
    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}

/// <summary>
/// One rendered YAML document. Its text can hold the values of a Secret: it is printed nowhere (<see cref="ToString"/>
/// leaves it out) and must be stripped before it is cached or answered.
/// </summary>
/// <param name="Template">The file it came from, relative to the chart: <c>templates/app.yaml</c>, or
/// <c>charts/name/templates/app.yaml</c> of a dependency.</param>
/// <param name="Text">The YAML document, without <c>---</c>.</param>
public sealed record HelmManifest(string Template, string Text)
{
    public override string ToString() => $"HelmManifest {{ Template = {Template}, Text = {Text.Length} characters }}";
}

/// <summary>A file of the chart that did not render, or a value file that could not be used.</summary>
/// <param name="File">The template, relative to the chart; a chosen value file, relative to the repository.</param>
/// <param name="Kind">One of <see cref="HelmFailureKinds"/>.</param>
/// <param name="Reason">What went wrong, with the line when known.</param>
public sealed record HelmFailure(
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("reason")] string Reason
);

/// <summary>What a chart renders to: whatever rendered, beside whatever did not.</summary>
public sealed record HelmRenderResult(IReadOnlyList<HelmManifest> Manifests, IReadOnlyList<HelmFailure> Failures)
{
    /// <summary>The dependencies of the chart and of its dependencies, with their state for the values rendered.</summary>
    public IReadOnlyList<HelmDependency> Dependencies { get; init; } = [];

    /// <summary>The template files that rendered, also those that rendered to nothing.</summary>
    public int Rendered { get; init; }

    /// <summary>What was left out, such as a link that leads out of the chart.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>What an environment is made of.</summary>
public static class HelmEnvironmentKinds
{
    /// <summary>The chart's own <c>values.yaml</c> alone.</summary>
    public const string Defaults = "defaults";

    /// <summary>One value file beside the chart: <c>values-dev.yaml</c> or <c>values.dev.yaml</c>.</summary>
    public const string File = "file";

    /// <summary>A folder of value files beside the chart, used together.</summary>
    public const string Folder = "folder";

    /// <summary>A folder that only holds a layer (<c>base.yaml</c>), put over the folder it goes with.</summary>
    public const string Layer = "layer";
}

/// <summary>A set of value files a chart can be rendered with, found in the repository.</summary>
/// <param name="Id">
/// Unique for the chart: <c>default</c>, the file's name (<c>values-dev.yaml</c>) or the folder's with a slash
/// (<c>dev/</c>).
/// </param>
/// <param name="Name">For people: <c>dev</c>. A file and a folder can give the same one.</param>
/// <param name="Kind">One of <see cref="HelmEnvironmentKinds"/>.</param>
public sealed record HelmEnvironment(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind
)
{
    /// <summary>The value files relative to the repository, applied in this order over the chart's <c>values.yaml</c>.</summary>
    [JsonPropertyName("value_files")]
    public IReadOnlyList<string> ValueFiles { get; init; } = [];

    /// <summary>The id of the environment that a layer lies over.</summary>
    [JsonPropertyName("over"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Over { get; init; }
}

/// <summary>A chart and what it can be rendered with; the first environment is always its defaults.</summary>
public sealed record HelmChartView(
    [property: JsonPropertyName("chart")] HelmChartInfo Chart,
    [property: JsonPropertyName("environments")] IReadOnlyList<HelmEnvironment> Environments
);

/// <summary>What a repository deploys: its charts, and beside them Argo CD applications and plain manifests (TASK-0308).</summary>
public sealed record HelmChartList([property: JsonPropertyName("charts")] IReadOnlyList<HelmChartView> Charts)
{
    /// <summary>In the order Argo CD applies them: by sync wave, then by name.</summary>
    [JsonPropertyName("applications")]
    public IReadOnlyList<ArgoApplication> Applications { get; init; } = [];

    [JsonPropertyName("manifests")]
    public IReadOnlyList<ManifestFolder> Manifests { get; init; } = [];
}

/// <summary>
/// What a chart deploys in one environment, an Argo CD application, or the manifests of a folder: the resources and
/// links, without their YAML.
/// </summary>
public sealed record HelmDeployment(
    [property: JsonPropertyName("chart")] string Chart,
    [property: JsonPropertyName("environment")] HelmEnvironment Environment
)
{
    /// <summary>The Argo CD application it is of, by its id; then there is no chart.</summary>
    [JsonPropertyName("application"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Application { get; init; }

    /// <summary>The folder of plain manifests it is of; then there is no chart.</summary>
    [JsonPropertyName("manifests"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Manifests { get; init; }

    /// <summary>The release's name it was rendered with: the chart's name; empty without a chart.</summary>
    [JsonPropertyName("release")]
    public string Release { get; init; } = "";

    /// <summary>The namespace most resources are in; ids leave it out.</summary>
    [JsonPropertyName("namespace")]
    public string Namespace { get; init; } = "";

    [JsonPropertyName("resources")]
    public IReadOnlyList<KubernetesResource> Resources { get; init; } = [];

    [JsonPropertyName("links")]
    public IReadOnlyList<KubernetesLink> Links { get; init; } = [];

    /// <summary>Whether there are more resources or links than harness lists.</summary>
    [JsonPropertyName("cut")]
    public bool Cut { get; init; }

    [JsonPropertyName("dependencies")]
    public IReadOnlyList<HelmDependency> Dependencies { get; init; } = [];

    /// <summary>What a download of the missing ones would ask, as <see cref="HelmDependencyReport.Downloads"/>.</summary>
    [JsonPropertyName("downloads")]
    public IReadOnlyList<HelmDownloadHost> Downloads { get; init; } = [];

    /// <summary>Templates and value files that failed, beside what did render.</summary>
    [JsonPropertyName("failures")]
    public IReadOnlyList<HelmFailure> Failures { get; init; } = [];

    [JsonPropertyName("notes")]
    public IReadOnlyList<string> Notes { get; init; } = [];
}

/// <summary>One declared resource with its YAML; the values of a Secret are hidden.</summary>
public sealed record HelmResourceText(
    [property: JsonPropertyName("resource")] KubernetesResource Resource,
    [property: JsonPropertyName("yaml")] string Yaml
)
{
    /// <summary>Whether the YAML is longer than harness answers; what is there is its beginning.</summary>
    [JsonPropertyName("cut")]
    public bool Cut { get; init; }
}

/// <summary>What differs between two environments of a chart.</summary>
public sealed record HelmComparison(
    [property: JsonPropertyName("chart")] string Chart,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To
)
{
    [JsonPropertyName("changes")]
    public IReadOnlyList<KubernetesChange> Changes { get; init; } = [];

    /// <summary>How many resources are in both and the same.</summary>
    [JsonPropertyName("same")]
    public int Same { get; init; }

    /// <summary>Secrets that are in both: their keys were compared, but not their values, which harness does not keep.</summary>
    [JsonPropertyName("secrets")]
    public IReadOnlyList<string> Secrets { get; init; } = [];

    /// <summary>
    /// Whether something is missing on either side (a failed template, a missing dependency, a limit), so that a
    /// difference may come from that.
    /// </summary>
    [JsonPropertyName("incomplete")]
    public bool Incomplete { get; init; }
}

/// <summary>The findings about what a repository deploys (TASK-0307).</summary>
public static class DeploymentFindings
{
    /// <summary>The tool their source names.</summary>
    public const string Tool = "internal/charts";
}
