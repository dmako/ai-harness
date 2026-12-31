using System.Text.Json.Serialization;

namespace Harness.Ui.Api;

// The machine area (UiReadService.Machine, Scm, Writes): GET /api/machine, /api/board-defaults, /api/scm,
// /api/shared-servers[?project=…], /api/search?q=…, /api/docs/{slug}, and the writes on board defaults, telemetry,
// SCM connections and shared provider servers. Required members are always in the server's answer.

/// <summary>GET /api/machine: this installation, where its state lives, and the telemetry opt-in.</summary>
public sealed class MachineInfo
{
    public required BuildInfo Build { get; init; }
    public required MachinePaths Paths { get; init; }
    public required TelemetryState Telemetry { get; init; }
}

public sealed class BuildInfo
{
    public required string Version { get; init; }
    public string? Commit { get; init; }
    public string? Date { get; init; }
    public string? Runtime { get; init; }
    public string? Platform { get; init; }
}

public sealed class MachinePaths
{
    public required string Global { get; init; }
    public string? Registry { get; init; }
    public string? Workspaces { get; init; }
    public string? Knowledge { get; init; }
}

/// <summary>The developer telemetry opt-in: on or off, where to, and when it last sent (its token never comes back).</summary>
public sealed class TelemetryState
{
    public required bool Enabled { get; init; }
    public string? Endpoint { get; init; }
    public string? LastSent { get; init; }
}

/// <summary>POST /api/telemetry: on with the collector's endpoint (and token), or off.</summary>
public sealed class TelemetryChange
{
    public required bool Enabled { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Endpoint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Token { get; init; }
}

public sealed class TelemetryAnswer
{
    public required TelemetryState Telemetry { get; init; }
}

/// <summary>
/// GET /api/update: this version and the newest GitHub release (null while unknown: offline, or [update] check =
/// false), whether it is newer, and whether this harness ui can install it.
/// </summary>
public sealed class UpdateInfo
{
    public required string Current { get; init; }
    public string? Latest { get; init; }
    public bool? Newer { get; init; }
    public Uri? Url { get; init; }
    public string? Notes { get; init; }
    public string? Published { get; init; }
    public string? CheckedAt { get; init; }
    public bool Prerelease { get; init; }
    public bool Check { get; init; } = true;
    public string? Error { get; init; }
    public bool CanApply { get; init; }

    /// <summary>Why Update is not offered although a newer release exists.</summary>
    public string? ApplyNote { get; init; }
}

/// <summary>POST /api/update/apply: the version installed and what to tell the user (restart).</summary>
public sealed class UpdateApplied
{
    public required string Version { get; init; }
    public string? Message { get; init; }
    public bool Restart { get; init; }
    public IReadOnlyList<string> Replaced { get; init; } = [];
}

/// <summary>GET and POST /api/board-defaults: how a project's Board starts until it is set there.</summary>
public sealed class BoardDefaultsAnswer
{
    public required BoardDefaults Defaults { get; init; }
}

public sealed class BoardDefaults
{
    public required string Sort { get; init; }
    public required int HideDoneDays { get; init; }
}

/// <summary>POST /api/board-defaults: what changes.</summary>
public sealed class BoardDefaultsChange
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sort { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? HideDoneDays { get; init; }
}

/// <summary>GET /api/scm: this machine's SCM connections (scm.toml), tokens only masked.</summary>
public sealed class ScmList
{
    public string? File { get; init; }
    public IReadOnlyList<string> Types { get; init; } = [];
    public required IReadOnlyList<ScmEntry> Scm { get; init; }
}

public sealed class ScmEntry
{
    public required string Name { get; init; }

    /// <summary>gitlab, forgejo or github.</summary>
    public required string Type { get; init; }

    /// <summary>The server's base address as typed (it may be one the server refuses).</summary>
    [JsonPropertyName("url")]
    public required string Address { get; init; }

    public IReadOnlyList<string> Aliases { get; init; } = [];

    /// <summary>stored or env.</summary>
    public string? TokenSource { get; init; }

    public string? TokenEnv { get; init; }

    /// <summary>The token masked (****abcd), never in full.</summary>
    public string? Token { get; init; }

    public bool TokenAvailable { get; init; }
    public bool? TokenEncrypted { get; init; }
    public string? TokenError { get; init; }

    /// <summary>When the token expires, as stored by the last test that could tell.</summary>
    public ScmExpiry? Expiry { get; init; }

    public ScmTest? LastTest { get; init; }

    /// <summary>The expiry date (2027-12-30) Renew starts with; null when the token cannot be renewed here.</summary>
    public string? RenewUntil { get; init; }
}

/// <summary>A connection test: connected (version, user), or the failure's kind, message and what to do.</summary>
public sealed class ScmTest
{
    public required bool Ok { get; init; }
    public string? Version { get; init; }
    public string? User { get; init; }
    public string? Failure { get; init; }
    public string? Message { get; init; }
    public string? Hint { get; init; }
    public string? At { get; init; }

    /// <summary>What the token's scopes allow; null when the test does not look at them (GitHub).</summary>
    public ScmAccess? Access { get; init; }

    /// <summary>What the test cannot see: the user's role in a project.</summary>
    public string? Note { get; init; }

    public ScmExpiry? Expiry { get; init; }
}

/// <summary>What a token's scopes allow: read and write are yes, no or not_verified.</summary>
public sealed class ScmAccess
{
    /// <summary>none, read_only or read_write; null when not verified.</summary>
    public string? Level { get; init; }

    public string? Read { get; init; }
    public string? Write { get; init; }
    public IReadOnlyList<string> MissingRead { get; init; } = [];
    public IReadOnlyList<string> MissingWrite { get; init; } = [];
    public string? Summary { get; init; }
}

/// <summary>A token's expiry: its state (expires, expired, never or unknown), date and days left.</summary>
public sealed class ScmExpiry
{
    public required string State { get; init; }
    public string? Date { get; init; }
    public int? DaysLeft { get; init; }

    /// <summary>It has expired or does so within 14 days.</summary>
    public bool Warn { get; init; }

    /// <summary>"expires 2027-03-01 (61 days left)", "no expiry date", …</summary>
    public string? Text { get; init; }

    [JsonIgnore]
    public bool Known => State is not "unknown";
}

public sealed class ScmTestAnswer
{
    public required ScmTest Test { get; init; }
}

/// <summary>POST /api/scm (add) or /api/scm/{name}/edit (an empty token keeps the stored one), or /api/scm/test.</summary>
public sealed class ScmForm
{
    public required string Name { get; init; }
    public required string Type { get; init; }

    [JsonPropertyName("url")]
    public required string Address { get; init; }

    public string Token { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Aliases { get; init; }
}

/// <summary>POST /api/scm/{name}/renew: the new token's expiry date (2027-12-30).</summary>
public sealed class ScmRenew
{
    public required string ExpiresAt { get; init; }
}

/// <summary>How a renewal ended.</summary>
public sealed class ScmRenewal
{
    /// <summary>renewed, refused (nothing changed) or token_lost (the connection needs a new token).</summary>
    public required string State { get; init; }

    public required string Message { get; init; }

    /// <summary>The server's token page, when the user has to create a new token instead.</summary>
    public Uri? Page { get; init; }
}

/// <summary>
/// GET /api/scm/new-token: how to create a token on a server, per level; none for a type without a link (GitHub).
/// </summary>
public sealed class ScmNewTokens
{
    public required IReadOnlyList<ScmNewToken> Levels { get; init; }
}

public sealed class ScmNewToken
{
    /// <summary>read_only or read_write.</summary>
    public required string Level { get; init; }

    /// <summary>The server's token form, filled in.</summary>
    public required Uri Link { get; init; }

    /// <summary>The server's token page, for a server that does not fill the form in.</summary>
    public required Uri Page { get; init; }

    public required IReadOnlyList<string> Scopes { get; init; }
    public string? Note { get; init; }
}

/// <summary>GET /api/shared-servers: the shared provider servers (shared = true), the machine's or a project's.</summary>
public sealed class SharedServers
{
    public required IReadOnlyList<SharedServer> Servers { get; init; }
}

public sealed class SharedServer
{
    /// <summary>Its key, which the broker's files and pipe are named by.</summary>
    public required string Id { get; init; }
    public required string Root { get; init; }

    /// <summary>The provider it serves (roslyn-backed-mcp).</summary>
    public required string Provider { get; init; }
    public string? State { get; init; }
    public bool Ready { get; init; }

    /// <summary>"ready, 2 sessions, 1.2 GB": the state first, then what it says.</summary>
    public string? Summary { get; init; }

    public string? ProjectId { get; init; }
    public string? ProjectName { get; init; }

    /// <summary>The workspace the server holds for its repository (TASK-0244); null for a server without one.</summary>
    public ServerWorkspace? Workspace { get; init; }

    /// <summary>
    /// No server runs for this shared provider (State stopped, or failed to start): Start starts it (TASK-0264). A
    /// row in State starting is one being started.
    /// </summary>
    public bool Startable { get; init; }
}

/// <summary>A shared server's workspace: not loaded, loading, reloading, ready, stale, failed or the server's verdict.</summary>
public sealed class ServerWorkspace
{
    public required string State { get; init; }

    /// <summary>ok, or warn when C# answers cannot be trusted yet.</summary>
    public string Level { get; init; } = "ok";
    public string Detail { get; init; } = "";
}

/// <summary>POST /api/shared-servers/{restart|stop}: one server by its key, or a project's servers.</summary>
public sealed class SharedServerAction
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Project { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Server { get; init; }

    /// <summary>The shared provider Start starts for <see cref="Project"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Provider { get; init; }
}

/// <summary>GET /api/search?q=…: projects, workspaces, memories, tasks and blueprints, up to per_kind each.</summary>
public sealed class SearchAnswer
{
    public required string Query { get; init; }
    public required IReadOnlyList<SearchHit> Hits { get; init; }
    public required int PerKind { get; init; }
}

public sealed class SearchHit
{
    /// <summary>project, workspace, memory, task or blueprint.</summary>
    public required string Kind { get; init; }

    public required string Title { get; init; }

    /// <summary>A project's folder, a memory's type, a task's state…</summary>
    public string? Detail { get; init; }

    public string? ProjectId { get; init; }
    public string? Project { get; init; }
    public string? Workspace { get; init; }
    public string? Ref { get; init; }
}

/// <summary>GET /api/docs/{slug}: one section of the guide or reference, as Markdown.</summary>
public sealed class DocText
{
    public required string Doc { get; init; }
    public required string Slug { get; init; }
    public required string Title { get; init; }
    public required string Body { get; init; }
}

/// <summary>GET /api/tools: the agent clients and provider tools on this machine, and whether harness uses each.</summary>
public sealed class ToolList
{
    /// <summary>The global config.toml a provider's setup writes to.</summary>
    public string? Config { get; init; }

    public required IReadOnlyList<ToolEntry> Tools { get; init; }
}

public sealed class ToolEntry
{
    public required string Name { get; init; }
    public required string Title { get; init; }

    /// <summary>client (Claude Code, Codex), provider (ripwire, codebase-memory) or search (rg, fd).</summary>
    public required string Kind { get; init; }

    public string? Executable { get; init; }

    /// <summary>Where it was found; null when it was not.</summary>
    public string? Path { get; init; }

    /// <summary>
    /// configured, available (found, harness not set up with it), off, missing or broken (still configured, but it
    /// cannot run: a removed pack).
    /// </summary>
    public required string State { get; init; }

    public string? Detail { get; init; }
    public bool CanSetUp { get; init; }

    /// <summary>A provider switched on (set up, or broken): what its switch shows.</summary>
    public bool On { get; init; }

    /// <summary>How to install it, when it is missing; what to do instead, when it is broken.</summary>
    public string? Hint { get; init; }

    public string? Homepage { get; init; }

    /// <summary>The package a provider started through dnx pins (Darylmcd.RoslynMcp); null for any other tool.</summary>
    public string? Package { get; init; }

    /// <summary>The version of <see cref="Package"/> its configuration pins.</summary>
    public string? Version { get; init; }

    /// <summary>The version of <see cref="Package"/> this harness pins itself; null when it has none.</summary>
    public string? DefaultVersion { get; init; }
}

/// <summary>GET /api/tools/versions: the newest version of each pinned provider package on its sources.</summary>
public sealed class ToolVersions
{
    public IReadOnlyList<ToolVersion> Versions { get; init; } = [];

    /// <summary>The package sources that could not be read, each with why and how to fix it.</summary>
    public IReadOnlyList<PackageSourceFailure> Problems { get; init; } = [];
}

public sealed class ToolVersion
{
    public required string Name { get; init; }
    public required string Package { get; init; }
    public required string Version { get; init; }

    /// <summary>The newest stable version above <see cref="Version"/>; null when there is none.</summary>
    public string? Latest { get; init; }

    /// <summary>
    /// Where to get <see cref="Latest"/> for a tool harness does not pin (codebase-memory-mcp's release, TASK-0279);
    /// null for a pinned package, which Update pins instead.
    /// </summary>
    public Uri? Url { get; init; }

    /// <summary>How to update a tool harness does not pin; null for a pinned package.</summary>
    public string? Fix { get; init; }
}

/// <summary>POST /api/tools/{name}/update: pins the provider's package to this version.</summary>
public sealed class ToolUpdate
{
    public required string Version { get; init; }
}

/// <summary>POST /api/tools/{name}/enabled: switches a provider on or off.</summary>
public sealed class ToolSwitch
{
    public bool Enabled { get; init; }
}

/// <summary>POST /api/tools/{name}/setup (and /enabled): what changed, and the tools as they are now.</summary>
public sealed class ToolSetupAnswer
{
    public required ToolSetupResult Result { get; init; }
    public required IReadOnlyList<ToolEntry> Tools { get; init; }

    /// <summary>After an update: the provider's shared servers still running the old version.</summary>
    public int Running { get; init; }
}

public sealed class ToolSetupResult
{
    public required string Name { get; init; }
    public bool Changed { get; init; }
    public string? Path { get; init; }
    public required string Message { get; init; }
}
