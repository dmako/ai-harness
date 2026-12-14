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

public sealed record LoadMapping
{
    public string Tool { get; set; } = "";

    /// <summary>The call's arguments: <c>{root}</c> the project root, <c>{solution}</c> the .slnx, .sln or .csproj found in it.</summary>
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);

    /// <summary>Where in the answer the value later calls use as <c>{load}</c> is, such as a workspace id.</summary>
    public string Value { get; set; } = "";
}

public sealed record RefreshMapping
{
    public string Tool { get; set; } = "";
    public Dictionary<string, JsonElement> Args { get; set; } = new(StringComparer.Ordinal);
    public string Skip { get; set; } = "";
}

public sealed record ResolveMapping
{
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
}
