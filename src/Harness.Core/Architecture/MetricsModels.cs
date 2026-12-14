using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>
/// One member as a complexity provider (Roslyn-Backed-MCP's get_complexity_metrics) measured it. Line is where its
/// declaration starts, attributes included; Name is its type and member name (Type.Member, a constructor Type.Type).
/// </summary>
public sealed record MeasuredMember(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("complexity")] int Complexity,
    [property: JsonPropertyName("maintainability")] int Maintainability
);

/// <summary>One C# file's measured members and the hash of the content they were measured from.</summary>
public sealed record MeasuredFile
{
    [JsonPropertyName("hash")]
    public string Hash { get; init; } = "";

    [JsonPropertyName("members")]
    public IReadOnlyList<MeasuredMember> Members { get; init; } = [];
}

/// <summary>
/// A project's exact C# complexity (TASK-0245): each file's members as the provider measured them, kept while the
/// file's content stays the same, so a sync measures only what changed.
/// </summary>
public sealed record ComplexityMeasurement
{
    /// <summary>The provider, its tool and version that measured; another source's values are measured again.</summary>
    [JsonPropertyName("source")]
    public string Source { get; init; } = "";

    [JsonPropertyName("commit")]
    public string Commit { get; init; } = "";

    [JsonPropertyName("measured_at")]
    public string MeasuredAt { get; init; } = "";

    /// <summary>The project's C# files when it was written; files not measured yet are counted from source.</summary>
    [JsonPropertyName("total")]
    public int Total { get; init; }

    /// <summary>Why files are still waiting (no running server holds the workspace, out of time, an error).</summary>
    [JsonPropertyName("waiting"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Waiting { get; init; }

    /// <summary>Whether Waiting is an error (a failed answer) rather than a server that is not running.</summary>
    [JsonPropertyName("failed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Failed { get; init; }

    [JsonPropertyName("files")]
    public IReadOnlyDictionary<string, MeasuredFile> Files { get; init; } = new Dictionary<string, MeasuredFile>();

    public IReadOnlyList<MeasuredMember> AllMembers() => Files.Values.SelectMany(file => file.Members).ToArray();
}

/// <summary>Exact complexity as provider_status and doctor show it.</summary>
public sealed record ComplexityMetricsStatus(string State, string Detail, string? Fix = null, string? Commit = null);
