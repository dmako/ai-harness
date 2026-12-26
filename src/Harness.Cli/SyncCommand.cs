using Harness.Cli.Memory;
using Harness.Core.Sync;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Sync;

namespace Harness.Cli;

internal sealed class SyncSettings : ProjectSettings
{
    public bool Full { get; init; }
    public string Since { get; init; } = "";
}

internal sealed class SyncCommand(
    ProjectLifecycle lifecycle,
    TextWriter output,
    CliErrorOutput error,
    Telemetry.ExportCommandRunner export
)
{
    public async Task<int> ExecuteAsync(SyncSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Full && settings.Since.Length > 0)
        {
            await error.Writer.WriteLineAsync(
                "harness sync: --full and --since are mutually exclusive",
                CancellationToken.None
            );
            return 2;
        }
        var mode = (settings.Full, settings.Since.Length > 0) switch
        {
            (true, _) => "full",
            (_, true) => "since",
            _ => "incremental",
        };
        var result = await RunAsync(lifecycle, settings.Project, mode, settings.Since, cancellationToken, wake: true);
        await PrintAsync(result);
        export.SendLater();
        return 0;
    }

    /// <summary>
    /// One sync of the worktree holding <paramref name="directory"/>, with the project's providers. With
    /// <paramref name="wake"/> (harness sync and the Git hooks' sync) a stopped shared server starts in the background
    /// at once, so the sync's refresh finds it running and waits only for its load (TASK-0261). What the C# server
    /// measures is handed to the background measurer, whoever asked for the sync (TASK-0301).
    /// </summary>
    internal static async Task<ProjectSyncResult> RunAsync(
        ProjectLifecycle lifecycle,
        string directory,
        string mode,
        string since,
        CancellationToken cancellationToken,
        bool wake = false
    )
    {
        var location = await lifecycle.LocateAsync(directory, cancellationToken: cancellationToken);
        await using var providers = new SyncProviders(lifecycle, location);
        var registry = providers.Registry;
        var background = BackgroundMeasuring.Machine;
        if (wake)
        {
            Wake(registry, measured: background is not null);
        }

        var result = await new ProjectSynchronizer(
            lifecycle,
            providers: registry,
            inBackground: background is not null
        ).RunAsync(
            directory,
            new SyncOptions
            {
                Mode = mode,
                Since = since,
                Refreshers = registry.Providers().OfType<Core.Providers.IProviderRefresher>().ToArray(),
            },
            cancellationToken
        );
        if (wake)
        {
            // A quick sync ends before the woken server runs: it waits for the start (a broker listens within
            // seconds), not for the load, which the broker replays on its own.
            await registry
                .Started.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        var problem =
            result.Waits && background is not null
                ? await background.RequestAsync(
                    new MeasureRequest(result.Registration.Project.Id, result.Location.Root),
                    cancellationToken
                )
                : null;
        return problem is null ? result : result with { MeasuringProblem = problem };
    }

    /// <summary>
    /// Starts the stopped shared servers, except, when what they measure is left to the background measurer, those that
    /// measure: the measurer starts them when there is something to ask, one project at a time, and stops them, so that
    /// syncing every project leaves no server behind in each (TASK-0301).
    /// </summary>
    private static void Wake(Harness.Providers.Registry.ProviderRegistry registry, bool measured)
    {
        foreach (var provider in registry.Providers())
        {
            var measures =
                provider is Core.Providers.IComplexityProvider { ComplexitySource.Length: > 0 }
                || provider is Core.Providers.IMutationProvider { MutationsSource.Length: > 0 }
                || provider.Capabilities().Any(info => info.Capability is Core.Providers.Capabilities.ArchDeadCode);
            if (provider is Core.Providers.IProviderWake wake && !(measured && measures))
            {
                _ = wake.Wake();
            }
        }
    }

    private async Task PrintAsync(ProjectSyncResult result)
    {
        var registration = result.Registration;
        var tree = registration.Worktree;
        var head = Describe(tree);
        await output.WriteLineAsync($"Project   {registration.Project.Id}");
        await output.WriteLineAsync($"Worktree  {tree.Id} {tree.Path}");
        var suffix = result.Previous switch
        {
            null => "worktree newly registered",
            { } previous
                when previous.Branch != tree.Branch
                    || previous.Commit != tree.Commit
                    || previous.Detached != tree.Detached => "was " + Describe(previous),
            _ => "unchanged",
        };
        await output.WriteLineAsync($"Git       {head} ({suffix})");
        if (registration.Moved)
        {
            await output.WriteLineAsync($"Note      project moved from {registration.PreviousRoot}; location updated");
        }

        if (registration.Copied)
        {
            await output.WriteLineAsync(
                $"Note      copy of {registration.PreviousRoot}: new project id (copied from {registration.Project.CopiedFrom})"
            );
        }

        var dirty = result.State.Dirty ? $"dirty ({result.State.DirtyPaths} uncommitted path(s))" : "clean";
        await output.WriteLineAsync($"State     recorded {head}, working tree {dirty}");
        if (result.CoveredBy is not 0)
        {
            await output.WriteLineAsync(
                $"Files     already synced to this HEAD by a concurrent run (#{result.CoveredBy})"
            );
        }
        else if (result.Files is { } run)
        {
            await PrintFilesAsync(run);
        }

        foreach (var removed in result.Removed)
        {
            await output.WriteLineAsync($"Removed   worktree {removed.Id} {removed.Path} (its git directory is gone)");
        }

        foreach (var finding in result.Findings)
        {
            await PrintFindingsAsync(finding);
        }

        if (result.Knowledge is { } knowledge)
        {
            await PrintKnowledgeAsync(knowledge);
        }

        if (result.Metrics.Length > 0)
        {
            await output.WriteLineAsync($"Metrics   complexity {result.Metrics}");
        }

        if (result.SideEffects.Length > 0)
        {
            await output.WriteLineAsync($"Metrics   side effects {result.SideEffects}");
        }

        if (result.Charts.Length > 0)
        {
            await output.WriteLineAsync($"Charts    {result.Charts}");
        }

        if (result.MeasuringProblem.Length > 0)
        {
            await output.WriteLineAsync(
                "Metrics   the background measuring could not be started, the next sync tries again: "
                    + result.MeasuringProblem
            );
        }

        await output.WriteLineAsync("\nSynced.");
    }

    private async Task PrintKnowledgeAsync(Harness.Core.Memory.SharedKnowledgeMerge knowledge)
    {
        string[] parts =
        [
            .. new (int Count, string Label)[]
            {
                (knowledge.Added.Count, "added"),
                (knowledge.Updated.Count, "updated"),
                (knowledge.Linked.Count, "linked to an equal local memory"),
                (knowledge.Restored.Count, "back in the file"),
                (knowledge.Removed.Count, "removed from the file (see Knowledge › Inbox)"),
            }
                .Where(part => part.Count > 0)
                .Select(part => $"{part.Count} {part.Label}"),
        ];
        await output.WriteLineAsync(
            "Knowledge project knowledge " + (parts.Length is 0 ? "unchanged" : string.Join(", ", parts))
        );
        foreach (var problem in knowledge.Problems)
        {
            await output.WriteLineAsync(
                $"Problem   .harness/knowledge.toml{(problem.Line > 0 ? ":" + problem.Line : "")}: {problem.Message}"
            );
        }
    }

    private async Task PrintFindingsAsync(FindingSync finding)
    {
        var description = finding switch
        {
            { Error.Length: > 0 } => "not read (" + finding.Error + ")",
            { Kept: { } kept } => $"{kept}, unchanged ("
                + (finding.Where is "project" ? "nothing they depend on" : "no member")
                + " changed since they were taken)",
            { Result: { Found: 0, Snapshot: null or { Gone: 0 } } } => "none",
            { Result: { Snapshot: null } result } => $"{result.Found}, unchanged",
            { Result.Snapshot: { } snapshot } =>
                $"{snapshot.Found} ({snapshot.Added} new, {snapshot.Changed} changed, {snapshot.Gone} gone)",
            _ => "none",
        };
        await output.WriteLineAsync("Findings  " + finding.Where + ": " + description);
        if (finding.Result?.Review.Count is > 0)
        {
            await output.WriteLineAsync(
                $"          {finding.Result.Review.Count} marked by design grew and are back for review"
            );
        }
    }

    private async Task PrintFilesAsync(SyncRun run)
    {
        var mode = run.Mode switch
        {
            "full" when run.Reason.Length > 0 => "full (" + run.Reason + ")",
            _ when run.Base.Length > 0 => run.Mode + " from " + Short(run.Base),
            _ => run.Mode,
        };
        var files = run.Files;
        await output.WriteLineAsync(
            $"Files     {mode}: {files.Added.Count} added, {files.Changed.Count} changed, {files.Removed.Count} removed, {files.Unchanged} unchanged ({files.Hashed} read)"
        );
        var paths = files
            .Added.Select(path => "+ " + path)
            .Concat(files.Changed.Select(path => "~ " + path))
            .Concat(files.Removed.Select(path => "- " + path))
            .ToArray();
        foreach (var path in paths.Take(8))
        {
            await output.WriteLineAsync("          " + path);
        }

        if (paths.Length > 8)
        {
            await output.WriteLineAsync($"          ... and {paths.Length - 8} more");
        }

        foreach (var provider in run.Providers)
        {
            await output.WriteLineAsync(
                "Provider  "
                    + provider.Name
                    + ": "
                    + provider.Status.Replace('_', ' ')
                    + (provider.Detail.Length > 0 ? " — " + provider.Detail : "")
            );
        }
    }

    private static string Describe(Core.Projects.WorktreeIdentity tree) =>
        (tree.Detached, tree.Commit.Length) switch
        {
            (true, _) => "detached at " + Short(tree.Commit),
            (_, 0) => tree.Branch + " (no commits yet)",
            _ => tree.Branch + " at " + Short(tree.Commit),
        };

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];
}
