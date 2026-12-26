using System.Text.Json.Nodes;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Core.Web;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Providers.Packs;

namespace Harness.Cli.Ui;

/// <summary>
/// Start for a shared provider server that is not running (TASK-0264): stopped after <c>idle_minutes</c>, never
/// started, or stopped by hand. The C# sessions list it as stopped, Start wakes it the way a sync or an MCP call does
/// (<see cref="IProviderWake"/>, TASK-0261) and harness ui keeps that provider until its wake ends, so the load runs
/// to its end while the request has long answered.
/// </summary>
internal sealed partial class UiReadService
{
    /// <summary>A start harness ui made: under way, or failed when its server never ran.</summary>
    private sealed class SharedStart(DateTimeOffset at)
    {
        public DateTimeOffset At { get; } = at;
        public volatile string? Failure;
    }

    /// <summary>The starts made by this harness ui, by provider and repository.</summary>
    private static readonly Dictionary<string, SharedStart> Starts = new(PathIdentity.Comparer);

    private static string StartKey(string provider, string root) => provider + "\n" + GitRepository.PhysicalPath(root);

    private static bool RunsFor(IReadOnlyList<SharedServerRecord> running, string provider, string root) =>
        running.Any(record =>
            record.Provider == provider
            && PathIdentity.Comparer.Equals(GitRepository.PhysicalPath(record.Root), GitRepository.PhysicalPath(root))
        );

    /// <summary>
    /// The rows of the shared providers with no running server: stopped (Start), starting, or failed to start (Start
    /// again), for the readable projects listed.
    /// </summary>
    private async Task<List<JsonObject>> StoppedServersAsync(
        IEnumerable<JsonObject> projects,
        IReadOnlyList<SharedServerRecord> running,
        CancellationToken token
    )
    {
        List<JsonObject> rows = [];
        foreach (var project in projects.Where(p => p["live"]?["state"]?.GetValue<string>() is "ok"))
        {
            var root = UiProjectCatalog.Text(project, "root");
            IReadOnlyDictionary<string, ProviderConfiguration> providers;
            try
            {
                providers = (await lifecycle.LocateAsync(root, cancellationToken: token)).Configuration.Value.Providers;
            }
            catch (Exception error) when (ReadError(error) || error is ArgumentException)
            {
                continue;
            }

            foreach (var (name, provider) in providers.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!ProviderWorkspaceState.Startable(provider, root) || RunsFor(running, name, root))
                {
                    continue;
                }

                rows.Add(WithProject(StoppedRow(name, root, ProjectId(project)), project));
            }
        }

        return rows;
    }

    private static JsonObject StoppedRow(string provider, string root, string projectId)
    {
        SharedStart? start;
        lock (Starts)
        {
            start = Starts.GetValueOrDefault(StartKey(provider, root));
        }

        var failure = start?.Failure;
        var (state, summary) = (start, failure) switch
        {
            (null, _) => ("stopped", "stopped, idle: Start loads its workspace now or the first C# question does"),
            (_, null) => ("starting", "starting"),
            _ => ("failed", "failed to start"),
        };
        JsonObject row = new()
        {
            ["id"] = "stopped:" + projectId + ":" + provider,
            ["root"] = root,
            ["provider"] = provider,
            ["state"] = state,
            ["ready"] = false,
            ["summary"] = summary,
            ["startable"] = state is not "starting",
        };
        if (failure is not null)
        {
            row["workspace"] = new JsonObject
            {
                ["state"] = "failed",
                ["level"] = "warn",
                ["detail"] = failure,
            };
        }

        return row;
    }

    /// <summary>
    /// POST /api/shared-servers/start {project, provider}: wakes the provider's shared server for the project in the
    /// background and answers at once; a server that runs or is starting is left alone.
    /// </summary>
    private async Task<JsonNode?> StartSharedServerAsync(UiWriteBody fields, CancellationToken token)
    {
        var name = fields.Text("provider");
        var project = await catalog.FindAsync(fields.Text("project"), token);
        RequirePresent(project);
        var root = UiProjectCatalog.Text(project, "root");
        var location = await lifecycle.LocateAsync(root, cancellationToken: token);
        if (
            !location.Configuration.Value.Providers.TryGetValue(name, out var provider)
            || !ProviderWorkspaceState.Startable(provider, location.Root)
        )
        {
            throw new UiRequestException(400, "no shared provider " + name + " to start for this project");
        }

        var key = StartKey(name, location.Root);
        var running = SharedServerListing.Files(lifecycle.GlobalConfigurationPath).Running();
        SharedStart start = new(DateTimeOffset.UtcNow);
        lock (Starts)
        {
            if (RunsFor(running, name, location.Root))
            {
                Starts.Remove(key);
                return Started(false, "running");
            }

            if (Starts.TryGetValue(key, out var under) && under.Failure is null)
            {
                return Started(false, "starting");
            }

            Starts[key] = start;
        }

        var registry = ConfiguredProviders.Build(
            new Dictionary<string, ProviderConfiguration>(StringComparer.Ordinal) { [name] = provider },
            location.Root,
            new ProviderProcessFactory(),
            observations: new ProviderObservations(
                ProviderObservations.DirectoryFor(lifecycle.GlobalConfigurationPath)
            ),
            workspaces: new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath))
        );
        if (!registry.Wake())
        {
            await registry.DisposeAsync();
            lock (Starts)
            {
                Starts.Remove(key);
            }

            return Started(false, "running");
        }

        _ = FinishStartAsync(registry, name, location.Root, key, start);
        return Started(true, "starting");
    }

    private static JsonObject Started(bool started, string state) =>
        new JsonObject { ["started"] = started, ["state"] = state };

    /// <summary>
    /// Keeps the woken provider until its wake ends (the load included, at most 30 minutes), then forgets the start,
    /// or keeps it as failed with the recorded reason when the server never ran.
    /// </summary>
    private async Task FinishStartAsync(
        Harness.Providers.Registry.ProviderRegistry registry,
        string name,
        string root,
        string key,
        SharedStart start
    )
    {
        try
        {
            await registry
                .Waking.WaitAsync(TimeSpan.FromMinutes(30))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        finally
        {
            await registry.DisposeAsync().ConfigureAwait(false);
        }

        var running = RunsFor(SharedServerListing.Files(lifecycle.GlobalConfigurationPath).Running(), name, root);
        var recorded = new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath)).Read(
            name,
            root
        );
        if (running && recorded is not { State: "failed" })
        {
            await MeasureLoadedAsync(root).ConfigureAwait(false);
        }

        lock (Starts)
        {
            if (Starts.GetValueOrDefault(key) != start)
            {
                return;
            }

            if (running)
            {
                Starts.Remove(key);
                return;
            }

            start.Failure =
                recorded is { State: "failed" } && recorded.At >= start.At.AddSeconds(-1)
                    ? recorded.Detail
                    : "the server did not start";
        }
    }
}
