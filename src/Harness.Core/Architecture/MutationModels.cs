using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>
/// Where a mutating member writes, as Roslyn-Backed-MCP's find_type_mutations names it (its MutationScopes): the
/// type's own state (a field or a collection it holds) or the world outside the process (files, the network, other
/// processes, a database). A member writing in several ways has every scope that applies.
/// </summary>
public static class MutationScopes
{
    public const string Field = "FieldWrite";
    public const string Collection = "CollectionWrite";
    public const string IO = "IO";
    public const string Network = "Network";
    public const string Process = "Process";
    public const string Database = "Database";

    /// <summary>Every scope, the type's own state first, then the outside world.</summary>
    public static IReadOnlyList<string> All { get; } = [Field, Collection, IO, Network, Process, Database];

    /// <summary>Whether the scope reaches outside the process (not the type's own state).</summary>
    public static bool External(string scope) => scope is IO or Network or Process or Database;
}

/// <summary>A C# type to ask about: its file, and the line and column of its name (1-based), as declared there.</summary>
public sealed record MutationTarget(string Path, int Line, int Column, string Name);

/// <summary>
/// One member that changes state, as the mutation provider (Roslyn-Backed-MCP's find_type_mutations) reported it: the
/// type (its full name) and member, the member's kind (Method, Property), where it is declared, its mutation scopes,
/// and how many places outside the type call it (<see cref="Callers"/>), of them after construction
/// (<see cref="Later"/>).
/// </summary>
public sealed record MutatingMember(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("line")] int Line,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("scopes")] IReadOnlyList<string> Scopes,
    [property: JsonPropertyName("callers")] int Callers,
    [property: JsonPropertyName("later")] int Later
)
{
    /// <summary>The type's short name and the member: Type.Member.</summary>
    [JsonIgnore]
    public string Qualified => Type[(Type.LastIndexOf('.', StringComparison.Ordinal) + 1)..] + "." + Name;

    /// <summary>Whether it writes outside the process (files, network, processes, a database).</summary>
    [JsonIgnore]
    public bool External => Scopes.Any(MutationScopes.External);
}

/// <summary>What the provider answered for one type: its mutating members, and whether the answer was cut.</summary>
public sealed record TypeMutations(string Path, string Type, IReadOnlyList<MutatingMember> Members, bool Cut);

/// <summary>One C# file's mutating members, the types asked and the hash of the content they were read from.</summary>
public sealed record MutationFile
{
    [JsonPropertyName("hash")]
    public string Hash { get; init; } = "";

    /// <summary>How many types of the file were asked.</summary>
    [JsonPropertyName("types")]
    public int Types { get; init; }

    /// <summary>How many of them had more mutating members than one answer holds.</summary>
    [JsonPropertyName("cut"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Cut { get; init; }

    [JsonPropertyName("members")]
    public IReadOnlyList<MutatingMember> Members { get; init; } = [];
}

/// <summary>
/// A project's potential side effects (TASK-0283): each C# file's mutating members as the provider reported them,
/// kept while the file's content stays the same, so a sync asks only about the types of files that changed. External
/// callers in other files are counted as of when the file was asked.
/// </summary>
public sealed record MutationMeasurement
{
    /// <summary>The provider, its tool and version that answered; another source's answers are asked again.</summary>
    [JsonPropertyName("source")]
    public string Source { get; init; } = "";

    [JsonPropertyName("commit")]
    public string Commit { get; init; } = "";

    [JsonPropertyName("measured_at")]
    public string MeasuredAt { get; init; } = "";

    /// <summary>The project's C# files with a type to ask about when it was written.</summary>
    [JsonPropertyName("total")]
    public int Total { get; init; }

    /// <summary>Why files are still waiting (no running server holds the workspace, out of time, an error).</summary>
    [JsonPropertyName("waiting"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Waiting { get; init; }

    /// <summary>Whether Waiting is an error (a failed answer, a missing tool) rather than a server not running.</summary>
    [JsonPropertyName("failed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Failed { get; init; }

    [JsonPropertyName("files")]
    public IReadOnlyDictionary<string, MutationFile> Files { get; init; } = new Dictionary<string, MutationFile>();

    /// <summary>Every member once: a partial type asked from each of its files answers the same members.</summary>
    public IReadOnlyList<MutatingMember> AllMembers() =>
        Files
            .Values.SelectMany(file => file.Members)
            .DistinctBy(member => (member.Path, member.Line, member.Type, member.Name))
            .ToArray();
}
