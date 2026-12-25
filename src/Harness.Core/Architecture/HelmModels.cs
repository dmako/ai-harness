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
