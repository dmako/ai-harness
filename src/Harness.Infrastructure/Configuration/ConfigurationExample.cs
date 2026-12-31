using System.Text;

namespace Harness.Infrastructure.Configuration;

/// <summary>One option as config.toml shows it: commented out, with its default or a sample value.</summary>
public sealed record ExampleKey(string Name, string Value, string Note = "");

/// <summary>A table of options as config.toml shows it; "providers.&lt;name&gt;" stands for any provider.</summary>
public sealed record ExampleTable(string Name, string Note, IReadOnlyList<ExampleKey> Keys);

/// <summary>
/// Every configuration option, as the commented examples 'harness init' writes to the project and global
/// config.toml, and the tables and keys harness accepts, by which an older file is brought up to date.
/// </summary>
public static partial class ConfigurationExample
{
    private const string Mapping = "providers.<name>.capabilities.\"code.symbol_search\"";

    public static IReadOnlyList<ExampleTable> Tables { get; } =
    [
        new(
            "storage",
            "",
            [
                new("db_path", "\".harness/harness.db\"", "relative to the main working tree"),
                new("busy_timeout_ms", "5000", "how long a write waits for another one"),
            ]
        ),
        new("log", "", [new("level", "\"info\"", "debug | info | warn | error")]),
        new("sync", "", [new("ignore", "[\"vendor/\", \"*.min.js\"]", "on top of .gitignore")]),
        new(
            "update",
            "newer harness releases on GitHub (global config only)",
            [
                new("check", "true", "false: the Machine page does not ask GitHub"),
                new("prerelease", "false", "true: prereleases count as updates"),
            ]
        ),
        new(
            "mcp",
            "the MCP server's tool results",
            [
                new(
                    "response_bytes",
                    "20000",
                    "a list result (memory_search) pages with next_cursor beyond this many bytes; at least 2000"
                ),
            ]
        ),
        new(
            "architecture.complexity",
            "cyclomatic complexity of functions",
            [
                new(
                    "languages",
                    "[\"csharp\", \"go\", \"typescript\", \"dart\"]",
                    "list only some to leave the others out"
                ),
                new("note", "11", "lowest value reported as a note"),
                new("warn", "21", "... as a warning"),
                new("problem", "51", "... as a problem"),
            ]
        ),
        new(
            "architecture.complexity.typescript",
            "one language's own thresholds (also csharp, go, dart)",
            [new("note", "11"), new("warn", "31"), new("problem", "51")]
        ),
        new(
            "architecture.complexity.metrics",
            "exact C# values from roslyn-backed-mcp's workspace",
            [
                new("enabled", "true", "false: C# is only counted from source"),
                new("timeout_ms", "120000", "only for a sync that cannot measure in the background"),
            ]
        ),
        new(
            "architecture.mutations",
            "potential side effects: C# members that change state, from roslyn-backed-mcp's workspace",
            [
                new("enabled", "true", "false: no type is asked"),
                new("timeout_ms", "120000", "only for a sync that cannot ask in the background"),
                new("field", "\"off\"", "a member writing its type's fields: off | info | warn | problem"),
                new("collection", "\"off\"", "... a collection its type holds"),
                new("io", "\"info\"", "... files"),
                new("network", "\"info\"", "... the network"),
                new("process", "\"info\"", "... other processes"),
                new("database", "\"info\"", "... a database"),
            ]
        ),
        new(
            "architecture.deployment",
            "problems of the repository's Helm charts, Argo CD applications and manifests; a sync looks without the network",
            [
                new("enabled", "true", "false: none of them is looked at"),
                new("timeout_ms", "10000", "what a sync may take for all charts and environments"),
                new(
                    "template",
                    "\"problem\"",
                    "a template that fails because of the chart: off | info | warn | problem"
                ),
                new("dependency", "\"warn\"", "a version range without a Chart.lock, or a lock that does not fit"),
                new("package", "\"warn\"", "a chart at the repository's root without a .helmignore"),
                new(
                    "credential",
                    "\"warn\"",
                    "what looks like a plain credential in a value file, manifest or application"
                ),
                new("reference", "\"warn\"", "a Service, autoscaler, volume ... whose target is not in the chart"),
                new("image", "\"warn\"", "an image with the tag latest or none"),
                new("resources", "\"info\"", "a container without resource requests or limits"),
                new("probe", "\"info\"", "a container behind a Service without a readiness probe"),
                new("revision", "\"warn\"", "an Argo CD application whose chart has no exact version"),
            ]
        ),
        new(
            "architecture.packages",
            "newer stable versions and known vulnerabilities of NuGet, npm and pub packages",
            [
                new("enabled", "true", "false: no package source, npm registry, pub.dev or chart repository is read"),
                new("outdated", "false", "true: a package with a newer stable version is an info finding"),
            ]
        ),
        new(
            "scm",
            "this project's SCM when its git remotes do not match one ('harness scm' configures them)",
            [
                new("name", "\"work\"", "an SCM from 'harness scm list'"),
                new("project", "\"group/sub/repo\"", "its path on that SCM (owner/repo on Forgejo and GitHub)"),
                new("remote", "\"origin\"", "match only this remote"),
            ]
        ),
        new(
            "providers.codebase-memory",
            "symbol and text search, overview (any language)",
            [new("command", "\"/path/to/codebase-memory-mcp\"")]
        ),
        new(
            "providers.ripwire",
            "ranked symbol and text search, name-based callers",
            [new("command", "\"/path/to/ripwire\"")]
        ),
        new(
            "providers.search",
            "built-in text and file search over rg and fd, found on PATH",
            [
                new("enabled", "true", "false turns it off"),
                new("rg", "\"/path/to/rg\"", "instead of rg on PATH"),
                new("fd", "\"/path/to/fd\"", "instead of fd (or fdfind) on PATH"),
            ]
        ),
        new(
            "providers.roslyn-backed-mcp",
            "compiler-exact C# callers, references, impact",
            [new("command", "\"dnx\""), new("args", "[\"Darylmcd.RoslynMcp@5.6.0\", \"--yes\"]")]
        ),
        new(
            "providers.nuget",
            "built-in package_api for C# packages, from the sources nuget.config names",
            [new("enabled", "true", "false turns it off"), new("languages", "[\"csharp\"]", "where it serves")]
        ),
        new(
            "providers.npm",
            "built-in package_api search and info for npm packages, from the registries .npmrc names",
            [new("enabled", "true", "false turns it off"), new("languages", "[\"typescript\"]", "where it serves")]
        ),
        new(
            "providers.pub",
            "built-in package_api search and info for Dart's pub packages, from pub.dev",
            [new("enabled", "true", "false turns it off"), new("languages", "[\"dart\"]", "where it serves")]
        ),
        new(
            "providers.<name>",
            "any provider: every key",
            [
                new("pack", "\"ripwire\"", "start from a built-in mapping"),
                new("type", "\"mcp\"", "mcp, or harness for a harness-protocol one"),
                new("enabled", "true", "false switches it off"),
                new("command", "\"/path/to/server\"", "the executable, or a name on PATH"),
                new("args", "[\"--mcp\"]"),
                new("timeout_ms", "10000", "per call; 0 keeps the default"),
                new("only", "[\"code.symbol_search\"]", "use just these capabilities"),
                new("languages", "[\"csharp\"]", "answer for these only: csharp, typescript, go, python, java, dart"),
                new("context", "true", "false keeps it out of get_context"),
                new("dir", "\"project\"", "start it in the project root"),
                new("freshness", "\"indexed\"", "live | indexed"),
                new("index_worktrees", "false", "an index per worktree (needs refresh and resolve)"),
                new("env", "{ SERVER_ROOTS = \"{root}\" }", "variables for the server process"),
                new("shared", "false", "one server per project, kept for every session"),
                new("idle_minutes", "120", "a shared server stops after this long unused"),
                new("memory_mb", "0", "a shared server restarts past this working set; 0 no bound"),
                new("rg", "\"rg\"", "[providers.search] only: its ripgrep"),
                new("fd", "\"fd\"", "[providers.search] only: its fd"),
            ]
        ),
        new(
            Mapping,
            "a capability mapped to one of its tools",
            [
                new("tool", "\"search\""),
                new("args", "{ query = \"{query}\", limit = \"{limit}\" }"),
                new("items", "\"results\"", "where the result list is"),
                new("fields", "{ name = \"symbol\", path = \"file\", start_line = \"line\" }"),
                new("evidence", "\"exact\""),
                new("kind", "\"\""),
                new("where", "{}"),
                new("error", "\"error\""),
                new("truncated", "\"has_more\""),
                new("pattern", "''", "a regex over a text answer"),
                new("miss", "\"not found\"", "an answer meaning no results"),
                new("chain", "[]"),
                new("combine", "\"first\"", "first | all"),
                new("walk", "\"\"", "instead of tool: ask another capability again for each answer (impact)"),
                new("depth", "4", "a walk's hops"),
            ]
        ),
        new(
            Mapping + ".overloads",
            "lists the symbols an overloaded name stands for; the call is then made for each",
            [
                new("tool", "\"find_references\""),
                new("args", "{ name = \"{query}\" }"),
                new("items", "\"candidates\"", "where the list is; none means one symbol"),
                new("value", "\"handle\"", "where a listed symbol's handle is"),
                new("arg", "\"handle\"", "gets the handle instead of the arguments using {query}"),
                new("next", "\"nextOffset\"", "a paged list: where the next page's offset is"),
                new("page", "\"offset\"", "... and the argument that gets it"),
            ]
        ),
        new(
            "providers.<name>.symbols",
            "finds the symbols a short name (Member, Type.Member) stands for; capabilities with overloads ask each",
            [
                new("known", "\"callers_callees\"", "a quick call that knows full names only; asked first"),
                new("known_args", "{ metadataName = \"{query}\", callersLimit = 1 }"),
                new("tool", "\"symbol_search\""),
                new("args", "{ query = \"{query}\", limit = 50 }"),
                new("items", "\"symbols\""),
                new("qualified", "\"fullyQualifiedName\""),
                new("name", "\"name\""),
                new("kind", "\"kind\""),
                new("path", "\"filePath\"", "symbols in the solution's files are preferred"),
                new("value", "\"symbolHandle\"", "goes to the overloads' arg"),
                new("more", "\"hasMore\"", "a paged answer: true when more follow"),
                new("page", "\"offset\"", "... and the argument that gets the next page's offset"),
            ]
        ),
        new(
            "providers.<name>.load",
            "called once per server process; later calls use its value as {load}",
            [
                new("tool", "\"workspace_load\""),
                new("args", "{ path = \"{solution}\" }", "{root}, or {solution}: the .slnx, .sln or .csproj found"),
                new("value", "\"workspaceId\"", "where the value is in the answer"),
                new("close", "\"workspace_close\"", "frees it once its solution is gone or another is found"),
                new("close_args", "{ workspaceId = \"{load}\" }"),
            ]
        ),
        new(
            "providers.<name>.refresh",
            "brings its index up to date on sync ({load} in args: reloads the load's workspace, only if a server holds it)",
            [
                new("tool", "\"index\""),
                new("args", "{ path = \"{root}\" }"),
                new("worktree_args", "{}", "added in a linked worktree"),
                new("skip", "''"),
                new("busy", "''", "the error while another index run is in the way: asked again, then left pending"),
                new("retry", "''", "the error of a run worth asking again"),
                new("paths", "[]", "only when a changed file's name matches one (\"*.csproj\"); empty: every sync"),
            ]
        ),
        new(
            "providers.<name>.readiness",
            "asked after each load and reload: the workspace state doctor, harness ui and provider_status show",
            [
                new("tool", "\"workspace_readiness_report\""),
                new("args", "{ workspaceId = \"{load}\" }"),
                new("verdict", "\"workspace.verdict\"", "ready, or what keeps it from being"),
                new("projects", "\"workspace.projectCount\""),
                new("errors", "\"workspace.readinessSummary.workspaceErrorCount\""),
                new("hint", "\"workspace.readinessSummary.restoreHint\"", "what to do when it is not ready"),
                new("behind", "\"workspace.readinessSummary.isStale\"", "true when it lags behind the files"),
            ]
        ),
        new(
            "providers.<name>.complexity",
            "exact C# cyclomatic complexity of changed files, asked by syncs ([architecture.complexity.metrics])",
            [
                new("tool", "\"get_complexity_metrics\""),
                new("args", "{ workspaceId = \"{load}\", limit = 1000 }"),
                new("files", "\"filePaths\"", "the argument that takes the files' absolute paths"),
                new("batch", "10", "files per call"),
                new("limit", "1000", "an answer with this many items is split and asked again"),
                new("items", "\"metrics\""),
                new("path", "\"filePath\""),
                new("line", "\"line\""),
                new("name", "\"symbolName\""),
                new("type", "\"containingType\""),
                new("kind", "\"symbolKind\""),
                new("value", "\"cyclomaticComplexity\""),
                new("maintainability", "\"maintainabilityIndex\""),
            ]
        ),
        new(
            "providers.<name>.mutations",
            "a C# type's mutating members and their mutation scopes, asked by syncs ([architecture.mutations])",
            [
                new("tool", "\"find_type_mutations\""),
                new(
                    "args",
                    "{ workspaceId = \"{load}\", filePath = \"{file}\", line = \"{line}\", column = \"{column}\", limit = 100 }",
                    "{file}, {line}, {column}: where the type's name is"
                ),
                new("batch", "4", "types asked at once"),
                new("type", "\"type.fullyQualifiedName\""),
                new("items", "\"mutatingMembers\""),
                new("truncated", "\"hasMore\"", "true when the type has more than limit"),
                new("name", "\"name\""),
                new("kind", "\"kind\""),
                new("path", "\"filePath\""),
                new("line", "\"line\""),
                new("scopes", "\"mutationScopes\""),
                new("callers", "\"externalCallers\""),
                new("phase", "\"callerPhase\"", "a caller's phase: PostConstruction counts as later"),
            ]
        ),
        new(
            "providers.<name>.resolve",
            "finds the index of a worktree",
            [
                new("tool", "\"list_projects\""),
                new("args", "{}"),
                new("items", "\"projects\""),
                new("match", "\"root_path\""),
                new("value", "\"name\""),
                new("fix", "\"\""),
                new("index", "[\"$INDEX_DIR\", \"~/.cache/indexes\"]", "where its indexes are; a change asks again"),
                new(
                    "index_names",
                    "\"root\"",
                    "its files are named after the repositories' paths: only this one's asks"
                ),
                new("unknown", "''", "the error about a project that is gone: found again"),
            ]
        ),
        new(
            "providers.<name>.resolve.check",
            "remembers the project found; a new process checks it with this call",
            [
                new("tool", "\"index_status\""),
                new("args", "{ project = \"{project}\" }"),
                new("match", "\"root_path\"", "where its answer says the project's root"),
            ]
        ),
        new(
            "pricing.<model>",
            "a model's API price, US$ per million tokens (Claude and current Codex models are built in)",
            [
                new("input", "1.25"),
                new("cached_input", "0.125", "left out: the built-in price, else the input price"),
                new("cache_write", "1.25", "the 5-minute cache"),
                new(
                    "cache_write_1h",
                    "2.5",
                    "the 1-hour cache; left out: the built-in price, or twice the input set here"
                ),
                new("output", "10.0"),
            ]
        ),
    ];

    /// <summary>
    /// The tables harness accepts, by pattern ("*" any one name), with their keys; null keys: any key (a tool's
    /// arguments). A table matching none, or a key its table does not have, is no option of this harness.
    /// </summary>
    internal static IReadOnlyList<(string Pattern, IReadOnlyList<string>? Keys)> Schema { get; } =
    [
        ("", ["storage", "log", "sync", "update", "mcp", "architecture", "providers", "pricing", "scm"]),
        ("scm", ["name", "project", "remote"]),
        ("pricing", null),
        ("pricing.*", ["input", "cached_input", "cache_write", "cache_write_1h", "output"]),
        ("storage", ["db_path", "busy_timeout_ms"]),
        ("log", ["level"]),
        ("sync", ["ignore"]),
        ("update", ["check", "prerelease"]),
        ("mcp", ["response_bytes"]),
        ("architecture", ["complexity", "packages", "mutations", "deployment"]),
        (
            "architecture.complexity",
            ["languages", "note", "warn", "problem", "csharp", "go", "typescript", "dart", "metrics"]
        ),
        ("architecture.complexity.csharp", Levels),
        ("architecture.complexity.go", Levels),
        ("architecture.complexity.typescript", Levels),
        ("architecture.complexity.dart", Levels),
        ("architecture.complexity.metrics", ["enabled", "timeout_ms"]),
        ("architecture.packages", ["enabled", "outdated"]),
        (
            "architecture.mutations",
            ["enabled", "timeout_ms", "field", "collection", "io", "network", "process", "database"]
        ),
        (
            "architecture.deployment",
            [
                "enabled",
                "timeout_ms",
                "template",
                "dependency",
                "package",
                "credential",
                "reference",
                "image",
                "resources",
                "probe",
                "revision",
            ]
        ),
        ("providers", null),
        (
            "providers.*",
            [
                "type",
                "pack",
                "enabled",
                "command",
                "args",
                "timeout_ms",
                "only",
                "languages",
                "context",
                "dir",
                "freshness",
                "capabilities",
                "refresh",
                "resolve",
                "index_worktrees",
                "env",
                "load",
                "readiness",
                "complexity",
                "mutations",
                "symbols",
                "shared",
                "idle_minutes",
                "memory_mb",
                "rg",
                "fd",
            ]
        ),
        ("providers.*.env", null),
        ("providers.*.capabilities", null),
        ("providers.*.capabilities.*", MappingKeys),
        ("providers.*.capabilities.*.chain", MappingKeys),
        ("providers.*.capabilities.*.args", null),
        ("providers.*.capabilities.*.fields", null),
        ("providers.*.capabilities.*.where", null),
        ("providers.*.capabilities.*.chain.args", null),
        ("providers.*.capabilities.*.chain.fields", null),
        ("providers.*.capabilities.*.chain.where", null),
        ("providers.*.capabilities.*.overloads", ["tool", "args", "items", "value", "arg", "next", "page"]),
        ("providers.*.capabilities.*.overloads.args", null),
        ("providers.*.refresh", ["tool", "args", "worktree_args", "skip", "busy", "retry", "paths"]),
        ("providers.*.refresh.args", null),
        ("providers.*.refresh.worktree_args", null),
        (
            "providers.*.resolve",
            ["tool", "args", "items", "match", "value", "fix", "index", "index_names", "check", "unknown"]
        ),
        ("providers.*.resolve.args", null),
        ("providers.*.resolve.check", ["tool", "args", "match"]),
        ("providers.*.resolve.check.args", null),
        (
            "providers.*.symbols",
            [
                "known",
                "known_args",
                "tool",
                "args",
                "items",
                "qualified",
                "name",
                "kind",
                "path",
                "value",
                "more",
                "page",
            ]
        ),
        ("providers.*.symbols.known_args", null),
        ("providers.*.symbols.args", null),
        ("providers.*.load", ["tool", "args", "value", "close", "close_args"]),
        ("providers.*.load.args", null),
        ("providers.*.load.close_args", null),
        ("providers.*.readiness", ["tool", "args", "verdict", "projects", "errors", "hint", "behind"]),
        ("providers.*.readiness.args", null),
        (
            "providers.*.complexity",
            [
                "tool",
                "args",
                "files",
                "batch",
                "limit",
                "items",
                "path",
                "line",
                "name",
                "type",
                "kind",
                "value",
                "maintainability",
            ]
        ),
        ("providers.*.complexity.args", null),
        (
            "providers.*.mutations",
            [
                "tool",
                "args",
                "batch",
                "type",
                "items",
                "truncated",
                "name",
                "kind",
                "path",
                "line",
                "scopes",
                "callers",
                "phase",
            ]
        ),
        ("providers.*.mutations.args", null),
    ];

    private static string[] Levels => ["note", "warn", "problem"];

    private static string[] MappingKeys =>
        [
            "tool",
            "args",
            "items",
            "fields",
            "evidence",
            "kind",
            "where",
            "error",
            "truncated",
            "pattern",
            "miss",
            "chain",
            "combine",
            "walk",
            "depth",
            "overloads",
        ];

    /// <summary>
    /// The options ("table.key") and tables ("[table]") earlier harness versions had and this one dropped: init
    /// removes their settings from config.toml. Add an option here when removing it from the configuration.
    /// </summary>
    /// <remarks>
    /// [providers.nuget] is dropped only while it is the retired nuget pack's table and nothing else
    /// (<see cref="RetiredNuGetPack.PackOnly"/>): the built-in NuGet provider takes the name, and 'harness migrate'
    /// reports one with settings of the user's.
    /// </remarks>
    public static IReadOnlyCollection<string> Dropped { get; } = ["[" + RetiredNuGetPack.Table + "]"];

    /// <summary>A new config.toml: the header and every option, commented out.</summary>
    public static string Text(string header)
    {
        ArgumentNullException.ThrowIfNull(header);
        var text = new StringBuilder(header);
        foreach (var table in Tables)
        {
            text.Append('\n');
            foreach (var line in Lines(table, table.Keys))
            {
                text.Append(line).Append('\n');
            }
        }

        return text.ToString();
    }

    public const string ProjectHeader =
        "# Harness project configuration. Values here override the global config\n"
        + "# (see 'harness docs configuration'). Everything is optional; uncomment to change\n"
        + "# a default. 'harness init' adds options new harness versions bring, refreshes\n"
        + "# old examples and removes dropped options; your other lines stay as they are.\n";

    public const string GlobalHeader =
        "# Harness configuration for every project on this machine; a project's\n"
        + "# .harness/config.toml overrides it (see 'harness docs configuration'). Providers\n"
        + "# belong here: their paths are this machine's. Everything is optional; uncomment\n"
        + "# to change a default. 'harness init' adds options new harness versions bring,\n"
        + "# refreshes old examples and removes dropped options; your other lines stay as\n"
        + "# they are.\n";

    private static IEnumerable<string> Lines(ExampleTable table, IEnumerable<ExampleKey> keys)
    {
        yield return Commented("[" + table.Name + "]", table.Note);
        foreach (var key in keys)
        {
            yield return Example(key);
        }
    }

    private static string Example(ExampleKey key) => Commented(key.Name + " = " + key.Value, key.Note);

    private static string Commented(string text, string note) =>
        note.Length is 0 ? "# " + text : ("# " + text).PadRight(36) + " # " + note;
}
