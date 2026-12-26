using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Harness.Core.Memory;
using Harness.Core.Projects;
using Harness.Core.Web;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Telemetry;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>
    /// The author's own knowledge for the project, at a project, path, subsystem or branch scope (a wider level is
    /// added on its own page); something similar already recorded is answered instead (needs_decision).
    /// </summary>
    private static JsonObject AddMemory(MemoryStore store, JsonObject body, string human, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "type", "content", "scope", "source_ref");
        var text = fields.Text("scope").Trim();
        var scope = MemoryScope.Parse(text.Length is 0 ? "project" : text);
        if (scope.Wider)
        {
            throw new UiRequestException(
                400,
                $"scope {text}: project, path:, subsystem: or branch: (a wider level is added on its own page)"
            );
        }

        var reference = fields.Text("source_ref").Trim();
        var result = store.Put(
            new()
            {
                Type = MemoryText.ParseType(fields.Text("type")),
                Content = fields.Text("content"),
                Scope = scope,
                Source = new("user", reference.Length is 0 ? "harness ui" : reference, human),
            },
            token
        );
        JsonObject view = new()
        {
            ["status"] = result.Status,
            ["similar"] = result.Similar.Count is 0
                ? null
                : UiJson.Node(result.Similar.Select(s => MemoryViews.Memory(s.Memory)).ToArray()),
        };
        if (result.Memory is not null)
        {
            view["memory"] = UiJson.Node(MemoryViews.Memory(result.Memory));
        }
        return view;
    }

    /// <summary>
    /// Developer telemetry on or off, as 'harness telemetry enable/disable': on needs the collector's endpoint (the
    /// last one is kept when none is given) and keeps the stored token when none is given for the same endpoint. The
    /// answer is the machine view, which never carries the token.
    /// </summary>
    private async Task<JsonNode?> SetTelemetryAsync(JsonObject body, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "enabled", "endpoint", "token");
        var export = new DeveloperExport(GlobalDirectory);
        var state = export.Load();
        if (fields.Flag("enabled"))
        {
            var endpoint = fields.Text("endpoint").Trim();
            endpoint = endpoint.Length is 0 ? state.Endpoint : endpoint;
            if (endpoint.Length is 0)
            {
                throw new UiRequestException(400, "the collector's endpoint is required");
            }
            var secret = fields.Text("token");
            DeveloperExport.Enable(
                state,
                endpoint,
                secret.Length is 0 && endpoint == state.Endpoint ? state.Token : secret
            );
        }
        else
        {
            state.Enabled = false;
        }
        await export.SaveAsync(state, token);
        return Machine();
    }

    /// <summary>
    /// Health's Fix it: the named check's fix as harness computes it now, run only when it is one of the harness
    /// commands a fix may run; {"sync": true} syncs a stale index. {"preview": true} runs a fix that changes a file
    /// with --dry-run, so the page shows the change before it is written. Answers {ok, message, output}.
    /// </summary>
    /// <summary>
    /// A written roslyn-config fix names the provider to restart when it has a shared server running: the servers keep
    /// the old settings until they are restarted (POST /api/tools/{name}/restart).
    /// </summary>
    private JsonObject WithRestart(JsonObject result, string root)
    {
        if (result["ok"]?.GetValue<bool>() is not true)
        {
            return result;
        }

        var loaded = ConfigurationLoader.LoadFiles(
            lifecycle.GlobalConfigurationPath,
            ConfigurationPaths.ProjectPath(root)
        );
        if (
            RoslynProviderCheck.Find(loaded.Value.Providers) is { } found
            && RoslynProviderFix.Running(lifecycle.GlobalConfigurationPath, found.Name, "").Count > 0
        )
        {
            result["restart"] = found.Name;
        }

        return result;
    }

    /// <summary>
    /// A workspace that still failed to load after the retry names its provider to restart when its shared server
    /// runs: a new server loads it from scratch at the next question or session.
    /// </summary>
    private JsonObject WithWorkspaceRestart(JsonObject result, string root)
    {
        if (result["ok"]?.GetValue<bool>() is true)
        {
            return result;
        }

        var loaded = ConfigurationLoader.LoadFiles(
            lifecycle.GlobalConfigurationPath,
            ConfigurationPaths.ProjectPath(root)
        );
        if (
            ProviderWorkspaceState
                .For(loaded, root, lifecycle.GlobalConfigurationPath)
                .FirstOrDefault(view => view.State is "failed")
                is { } failed
            && RoslynProviderFix.Running(lifecycle.GlobalConfigurationPath, failed.Provider, root).Count > 0
        )
        {
            result["restart"] = failed.Provider;
        }

        return result;
    }

    /// <summary>The project syncs harness ui runs now, by project root.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task<JsonObject>>> Syncing = new(PathIdentity.Comparer);

    /// <summary>
    /// One harness sync per project at a time: a request while one runs (another tab, the sidebar and the project page)
    /// joins it and gets its answer. The sync runs to its end even when a request waiting for it goes away.
    /// </summary>
    private static async Task<JsonObject> SyncOnceAsync(string root, CancellationToken token)
    {
        Lazy<Task<JsonObject>>? mine = null;
        mine = new(() => RunSyncAsync(root, () => Syncing.TryRemove(new(root, mine!))));
        var running = Syncing.GetOrAdd(root, mine);
        var result = await running.Value.WaitAsync(token);
        return result.DeepClone().AsObject();
    }

    private static async Task<JsonObject> RunSyncAsync(string root, Func<bool> done)
    {
        try
        {
            return await HarnessFix.RunAsync(root, ["sync"], CancellationToken.None);
        }
        finally
        {
            done();
        }
    }

    private async Task<JsonNode?> FixAsync(JsonObject project, JsonObject body, CancellationToken token)
    {
        RequirePresent(project);
        var fields = new UiWriteBody(body, "check", "sync", "preview");
        var root = UiProjectCatalog.Text(project, "root");
        if (fields.Flag("sync"))
        {
            return await SyncOnceAsync(root, token);
        }

        var name = fields.Text("check");
        var (_, checks) = await ChecksAsync(project, token);
        if (checks.FirstOrDefault(c => c.Name == name && HarnessFix.Fixable(c)) is not { Fix: { } fix } check)
        {
            throw new UiRequestException(400, $"no fix to run for {name}: it passes now, or its fix is yours to do");
        }

        var command = HarnessFix.Command(fix)!;
        if (!fields.Flag("preview"))
        {
            JsonObject result;
            try
            {
                result = await HarnessFix.RunAsync(root, command, token);
            }
            finally
            {
                if (name == CodebaseMemoryAutoIndex.Name)
                {
                    catalog.AutoIndex.Forget();
                }
            }

            return name switch
            {
                RoslynProviderCheck.Name => WithRestart(result, root),
                _ when name == ProviderWorkspaceView.Check => WithWorkspaceRestart(result, root),
                _ => result,
            };
        }

        return HarnessFix.Previewed(check)
            ? await HarnessFix.RunAsync(root, [.. command, "--dry-run"], token)
            : throw new UiRequestException(400, $"the fix for {name} changes no file to show first");
    }
}
