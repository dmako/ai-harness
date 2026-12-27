namespace Harness.Infrastructure.Configuration;

public static partial class ConfigurationExample
{
    /// <summary>
    /// What harness itself wrote before for examples it still has: value and note per table and key (an empty key
    /// and value: the table header's note). A commented line that is exactly one of these is refreshed to the
    /// current text in <see cref="Tables"/>; anything else is the user's.
    /// </summary>
    /// <remarks>
    /// When you change the value or note of an example in <see cref="Tables"/> (a provider pin included), add the
    /// text it had here, or existing config.toml files keep showing it. Remove the entries of an option you drop.
    /// </remarks>
    internal static IReadOnlyList<(string Table, ExampleKey Key)> Former { get; } =
    [
        // the config.toml init wrote before it listed every option had no notes
        ("storage", new("db_path", "\".harness/harness.db\"")),
        ("storage", new("busy_timeout_ms", "5000")),
        ("log", new("level", "\"info\"")),
        (
            "architecture.complexity",
            new("languages", "[\"csharp\", \"go\"]", "add \"typescript\" for TypeScript/JavaScript")
        ),
        (
            "architecture.complexity",
            new(
                "languages",
                "[\"csharp\", \"go\", \"typescript\"]",
                "list only \"csharp\", \"go\" to leave TypeScript/JavaScript out"
            )
        ),
        ("architecture.complexity.typescript", new("", "", "one language's own thresholds (also csharp, go)")),
        ("architecture.complexity.metrics", new("", "", "exact .NET values (Windows, .NET SDK)")),
        ("architecture.complexity.metrics", new("enabled", "false", "true: sync starts a background run per HEAD")),
        (
            "architecture.complexity.metrics",
            new("enabled", "false", "true: syncs measure changed C# files while a server holds the workspace")
        ),
        (
            "architecture.complexity.metrics",
            new("timeout_ms", "600000", "a longer run fails and keeps the counted values")
        ),
        (
            "architecture.complexity.metrics",
            new("timeout_ms", "120000", "how long one sync measures; the rest waits for the next sync")
        ),
        (
            "architecture.mutations",
            new("timeout_ms", "120000", "how long one sync asks; the rest waits for the next sync")
        ),
        (
            "architecture.deployment",
            new("", "", "problems of the repository's Helm charts, which a sync renders without the network")
        ),
        ("architecture.deployment", new("enabled", "true", "false: no chart is looked at")),
        (
            "architecture.deployment",
            new("credential", "\"warn\"", "what looks like a plain credential in a value file")
        ),
        ("architecture.packages", new("", "", "newer stable versions and known vulnerabilities of NuGet packages")),
        (
            "architecture.packages",
            new("", "", "newer stable versions and known vulnerabilities of NuGet and npm packages")
        ),
        ("architecture.packages", new("enabled", "true", "false: no package source is read")),
        ("architecture.packages", new("enabled", "true", "false: no package source or npm registry is read")),
        ("architecture.packages", new("enabled", "true", "false: no package source, npm registry or pub.dev is read")),
        ("scm", new("project", "\"group/sub/repo\"", "its path on that SCM (owner/repo on Forgejo)")),
        ("providers.roslyn-backed-mcp", new("command", "\"roslynmcp\"", "dotnet tool install -g Darylmcd.RoslynMcp")),
        ("providers.roslyn-backed-mcp", new("args", "[\"Darylmcd.RoslynMcp@5.3.0\", \"--yes\"]")),
        ("providers.roslyn-backed-mcp", new("args", "[\"Darylmcd.RoslynMcp@5.4.1\", \"--yes\"]")),
        ("providers.roslyn-backed-mcp", new("args", "[\"Darylmcd.RoslynMcp@5.5.0\", \"--yes\"]")),
        ("providers.nuget", new("", "", "package_api for C# packages")),
        ("providers.<name>", new("type", "\"mcp\"", "mcp, or harness for a built-in one")),
        ("providers.<name>", new("languages", "[\"csharp\"]", "answer for these languages only")),
        ("providers.<name>.refresh", new("", "", "brings its index up to date on sync")),
    ];
}
