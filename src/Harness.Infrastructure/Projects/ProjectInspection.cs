using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Projects;

public sealed record HealthCheck(string Name, string Level, string Detail, string? Fix = null);

public sealed record ProjectInspection(
    ProjectLocation Location,
    GitHead? Head,
    string? GitError,
    string? ConfigurationError
)
{
    public ProjectIdentity? Project { get; init; }
    public IReadOnlyList<WorktreeIdentity> Worktrees { get; init; } = [];
    public int SchemaVersion { get; init; }
    public int SchemaLatest { get; init; }
    public string? DatabaseError { get; init; }

    /// <summary>The exact-complexity worker, when [architecture.complexity.metrics] enables it.</summary>
    public HealthCheck? Metrics { get; init; }

    /// <summary>Whether Git carries the shared knowledge file to the team, when the worktree has one.</summary>
    public HealthCheck? Knowledge { get; init; }

    /// <summary>The built-in text and file search: rg and fd found, missing (with an install hint), off or superseded.</summary>
    public HealthCheck? Search { get; init; }

    /// <summary>The roslyn-backed-mcp provider's settings against the repository, when one is enabled.</summary>
    public HealthCheck? Roslyn { get; init; }

    /// <summary>Whether codebase-memory indexes a repository on its own (auto_index), when one is enabled.</summary>
    public HealthCheck? AutoIndex { get; init; }

    /// <summary>
    /// Whether codebase-memory can start next to Codex's sandbox on Windows (CBM_RUNTIME_DIR), when it applies.
    /// </summary>
    public HealthCheck? Runtime { get; init; }

    /// <summary>The workspace each provider with a readiness report holds for the repository (TASK-0244).</summary>
    public IReadOnlyList<HealthCheck> Workspaces { get; init; } = [];

    /// <summary>A warning for each provider whose recent calls mostly fail, naming its dominant error (TASK-0267).</summary>
    public IReadOnlyList<HealthCheck> Degraded { get; init; } = [];

    /// <summary>The SCM and project the repository's remotes (or its [scm] configuration) point to.</summary>
    public Harness.Scm.ScmResolution? Scm { get; init; }

    public object Status() =>
        new JsonObjectMap
        {
            ["project_root"] = Location.Root,
            ["state_root"] = Location.StateRoot,
            ["project"] = ProjectStatus(),
            ["git"] = Head is null
                ? null
                : (object)
                    new JsonObjectMap
                    {
                        ["branch"] = Head.Branch,
                        ["commit"] = Head.Commit,
                        ["detached"] = Head.Detached,
                        ["unborn"] = Head.Unborn,
                        ["linked_worktree"] = Location.Repository!.Linked,
                    },
            ["git_error"] = GitError,
            ["worktrees"] =
                Worktrees.Count == 0
                    ? null
                    : Worktrees
                        .Select(tree => new JsonObjectMap
                        {
                            ["id"] = tree.Id,
                            ["path"] = tree.Path,
                            ["branch"] = tree.Branch,
                            ["linked"] = tree.Linked,
                        })
                        .ToArray(),
            ["database"] = new JsonObjectMap
            {
                ["path"] = Location.DatabasePath,
                ["exists"] = Location.Initialized,
                ["schema_version"] = SchemaVersion,
                ["schema_latest"] = SchemaLatest,
                ["error"] = DatabaseError,
            },
            ["config"] = new JsonObjectMap
            {
                ["global"] = EmptyToNull(Location.Configuration.Sources.Global),
                ["project"] = EmptyToNull(Location.Configuration.Sources.Project),
                ["error"] = ConfigurationError,
            },
            ["clients"] = (object?)null,
            ["providers"] = Location
                .Configuration.Value.Providers.Where(pair => pair.Value.IsEnabled())
                .Select(pair => pair.Key)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            ["scm"] = Scm?.Describe(),
        };

    public IReadOnlyList<HealthCheck> Checks(string binaryVersion)
    {
        List<HealthCheck> checks =
        [
            new("binary", "ok", binaryVersion),
            new(
                "config",
                ConfigurationError is null ? "ok" : "fail",
                ConfigurationError ?? "configuration loaded",
                ConfigurationError is null ? null : "correct the file and key named above"
            ),
            new(
                "git",
                GitError is null ? "ok" : "fail",
                GitError ?? $"{Location.Root} — {Head}",
                GitError is null ? null : "run harness inside a Git working tree"
            ),
            new(
                "project",
                Project is null ? "warn" : "ok",
                Project is null ? "not initialized" : $"{Project.Id}, {Worktrees.Count} worktree(s)",
                Project is null ? "run 'harness init'" : null
            ),
            new(
                "database",
                DatabaseLevel(),
                DatabaseError
                    ?? (
                        Location.Initialized
                            ? $"{Location.DatabasePath}, schema {SchemaVersion}/{HarnessDatabase.LatestSchemaVersion}"
                            : $"{Location.DatabasePath} (will be created by 'harness init')"
                    ),
                DatabaseError is not null || Location.Initialized && SchemaVersion < HarnessDatabase.LatestSchemaVersion
                    ? "run 'harness init' with a compatible binary; restore a backup if the ledger is invalid"
                    : null
            ),
        ];
        if (Metrics is not null)
        {
            checks.Add(Metrics);
        }

        if (Knowledge is not null)
        {
            checks.Add(Knowledge);
        }

        if (Search is not null)
        {
            checks.Add(Search);
        }

        if (Roslyn is not null)
        {
            checks.Add(Roslyn);
        }

        if (Runtime is not null)
        {
            checks.Add(Runtime);
        }

        if (AutoIndex is not null)
        {
            checks.Add(AutoIndex);
        }

        checks.AddRange(Workspaces);
        checks.AddRange(Degraded);
        checks.AddRange(RemovedPackChecks());
        return checks;
    }

    /// <summary>Each provider still using a removed pack: it alone fails, saying what replaced it.</summary>
    private IEnumerable<HealthCheck> RemovedPackChecks() =>
        Location
            .Configuration.Value.Providers.Where(pair =>
                pair.Value.Type is RemovedPacks.ProviderType && pair.Value.IsEnabled()
            )
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new HealthCheck(
                pair.Key,
                "fail",
                RemovedPacks.Detail(pair.Value.Pack),
                RemovedPacks.Fix(pair.Key, pair.Value.Pack)
            ));

    private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;

    private JsonObjectMap? ProjectStatus() =>
        Project is null
            ? null
            : new JsonObjectMap { ["id"] = Project.Id, ["copied_from"] = EmptyToNull(Project.CopiedFrom) };

    private string DatabaseLevel() =>
        (DatabaseError, Location.Initialized && SchemaVersion < HarnessDatabase.LatestSchemaVersion) switch
        {
            (not null, _) => "fail",
            (_, true) => "warn",
            _ => "ok",
        };
}
