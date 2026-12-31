using System.Text.Json.Serialization;

namespace Harness.Ui.Api;

// The architecture area (UiReadService.Evidence, Providers): GET /api/projects/{id}/structure, stack, complexity,
// coupling (from harness ui's own page: it may start providers), packages?packages=…, and POST findings/{action} and
// packages/task.
// Required members are always in the server's answer.

/// <summary>GET …/structure: the repository's projects (or packages, folders) in layers, and its findings.</summary>
public sealed class StructureAnswer
{
    /// <summary>False when no .NET, Go or TypeScript project is found.</summary>
    public required bool Known { get; init; }

    public string? Language { get; init; }

    /// <summary>
    /// Whether there is C# code whose side effects are measured, whatever the main language; null from a server that
    /// does not say.
    /// </summary>
    public bool? HasCsharp { get; init; }

    /// <summary>
    /// What the repository deploys that can be drawn: helm (it has a chart), kubernetes (only applications of Argo CD or
    /// plain manifests), or empty for nothing; null from a server that does not say.
    /// </summary>
    public string? Deployment { get; init; }

    /// <summary>Whether there is code beside what is deployed; null from a server that does not say.</summary>
    public bool? HasCode { get; init; }

    /// <summary>What a C# tool loads (.NET).</summary>
    public string? Input { get; init; }

    /// <summary>The workspaces the project is in.</summary>
    public int Workspaces { get; init; }

    public RepositoryArchitecture? Architecture { get; init; }

    /// <summary>A package's users among the workspace's members, by package name.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<PackageUser>> PackageUsers { get; init; } =
        new Dictionary<string, IReadOnlyList<PackageUser>>();

    /// <summary>The findings with their history and marks (after a sync); else the architecture's smells.</summary>
    public IReadOnlyList<Finding>? Findings { get; init; }

    public FindingSnapshot? Snapshot { get; init; }

    /// <summary>
    /// The update task each package is linked to (Architecture › Packages), by package id: a NuGet package's name, an
    /// npm package's npm:name, a pub package's pub:name.
    /// </summary>
    public IReadOnlyDictionary<string, FindingMark> PackageTasks { get; init; } = new Dictionary<string, FindingMark>();

    /// <summary>
    /// Every manifest's direct packages (.csproj NuGet, package.json npm, pubspec.yaml pub), whichever language this
    /// is.
    /// </summary>
    public PackageInventory? Inventory { get; init; }
}

/// <summary>The repository's package manifests, each with its ecosystem and direct packages.</summary>
public sealed class PackageInventory
{
    public IReadOnlyList<PackageManifest> Manifests { get; init; } = [];
}

/// <summary>A .csproj, package.json or pubspec.yaml: its ecosystem (nuget, npm, pub), the lock file its versions came from, its notes.</summary>
public sealed class PackageManifest
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Ecosystem { get; init; }
    public IReadOnlyList<InventoryPackage> Packages { get; init; } = [];
    public string? Lock { get; init; }
    public IReadOnlyList<string>? Notes { get; init; }
}

/// <summary>A direct package: what the manifest declares and the version in use, when one is known.</summary>
public sealed class InventoryPackage
{
    public required string Name { get; init; }
    public string Declared { get; init; } = "";
    public string? Version { get; init; }

    /// <summary>registry, workspace, file, git, url, sdk, path or hosted (another package server).</summary>
    public string Source { get; init; } = "registry";

    /// <summary>The server of a hosted package.</summary>
    public string? Registry { get; init; }

    public string? Alias { get; init; }
    public string? Section { get; init; }
    public bool Unresolved { get; init; }
}

public sealed class RepositoryArchitecture
{
    /// <summary>dotnet, go or typescript.</summary>
    public required string Language { get; init; }

    /// <summary>project, package or folder.</summary>
    public string Noun { get; init; } = "project";

    public IReadOnlyList<Solution> Solutions { get; init; } = [];
    public required IReadOnlyList<ArchProject> Projects { get; init; }
    public IReadOnlyList<Finding> Smells { get; init; } = [];

    /// <summary>How many layers: layer 0 references no other unit here.</summary>
    public int Layers { get; init; }
}

public sealed class Solution
{
    public required string Path { get; init; }
    public IReadOnlyList<string> Projects { get; init; } = [];
}

/// <summary>A unit of the repository: its layer, what it references and what references it, its packages.</summary>
public sealed class ArchProject
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public int Layer { get; init; }

    /// <summary>library, entry or test.</summary>
    public string? Kind { get; init; }

    /// <summary>model, data, logic, api, test, base, hooks, ui, feature, page: read from the name.</summary>
    public string? Role { get; init; }

    /// <summary>The package it publishes.</summary>
    public string? Package { get; init; }

    public IReadOnlyList<string> References { get; init; } = [];
    public IReadOnlyList<string> ReferencedBy { get; init; } = [];

    /// <summary>Built first but not referenced as code (ReferenceOutputAssembly=false).</summary>
    public IReadOnlyList<string> BuildOrder { get; init; } = [];

    public IReadOnlyList<string> BuildOrderBy { get; init; } = [];
    public IReadOnlyList<PackageReference> Packages { get; init; } = [];
    public IReadOnlyList<string> Solutions { get; init; } = [];
}

public sealed class PackageReference
{
    public required string Name { get; init; }
    public string? Version { get; init; }
    public bool Unresolved { get; init; }
}

public sealed class PackageUser
{
    public required string MemberId { get; init; }
    public required string Member { get; init; }
    public required string Project { get; init; }
}

/// <summary>
/// A finding: what it is, how severe, why, what could help, the places that show it, who found it, and its history
/// (new, changed, gone) and mark (by design, task, back for review).
/// </summary>
public sealed class Finding
{
    public required string Kind { get; init; }

    /// <summary>problem, warn or info.</summary>
    public required string Level { get; init; }

    public required string Title { get; init; }
    public string? Why { get; init; }
    public string? Fix { get; init; }
    public string? Project { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public string? Key { get; init; }
    public FindingSource? Source { get; init; }

    /// <summary>fact or heuristic.</summary>
    public string? Basis { get; init; }

    public double? Confidence { get; init; }

    /// <summary>new, changed, same or gone since the last change of the findings.</summary>
    public string? Status { get; init; }

    public FindingMark? Mark { get; init; }

    /// <summary>The recorded rule a boundary finding breaks, or the knowledge a stale finding names.</summary>
    public FindingRule? Rule { get; init; }
}

public sealed class FindingSource
{
    public string? Provider { get; init; }
    public string? Tool { get; init; }
}

public sealed class FindingMark
{
    /// <summary>by_design, task or review.</summary>
    public required string State { get; init; }

    public string? Reason { get; init; }
    public string? TaskId { get; init; }
    public string? TaskProject { get; init; }
    public string? ReviewReason { get; init; }
    public string? ProposedBy { get; init; }
}

public sealed class FindingRule
{
    public string? Line { get; init; }
    public string? Type { get; init; }
    public string? Scope { get; init; }
    public string? Memory { get; init; }
}

/// <summary>What changed in the findings at the last sync.</summary>
public sealed class FindingSnapshot
{
    public string? TakenAt { get; init; }
    public int Added { get; init; }
    public int Changed { get; init; }
    public int Gone { get; init; }
}

/// <summary>POST findings/{mark|task|unmark}: the finding's key, and the reason (mark) or member (task).</summary>
public sealed class FindingAction
{
    public required string Key { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Project { get; init; }
}

/// <summary>GET …/stack: what the project is built on, and the workspace packages it uses.</summary>
public sealed class StackAnswer
{
    public ProjectStack? Stack { get; init; }
    public IReadOnlyList<StackUse> Uses { get; init; } = [];
}

public sealed class ProjectStack
{
    public required string Language { get; init; }
    public StackPart? Runtime { get; init; }
    public IReadOnlyList<StackPart> Frameworks { get; init; } = [];
    public string? Badge { get; init; }

    [JsonIgnore]
    public string Mark => LanguageMark(Language);

    public static string LanguageMark(string? language) =>
        language switch
        {
            "C#" => "C#",
            "TypeScript" => "TS",
            "JavaScript" => "JS",
            "Dart" => "D",
            "Go" => "Go",
            { Length: > 2 } name => name[..2],
            null => "",
            _ => language,
        };
}

public sealed class StackPart
{
    public required string Name { get; init; }
    public string? Version { get; init; }

    /// <summary>Where it is declared.</summary>
    public string? At { get; init; }
}

/// <summary>A workspace member's package this project uses: the versions used and the one declared there.</summary>
public sealed class StackUse
{
    public required string Package { get; init; }
    public required string MemberId { get; init; }
    public required string Member { get; init; }
    public IReadOnlyList<string> Versions { get; init; } = [];
    public string? Declared { get; init; }
}

/// <summary>GET …/complexity: every function by cyclomatic complexity, per language reported.</summary>
public sealed class ComplexityAnswer
{
    public required IReadOnlyList<LanguageComplexity> Languages { get; init; }
    public int BinWidth { get; init; } = 5;
}

public sealed class LanguageComplexity
{
    public required string Language { get; init; }
    public required ComplexityThresholds Thresholds { get; init; }
    public int Functions { get; init; }
    public int Max { get; init; }
    public required IReadOnlyList<ComplexityBin> Bins { get; init; }

    /// <summary>The page of functions asked for, most complex first (the first five unless asked otherwise).</summary>
    public IReadOnlyList<ComplexFunction> Top { get; init; } = [];

    /// <summary>Whether more functions follow the page.</summary>
    public bool More { get; init; }

    /// <summary>Each file's most complex function.</summary>
    public IReadOnlyDictionary<string, int> Files { get; init; } = new Dictionary<string, int>();
}

public sealed class ComplexityThresholds
{
    public int Note { get; init; } = 11;
    public int Warn { get; init; } = 21;
    public int Problem { get; init; } = 51;
}

public sealed class ComplexityBin
{
    public required int From { get; init; }
    public required int To { get; init; }
    public required int Count { get; init; }
}

public sealed class ComplexFunction
{
    public required string Name { get; init; }
    public required string Path { get; init; }
    public int Line { get; init; }
    public required int Complexity { get; init; }

    /// <summary>Its complexity finding (past the note threshold), with its mark: the task it is linked to.</summary>
    public Finding? Finding { get; init; }
}

/// <summary>The provider to switch on (POST /api/tools/{tool}/enabled) and the global configuration it changes.</summary>
public sealed class SideEffectsEnable
{
    public required string Tool { get; init; }
    public required string Config { get; init; }
}

/// <summary>POST …/measuring: start asks what waits in the background, stop ends that for the project.</summary>
public sealed class MeasuringRequest
{
    public required string Action { get; init; }
}

/// <summary>
/// GET …/side-effects: the C# members that change state (roslyn-backed-mcp's find_type_mutations), a page of them,
/// highest level first; State and Reason say why none or only some are there.
/// </summary>
public sealed class SideEffectsAnswer
{
    /// <summary>ready, measuring, partial, waiting, failed, unavailable or off.</summary>
    public required string State { get; init; }

    /// <summary>Why the members are missing or incomplete; null when all are there.</summary>
    public string? Reason { get; init; }

    /// <summary>What gets them after a failure, if anything.</summary>
    public string? Fix { get; init; }

    /// <summary>Whether what is missing can be asked for now (POST …/measuring).</summary>
    public bool Askable { get; init; }

    /// <summary>The provider switch that would get them; null when there is none that would work.</summary>
    public SideEffectsEnable? Enable { get; init; }

    public string Source { get; init; } = "";
    public string MeasuredAt { get; init; } = "";
    public string Commit { get; init; } = "";

    /// <summary>The C# files asked about, of the total with a type to ask.</summary>
    public int Files { get; init; }

    public int Total { get; init; }
    public int Types { get; init; }

    /// <summary>Types with more mutating members than one answer lists.</summary>
    public int Cut { get; init; }

    /// <summary>Every mutation scope with its member count and configured level.</summary>
    public IReadOnlyList<MutationScopeCount> Scopes { get; init; } = [];

    /// <summary>
    /// How many of all members show their last answer until they are asked again; 0 from a server that does not say.
    /// </summary>
    public int Updating { get; init; }

    /// <summary>How many members there are (with the scope asked for, if any).</summary>
    public int Members { get; init; }

    public IReadOnlyList<MutatingMemberRow> Rows { get; init; } = [];

    /// <summary>Whether more members follow the page.</summary>
    public bool More { get; init; }
}

public sealed class MutationScopeCount
{
    public required string Scope { get; init; }
    public int Members { get; init; }

    /// <summary>off, info, warn or problem.</summary>
    public required string Level { get; init; }
}

public sealed class MutatingMemberRow
{
    /// <summary>The type's full name.</summary>
    public required string Type { get; init; }

    public required string Name { get; init; }
    public string Kind { get; init; } = "";
    public required string Path { get; init; }
    public int Line { get; init; }
    public IReadOnlyList<string> Scopes { get; init; } = [];

    /// <summary>Places outside the type calling it, of them after construction.</summary>
    public int Callers { get; init; }

    public int Later { get; init; }

    /// <summary>Whether this is its last answer, to be asked again as its code or a possible caller changed.</summary>
    public bool Updating { get; init; }

    /// <summary>Its finding's level; null when its scopes are off.</summary>
    public string? Level { get; init; }
}

/// <summary>GET …/coupling: the files changed most over 180 days, what changes with them, and partners left out.</summary>
public sealed class CouplingAnswer
{
    public IReadOnlyList<Hotspot> Hotspots { get; init; } = [];
    public int Commits { get; init; }
    public int WindowDays { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = [];

    /// <summary>The uncommitted change's files; null without one.</summary>
    public IReadOnlyList<string>? Changed { get; init; }

    public IReadOnlyList<MissingPartner> Missing { get; init; } = [];
}

public sealed class Hotspot
{
    public required string Path { get; init; }
    public required int Commits { get; init; }
    public IReadOnlyList<Partner> Partners { get; init; } = [];
}

/// <summary>A file that changes with another: how often together, and the share of the other's commits.</summary>
public sealed class Partner
{
    public required string Path { get; init; }
    public int Together { get; init; }
    public double Share { get; init; }
    public string? Provider { get; init; }
    public string? Tool { get; init; }
}

public sealed class MissingPartner
{
    public required string Changed { get; init; }
    public required Partner Partner { get; init; }
}

/// <summary>
/// GET …/packages?packages=name@version,…,npm:name@version,pub:name@version: newer stable versions, deprecations and known
/// vulnerabilities, keyed by lower-case name@version (NuGet) and npm:name@version, pub:name@version.
/// </summary>
public sealed class PackageMarks
{
    public IReadOnlyDictionary<string, PackageMark> Packages { get; init; } = new Dictionary<string, PackageMark>();

    /// <summary>
    /// The sources that could not be read, and the packages package source mapping gives no source: they have no marks.
    /// </summary>
    public IReadOnlyList<PackageSourceFailure> Problems { get; init; } = [];
    public IReadOnlyList<string> Notes { get; init; } = [];

    /// <summary>When the oldest answer behind the marks was given; null when no source has answered.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Whether Check now can be offered: lookups are on, and the server (not an older one) knows it.</summary>
    public bool CanCheck { get; init; }

    /// <summary>Why Check now did not get every answer; null when it did, and for the sources in the problems.</summary>
    public string? CheckError { get; init; }
}

/// <summary>
/// A package source that could not be read, or packages left without one, with the reason and the fix in harness
/// doctor's words.
/// </summary>
public sealed record PackageSourceFailure
{
    /// <summary>Its name and URL: feed (https://…), https://… (registry); for mapping, how many packages.</summary>
    public required string Source { get; init; }

    /// <summary>tls, unreachable, unauthorized, invalid or mapping.</summary>
    public required string Kind { get; init; }
    public required string Reason { get; init; }
    public required string Fix { get; init; }

    public string Title => Kind is "mapping" ? Source : $"{Source} could not be read";
}

public sealed class PackageMark
{
    public string? Version { get; init; }

    /// <summary>A newer stable version, when there is one.</summary>
    public string? Latest { get; init; }

    /// <summary>
    /// Why the version in use is deprecated, when its registry says so (npm), or that the package is discontinued and
    /// what replaces it (pub).
    /// </summary>
    public string? Deprecated { get; init; }

    /// <summary>The version in use was retracted by its publisher (pub).</summary>
    public bool Retracted { get; init; }

    public IReadOnlyList<Vulnerability> Vulnerabilities { get; init; } = [];
}

public sealed class Vulnerability
{
    public required string Severity { get; init; }

    [JsonPropertyName("url")]
    public string? Advisory { get; init; }

    public string? Versions { get; init; }
    public string? Fixed { get; init; }
}

/// <summary>
/// POST packages/task: the packages to update in one task (those outdated or vulnerable among them), by id: a NuGet
/// package's name, an npm package's npm:name.
/// </summary>
public sealed class PackageTaskRequest
{
    public required IReadOnlyList<string> Packages { get; init; }
}

/// <summary>The task made, and the packages it updates.</summary>
public sealed class PackageTaskAnswer
{
    public required string Task { get; init; }
    public IReadOnlyList<string> Packages { get; init; } = [];
}
