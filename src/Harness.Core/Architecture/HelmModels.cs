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
    /// <summary>In the chart's <c>charts/</c> folder, or supplied with the request.</summary>
    public const string Available = "available";

    /// <summary>Declared, needed, and not in <c>charts/</c>.</summary>
    public const string Missing = "missing";

    /// <summary>In <c>charts/</c>, but at a version outside the declared range; Helm renders it all the same.</summary>
    public const string WrongVersion = "wrong-version";

    /// <summary>Switched off by its <c>condition</c> or <c>tags</c> with the values rendered.</summary>
    public const string Disabled = "disabled";
}

/// <summary>A dependency declared in a <c>Chart.yaml</c>.</summary>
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

    /// <summary>The version found in <c>charts/</c>, null when missing.</summary>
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
