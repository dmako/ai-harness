using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>What a source of an Argo CD application is, seen from the repository the application is in.</summary>
public static class ArgoSourceKinds
{
    /// <summary>A folder of this repository.</summary>
    public const string Local = "local";

    /// <summary>A chart of a chart repository or an OCI registry.</summary>
    public const string Chart = "chart";

    /// <summary>It only lends its files as value files to the other sources (<c>ref</c>).</summary>
    public const string Values = "values";

    /// <summary>Anything else: another Git repository, an artifact, a source that is generated.</summary>
    public const string External = "external";
}

/// <summary>What a folder that an application deploys holds, as Argo CD decides it.</summary>
public static class ArgoFolderKinds
{
    public const string Chart = "chart";
    public const string Kustomize = "kustomize";
    public const string Manifests = "manifests";
}

/// <summary>One source of an application. No text of it has a login or a value.</summary>
/// <param name="Kind">One of <see cref="ArgoSourceKinds"/>.</param>
/// <param name="Repository">The <c>repoURL</c> without a user, password, query and fragment.</param>
public sealed record ArgoSource(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("repository")] string Repository
)
{
    [JsonPropertyName("chart"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Chart { get; init; }

    /// <summary>The <c>targetRevision</c>: a version or range of a chart, else a branch, tag or commit.</summary>
    [JsonPropertyName("revision")]
    public string Revision { get; init; } = "";

    /// <summary>The folder: as this repository has it for a local one, else as written.</summary>
    [JsonPropertyName("path"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    /// <summary>For a local one: one of <see cref="ArgoFolderKinds"/>.</summary>
    [JsonPropertyName("holds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Holds { get; init; }

    /// <summary>
    /// The <c>repoURL</c> names another address than this repository has, and the source counts as local because its
    /// path is here.
    /// </summary>
    [JsonPropertyName("assumed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Assumed { get; init; }

    [JsonPropertyName("ref"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ref { get; init; }

    [JsonPropertyName("value_files")]
    public IReadOnlyList<string> ValueFiles { get; init; } = [];

    /// <summary>Whether it has values of its own (<c>valuesObject</c>, <c>values</c> or <c>parameters</c>).</summary>
    [JsonPropertyName("inline"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Inline { get; init; }

    /// <summary>What harness does not do with it, or why it is not local.</summary>
    [JsonPropertyName("note"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
}

/// <summary>An <c>Application</c> or <c>ApplicationSet</c> of Argo CD that a file of the repository declares.</summary>
/// <param name="Id">Its name; with its file before it when another one has the same name.</param>
/// <param name="Kind"><c>Application</c> or <c>ApplicationSet</c>.</param>
/// <param name="File">Relative to the repository.</param>
public sealed record ArgoApplication(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("file")] string File
)
{
    [JsonPropertyName("project")]
    public string Project { get; init; } = "";

    /// <summary>Its sync wave; 0 without one, as in Argo CD.</summary>
    [JsonPropertyName("wave")]
    public int Wave { get; init; }

    /// <summary>The cluster it deploys to, by name or address; empty when it names none.</summary>
    [JsonPropertyName("cluster")]
    public string Cluster { get; init; } = "";

    /// <summary>The namespace it deploys into; empty when each resource names its own.</summary>
    [JsonPropertyName("namespace")]
    public string Namespace { get; init; } = "";

    /// <summary>Whether Argo CD applies a change by itself.</summary>
    [JsonPropertyName("automated")]
    public bool Automated { get; init; }

    [JsonPropertyName("prune")]
    public bool Prune { get; init; }

    [JsonPropertyName("self_heal")]
    public bool SelfHeal { get; init; }

    [JsonPropertyName("sources")]
    public IReadOnlyList<ArgoSource> Sources { get; init; } = [];

    /// <summary>The kinds of generators of an ApplicationSet, which harness lists but does not expand.</summary>
    [JsonPropertyName("generators")]
    public IReadOnlyList<string> Generators { get; init; } = [];

    /// <summary>The applications of this repository that one of its sources declares (an app of apps).</summary>
    [JsonPropertyName("deploys")]
    public IReadOnlyList<string> Deploys { get; init; } = [];
}

/// <summary>A folder with Kubernetes manifests that belong to no chart.</summary>
/// <param name="Path">Relative to the repository; empty for the root.</param>
/// <param name="Resources">How many documents it has.</param>
public sealed record ManifestFolder(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("files")] int Files,
    [property: JsonPropertyName("resources")] int Resources
);

/// <summary>A source of an application that is a chart of a project harness knows on this machine.</summary>
/// <param name="Application">The application's id.</param>
/// <param name="Source">The source's place in <see cref="ArgoApplication.Sources"/>.</param>
/// <param name="Project">The project's id.</param>
/// <param name="Name">The project's name.</param>
/// <param name="Chart">The chart's folder in that project; empty for its root.</param>
public sealed record ArgoProjectLink(
    [property: JsonPropertyName("application")] string Application,
    [property: JsonPropertyName("source")] int Source,
    [property: JsonPropertyName("project")] string Project,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("chart")] string Chart
);

/// <summary>The links from a repository's applications to registered projects.</summary>
public sealed record ArgoProjectLinks([property: JsonPropertyName("links")] IReadOnlyList<ArgoProjectLink> Links);
