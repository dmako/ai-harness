using System.Text.Json;

namespace Harness.Core.Providers;

public sealed record ProviderConfiguration
{
    public string Type { get; set; } = "";
    public string Pack { get; set; } = "";
    public bool? Enabled { get; set; }
    public string Command { get; set; } = "";
    public string[] Args { get; set; } = [];
    public int TimeoutMs { get; set; }
    public string[] Only { get; set; } = [];
    public string[] Languages { get; set; } = [];
    public bool? Context { get; set; }
    public string Dir { get; set; } = "";

    /// <summary>
    /// One server per project root and configuration, shared by every harness process on the machine (type mcp): it
    /// outlives the session that started it, so its load step is paid once.
    /// </summary>
    public bool Shared { get; set; }

    /// <summary>A shared server stops after this many minutes without a call; 0 means 120.</summary>
    public int IdleMinutes { get; set; }

    /// <summary>A shared server is restarted when its working set passes this many MiB; 0 means no bound.</summary>
    public int MemoryMb { get; set; }
    public string Freshness { get; set; } = "";
    public Dictionary<string, CapabilityMapping> Capabilities { get; set; } = new(StringComparer.Ordinal);
    public RefreshMapping? Refresh { get; set; }
    public ResolveMapping? Resolve { get; set; }
    public bool IndexWorktrees { get; set; }

    /// <summary>Environment variables for the server process (type mcp); <c>{root}</c> is the project root.</summary>
    public Dictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);

    /// <summary>A call made once per server process before any capability call (type mcp); its value is <c>{load}</c>.</summary>
    public LoadMapping? Load { get; set; }

    /// <summary>
    /// A call that reports the loaded workspace's readiness (type mcp, with a load step): asked in the background after
    /// each load and reload, its answer is the workspace state harness shows.
    /// </summary>
    public ReadinessMapping? Readiness { get; set; }

    /// <summary>
    /// A call that measures members' exact cyclomatic complexity in the loaded workspace (type mcp, with a load step):
    /// syncs ask it for C# files whose content changed, when [architecture.complexity.metrics] is enabled.
    /// </summary>
    public ComplexityMapping? Complexity { get; set; }

    /// <summary>
    /// A call that lists a C# type's mutating members and their mutation scopes in the loaded workspace (type mcp, with
    /// a load step): syncs ask it for the types of C# files whose content changed, when [architecture.mutations] is
    /// enabled (TASK-0283).
    /// </summary>
    public MutationsMapping? Mutations { get; set; }

    /// <summary>
    /// How a name the server does not know as given (Member, Type.Member) is found (type mcp): the capabilities with
    /// <see cref="CapabilityMapping.Overloads"/> then ask about each symbol it names (TASK-0322).
    /// </summary>
    public SymbolsMapping? Symbols { get; set; }

    /// <summary>The built-in search's ripgrep (type builtin): a path or a name on PATH; empty finds rg.</summary>
    public string Rg { get; set; } = "";

    /// <summary>The built-in search's fd (type builtin): a path or a name on PATH; empty finds fd or fdfind.</summary>
    public string Fd { get; set; } = "";

    public bool IsEnabled() => Enabled is not false;

    public bool InContext() => Context is not false;
}

public sealed record CapabilityMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);
    public string Items { get; set; } = "";
    public Dictionary<string, string> Fields { get; set; } = new(StringComparer.Ordinal);
    public string Evidence { get; set; } = "";
    public string Kind { get; set; } = "";
    public Dictionary<string, JsonElement> Where { get; set; } = new(StringComparer.Ordinal);
    public string Error { get; set; } = "";
    public string Truncated { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string Miss { get; set; } = "";
    public CapabilityMapping[] Chain { get; set; } = [];
    public string Combine { get; set; } = "";

    /// <summary>
    /// Instead of a tool: another mapped capability (code.callers) that harness asks again for each answer it gives,
    /// up to <see cref="Depth"/> hops; how code.impact is served by a server without a transitive tool.
    /// </summary>
    public string Walk { get; set; } = "";

    /// <summary>The hops of a walk; 0 means 4.</summary>
    public int Depth { get; set; }

    /// <summary>
    /// A call that lists the symbols an overloaded name stands for; when it lists them, the capability's call is made
    /// once for each instead of once for the name.
    /// </summary>
    public OverloadMapping? Overloads { get; set; }
}

public sealed record OverloadMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Where the list of symbols is in the answer; an answer without it means the name is one symbol.</summary>
    public string Items { get; set; } = "";

    /// <summary>Where in a listed symbol its handle is.</summary>
    public string Value { get; set; } = "";

    /// <summary>The argument that gets the handle, in place of every argument that uses <c>{query}</c>.</summary>
    public string Arg { get; set; } = "";

    /// <summary>
    /// Where in a paged answer the offset of the next page of symbols is (empty or null on the last page); empty when
    /// the list is not paged.
    /// </summary>
    public string Next { get; set; } = "";

    /// <summary>The argument that gets the offset of the page to list; set together with <see cref="Next"/>.</summary>
    public string Page { get; set; } = "";
}

/// <summary>
/// Turns the name an agent gives into the server's symbols: a cheap call that knows only full names, then a search
/// whose answer's items say each symbol's full name, name, kind, file and handle. The handle is asked about through the
/// capability's <see cref="OverloadMapping.Arg"/>.
/// </summary>
public sealed record SymbolsMapping
{
    /// <summary>A quick call that fails (the capability's miss) for a name that is not a full one; empty searches always.</summary>
    public string Known { get; set; } = "";
    public Dictionary<string, JsonElement> KnownArgs { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The symbol search; its <c>{query}</c> is the name without type arguments and parameters.</summary>
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);
    public string Items { get; set; } = "";

    /// <summary>A symbol's full name (Namespace.Type.Member), with or without parameters.</summary>
    public string Qualified { get; set; } = "";

    /// <summary>A symbol's own name: a constructor's (.ctor) and an explicit interface member's differ from the full one.</summary>
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";

    /// <summary>A symbol's file; one without a file is not in the solution's source.</summary>
    public string Path { get; set; } = "";

    /// <summary>A symbol's handle.</summary>
    public string Value { get; set; } = "";

    /// <summary>True when more symbols follow this page of the answer.</summary>
    public string More { get; set; } = "";

    /// <summary>The argument that gets the offset of the page to list; set together with <see cref="More"/>.</summary>
    public string Page { get; set; } = "";
}

public sealed record LoadMapping
{
    public string Tool { get; set; } = "";

    /// <summary>The call's arguments: <c>{root}</c> the project root, <c>{solution}</c> the .slnx, .sln or .csproj found in it.</summary>
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Where in the answer the value later calls use as <c>{load}</c> is, such as a workspace id.</summary>
    public string Value { get; set; } = "";

    /// <summary>
    /// The call that frees what the load holds once harness no longer needs it (the solution it loaded is gone or
    /// another one is found); its arguments may use <c>{load}</c>.
    /// </summary>
    public string Close { get; set; } = "";

    public Dictionary<string, JsonElement> CloseArgs { get; set; } = new(StringComparer.Ordinal);
}

public sealed record RefreshMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Arguments added in a linked worktree (TASK-0323), where <see cref="Args"/> alone would not do.</summary>
    public Dictionary<string, JsonElement> WorktreeArgs { get; set; } = new(StringComparer.Ordinal);
    public string Skip { get; set; } = "";

    /// <summary>
    /// A pattern of the error that says another index operation is in the way (TASK-0323): the refresh is asked again
    /// until it is over, for a limited time, then left to the next sync.
    /// </summary>
    public string Busy { get; set; } = "";

    /// <summary>A pattern of the error of a refresh that gave up and may be asked again, a few times (TASK-0323).</summary>
    public string Retry { get; set; } = "";

    /// <summary>
    /// File names (globs such as <c>*.csproj</c>) a sync's changes must touch for the refresh to run; none runs it
    /// on every sync. A full sync always runs it.
    /// </summary>
    public string[] Paths { get; set; } = [];
}

/// <summary>Where the readiness call's answer says the workspace's state (paths into the answer, as items fields).</summary>
public sealed record ReadinessMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The verdict: ready, or what keeps it from being (restore-needed, build-needed, ...).</summary>
    public string Verdict { get; set; } = "";
    public string Projects { get; set; } = "";
    public string Errors { get; set; } = "";
    public string Hint { get; set; } = "";

    /// <summary>True when files changed on disk since the load and the server has not caught up.</summary>
    public string Behind { get; set; } = "";
}

/// <summary>
/// How the complexity call is asked (its argument <c>Files</c> takes absolute paths) and where its answer's items say
/// each member's file, line, name, type, kind, complexity and maintainability index.
/// </summary>
public sealed record ComplexityMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The argument that takes the files' absolute paths, as an array.</summary>
    public string Files { get; set; } = "";

    /// <summary>Files per call.</summary>
    public int Batch { get; set; } = 10;

    /// <summary>The most items one answer holds: a call answered with that many is split and asked again.</summary>
    public int Limit { get; set; }

    public string Items { get; set; } = "";
    public string Path { get; set; } = "";
    public string Line { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    public string Maintainability { get; set; } = "";
}

/// <summary>
/// How the mutation call is asked about one type (its arguments name the type's <c>{file}</c>, absolute, and the
/// <c>{line}</c> and <c>{column}</c> of its name) and where the answer says the type's full name, its mutating members
/// (name, kind, file, line, mutation scopes) and their callers outside the type with the phase they call in.
/// </summary>
public sealed record MutationsMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Types asked at once.</summary>
    public int Batch { get; set; } = 4;

    /// <summary>The type's full name in the answer.</summary>
    public string Type { get; set; } = "";

    public string Items { get; set; } = "";

    /// <summary>True when the type has more mutating members than the answer holds.</summary>
    public string Truncated { get; set; } = "";

    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public string Line { get; set; } = "";

    /// <summary>A member's mutation scopes, a list of names (FieldWrite, CollectionWrite, IO, Network, ...).</summary>
    public string Scopes { get; set; } = "";

    /// <summary>A member's callers outside the type, a list.</summary>
    public string Callers { get; set; } = "";

    /// <summary>A caller's phase: construction-time or after it (PostConstruction).</summary>
    public string Phase { get; set; } = "";
}

public sealed record ResolveMapping
{
    /// <summary>The value of <see cref="IndexNames"/> for files named after their repositories' paths.</summary>
    public const string NamedByRoot = "root";

    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);
    public string Items { get; set; } = "";
    public string Match { get; set; } = "";
    public string Value { get; set; } = "";
    public string Fix { get; set; } = "";

    /// <summary>
    /// Where the provider keeps its indexes, first that is set: <c>$NAME</c> reads an environment variable, <c>~</c>
    /// is the home directory. A file added or removed there means a repository may have been indexed, so a sync
    /// asks again a provider that answered it does not know the repository.
    /// </summary>
    public string[] Index { get; set; } = [];

    /// <summary>
    /// <c>root</c>: the files there are named after the paths of their repositories (<c>C-repos-app.db</c>), so only
    /// one that can be this repository's makes a sync ask again (TASK-0323). Empty: any file does.
    /// </summary>
    public string IndexNames { get; set; } = "";

    /// <summary>
    /// How a name found before is checked in a new process, so that it is remembered instead of looked up in the whole
    /// list every time (TASK-0323). Without it no name is remembered.
    /// </summary>
    public ResolveCheck? Check { get; set; }

    /// <summary>
    /// A pattern of the error that says the project is not in the index: its index was removed or made again under
    /// another name, so the project is found again and the question asked once more (TASK-0323).
    /// </summary>
    public string Unknown { get; set; } = "";
}

/// <summary>A call about one <c>{project}</c>, and where its answer says the project's root.</summary>
public sealed record ResolveCheck
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);
    public string Match { get; set; } = "";
}
