using System.Text.Json.Nodes;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Core.Telemetry;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Hooks;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Sync;
using Harness.Infrastructure.Telemetry;
using Harness.Infrastructure.Tools;
using Harness.Providers.Packs;
using Harness.Providers.Registry;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    private Harness.Providers.Mcp.ProjectNameMemo ProjectNames() =>
        new(Harness.Providers.Mcp.ProjectNameMemo.DirectoryFor(lifecycle.GlobalConfigurationPath));

    private async Task<JsonNode?> HealthAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        RequirePresent(project);
        var probe = request.Parameter("probe") is "1";
        if (probe)
        {
            Trusted(request, "probing providers");
        }
        var (inspection, checks) = await ChecksAsync(project, token);
        if (probe)
        {
            await using var providers = ConfiguredProviders.Build(
                inspection.Location.Configuration.Value.Providers,
                inspection.Location.Root,
                new ProviderProcessFactory(),
                builtInSearch: true,
                packages: BuiltInPackages.Factory(
                    lifecycle,
                    inspection.Location.Root,
                    inspection.Location.Configuration.Value
                ),
                projectNames: ProjectNames()
            );
            foreach (var provider in providers.Providers())
            {
                var health = await provider.HealthAsync(true, token);
                checks.RemoveAll(c => c.Name == provider.Name);
                checks.Add(
                    new(
                        provider.Name,
                        health.State switch
                        {
                            "ready" or "idle" => "ok",
                            // the provider works; only this repository is not in its index
                            "not_indexed" => "info",
                            "degraded" => "warn",
                            _ => "fail",
                        },
                        health.Detail ?? health.State,
                        health.Fix
                    )
                );
            }
        }
        return UiJson.Node(
            new JsonObjectMap
            {
                ["status"] = HealthStatus(project, inspection, token),
                ["checks"] = checks,
                ["healthy"] = !checks.Any(c => c.Level is "fail"),
                ["probed"] = probe,
                ["fixable"] = checks.Where(HarnessFix.Fixable).Select(c => c.Name).ToArray(),
                ["previewed"] = checks.Where(HarnessFix.Previewed).Select(c => c.Name).ToArray(),
                // the checks fixed on Machine › Tools (a removed pack still in use): Health links there
                ["machine_tools"] = inspection
                    .Location.Configuration.Value.Providers.Where(pair =>
                        pair.Value.Type is RemovedPacks.ProviderType && pair.Value.IsEnabled()
                    )
                    .Select(pair => pair.Key)
                    .Where(name => checks.Any(c => c.Name == name && c.Level is "fail"))
                    .ToArray(),
            }
        );
    }

    /// <summary>The project's checks without probing its providers, as Health shows them first.</summary>
    private async Task<(ProjectInspection Inspection, List<HealthCheck> Checks)> ChecksAsync(
        JsonObject project,
        CancellationToken token
    )
    {
        // auto_index as it is now, so a change made by hand shows; what is read here is what the list counts
        var inspection = await lifecycle.InspectAsync(
            UiProjectCatalog.Text(project, "root"),
            catalog.AutoIndex.ReadAsync,
            token
        );
        var checks = inspection.Checks(lifecycle.Version).ToList();
        checks.AddRange(ClientChecks(inspection.Location.Root));
        // a removed pack still in use is among the inspection's own checks (it fails there, for doctor too)
        foreach (
            var (name, provider) in inspection.Location.Configuration.Value.Providers.Where(pair =>
                pair.Value.Type is not SearchTools.ProviderType
                && !(pair.Value.Type is RemovedPacks.ProviderType && pair.Value.IsEnabled())
            )
        )
        {
            checks.Add(
                new(name, "ok", provider.IsEnabled() ? "configured: " + provider.Command + " (not probed)" : "disabled")
            );
        }
        return (inspection, checks);
    }

    /// <summary>
    /// The agents' configurations as checks. <paramref name="locate"/> finds the program of one harness is not set up
    /// in, along PATH by default: it only words a passing check, so the project list, which counts, leaves it out.
    /// </summary>
    internal static IReadOnlyList<HealthCheck> ClientChecks(string root, Func<string, string>? locate = null)
    {
        var clients = new ClientConfiguration(ClientPaths.Current());
        return clients
            .All.Select(client =>
            {
                var status = clients.Detect(client, root);
                if (status.Errors.Count > 0)
                {
                    return new HealthCheck(
                        client.Id,
                        "fail",
                        "unreadable config: " + status.Errors[0],
                        "fix the syntax in that file; harness will not modify a malformed client config"
                    );
                }
                if (!status.Configured)
                {
                    // not using a client is a choice, not a problem: a detected one is offered, a missing one noted
                    var found = locate is null ? MachineTools.Locate(client.Id) : locate(client.Id);
                    return new HealthCheck(
                        client.Id,
                        "ok",
                        found.Length > 0
                            ? client.Name
                                + " detected at "
                                + found
                                + "; harness is not set up in it: set it up from Machine › Tools or with harness install --client "
                                + client.Id
                            : client.Name + " not installed; harness is not set up in it",
                        null
                    );
                }
                if (status.Entries.FirstOrDefault(e => e.Problem.Length > 0) is { } broken)
                {
                    return new HealthCheck(
                        client.Id,
                        "fail",
                        broken.Scope + " scope in " + broken.ConfigPath + ": " + broken.Problem,
                        "correct the command path in " + broken.ConfigPath
                    );
                }
                return new HealthCheck(
                    client.Id,
                    "ok",
                    string.Join(
                        "; ",
                        status.Entries.Select(e => e.Scope + " scope: " + e.Command + " " + string.Join(' ', e.Args))
                    )
                );
            })
            .ToArray();
    }

    private static JsonObject HealthStatus(JsonObject project, ProjectInspection inspection, CancellationToken token)
    {
        var status = UiJson.Node(inspection.Status())!.AsObject();
        var clients = new ClientConfiguration(ClientPaths.Current());
        status["clients"] = UiJson.Node(
            clients
                .All.Select(client =>
                {
                    var detected = clients.Detect(client, inspection.Location.Root);
                    return new JsonObjectMap
                    {
                        ["client"] = client.Id,
                        ["configured"] = detected.Configured,
                        ["scopes"] = detected.Entries.Count is 0
                            ? null
                            : detected.Entries.Select(e => e.Scope).ToArray(),
                    };
                })
                .ToArray()
        );
        foreach (
            var section in new[]
            {
                status,
                status["project"] as JsonObject,
                status["config"] as JsonObject,
                status["database"] as JsonObject,
            }.OfType<JsonObject>()
        )
        {
            foreach (var key in section.Where(p => p.Value is null).Select(p => p.Key).ToArray())
            {
                section.Remove(key);
            }
        }
        if (project["live"]?["state"]?.GetValue<string>() is not "ok")
        {
            return status;
        }
        using var database = Open(project);
        var worktree = inspection.Worktrees.FirstOrDefault(w => w.Path == inspection.Location.Root);
        if (worktree is null)
        {
            return status;
        }
        var state = SyncStore.LoadState(database, worktree.Id);
        JsonObject sync = new() { ["runs"] = UiJson.Node(SyncStore.RecentRuns(database, worktree.Id, 10)) };
        var stale = project["live"]?["stale"]?.GetValue<string>() ?? "";
        if (stale.Length > 0)
        {
            sync["stale"] = stale;
        }
        if (state is not null)
        {
            sync["branch"] = state.Branch;
            sync["commit"] = state.Commit;
            sync["synced_at"] = UiJson.Node(state.SyncedAt);
        }
        token.ThrowIfCancellationRequested();
        status["sync"] = sync;
        return status;
    }

    private static void RequirePresent(JsonObject project)
    {
        if (project["live"]?["state"]?.GetValue<string>() is "missing")
        {
            throw new UiRequestException(409, project["live"]?["detail"]?.GetValue<string>() ?? "repository not found");
        }
    }

    private async Task<JsonNode?> ArchitectureAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        Trusted(request, "loading the architecture starts providers");
        RequirePresent(project);
        var root = UiProjectCatalog.Text(project, "root");
        var location = await lifecycle.LocateAsync(root, cancellationToken: token);
        await using var registry = ConfiguredProviders.Build(
            location.Configuration.Value.Providers,
            root,
            new ProviderProcessFactory(),
            projectNames: ProjectNames()
        );
        // at the deadline the overview answers with the providers that did, naming the others in its errors
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var stale = project["live"]?["stale"]?.GetValue<string>() ?? "";
        List<string> withheld = [];
        var result = await registry.OverviewAsync(
            name =>
            {
                if (stale.Contains("branch", StringComparison.Ordinal) && registry.IndexedProviders().Contains(name))
                {
                    withheld.Add(name);
                    return true;
                }
                return false;
            },
            deadline.Token
        );
        return UiJson.Node(
            new JsonObjectMap
            {
                ["structure"] = result.Structure,
                ["errors"] = result.Errors,
                ["withheld"] = withheld.Count is 0 ? null : withheld,
                ["stale"] = stale,
            }
        );
    }

    private static async Task<JsonNode?> CouplingAsync(JsonObject project, CancellationToken token)
    {
        RequirePresent(project);
        var root = UiProjectCatalog.Text(project, "root");
        // the partners are counted from the same Git history as the hotspots: no provider is started
        var repository = await GitRepository.DiscoverAsync(root, token);
        var history = await ChangeCoupling.HistoryAsync(repository, token);
        var hotspots = ChangeCoupling.Hotspots(history, root, 10, 3, token);
        var result = UiJson
            .Node(
                new JsonObjectMap
                {
                    ["hotspots"] = hotspots.Hotspots,
                    ["commits"] = hotspots.Commits,
                    ["window_days"] = 180,
                    ["errors"] = hotspots.Errors,
                }
            )!
            .AsObject();
        var changed = await repository.DirtyPathsAsync(token);
        if (changed.Count > 0)
        {
            var check = await ChangeCoupling.CheckAsync(history, null, root, changed, token);
            result["changed"] = UiJson.Node(changed);
            result["missing"] = UiJson.Node(check.Missing);
            result["errors"] = UiJson.Node(hotspots.Errors.Concat(check.Errors).ToArray());
        }
        return result;
    }

    private async Task<JsonNode?> ProvidersAsync(
        JsonObject project,
        HarnessDatabase database,
        UiReadRequest request,
        CancellationToken token
    )
    {
        var root = UiProjectCatalog.Text(project, "root");
        var location = await lifecycle.LocateAsync(root, cancellationToken: token);
        var configuration = location.Configuration.Value;
        var since = DateTimeOffset.UtcNow.AddDays(-Days(request));
        var store = new TelemetryStore(database);
        var metrics = store.Metrics(since);
        var trends = store.Trends(since, DateTimeOffset.UtcNow);
        var languages = ProviderRouting.DetectLanguages(root);
        // the roslyn-backed-mcp provider's settings against the repository, with Fix where harness proposes a value
        var roslyn = RoslynProviderFix.Check(location.Configuration, location.Root, lifecycle.GlobalConfigurationPath);
        // whether codebase-memory indexes a repository on its own (TASK-0281), with Fix to turn it on
        var autoIndex = await CodebaseMemoryAutoIndex.CheckAsync(
            configuration.Providers,
            catalog.AutoIndex.ReadAsync,
            token
        );
        var autoIndexProvider = CodebaseMemoryAutoIndex.Find(configuration.Providers)?.Name;
        // whether codebase-memory can start next to Codex's sandbox on Windows (TASK-0282); a warning outweighs auto_index
        var runtime = CodebaseMemoryRuntimeCheck.Check(configuration.Providers, RuntimeSecurity.Current, location.Root);
        if (runtime is { Level: not "ok" })
        {
            autoIndex = runtime;
        }
        // codebase-memory-mcp older than its newest release (TASK-0279): the version, the newer one, where to get it
        var release = autoIndexProvider is { } memory
            ? await CodebaseMemoryUpdate.CheckAsync(
                configuration.Providers,
                memory,
                null,
                lifecycle.GlobalConfigurationPath,
                token
            )
            : null;
        // providers whose calls in the last day mostly fail (TASK-0267), the rule doctor and provider_status share
        var degraded = store.Degraded(DateTimeOffset.UtcNow);
        var providers = Listed(configuration.Providers, languages)
            .Select(p =>
            {
                var view = ProviderView(p.Key, p.Value, languages);
                if (PackageTools.Find(p.Key) is { } package && PackageTools.BuiltIn(configuration.Providers, package))
                {
                    // harness ui shows the built-in package providers as one Packages card (TASK-0321)
                    view["ecosystem"] = package.Display;
                    if (configuration.Providers.GetValueOrDefault(p.Key) is not { Only.Length: > 0 })
                    {
                        view.Remove("only");
                    }
                }
                if (degraded.TryGetValue(p.Key, out var failing))
                {
                    view["degraded"] = new JsonObject
                    {
                        ["calls"] = failing.Calls,
                        ["failures"] = failing.Failures,
                        ["error"] = failing.Error,
                        ["error_count"] = failing.ErrorCount,
                        ["last_at"] = failing.LastAt,
                        ["detail"] = failing.Detail,
                    };
                }
                view["capabilities"] = ProviderCapabilities(p.Key, p.Value, metrics, trends);
                if (release is not null && p.Key == autoIndexProvider)
                {
                    view["update"] = UiJson.Node(CodebaseMemoryUpdate.View(release));
                }
                if (ProviderHealth(p.Key, roslyn, autoIndex, autoIndexProvider) is { } check)
                {
                    view["check"] = new JsonObject
                    {
                        ["name"] = check.Name,
                        ["level"] = check.Level,
                        ["detail"] = check.Detail,
                        ["fix"] = check.Fix,
                        ["fixable"] = HarnessFix.Previewed(check),
                    };
                }
                return view;
            })
            .ToList();
        return UiJson.Node(
            new JsonObjectMap
            {
                ["languages"] = languages,
                ["providers"] = providers.Count is 0 ? null : providers,
                ["architecture"] = ArchitectureProviders.Coverage(configuration),
            }
        );
    }

    private static JsonObject ProviderView(
        string name,
        ProviderConfiguration configured,
        IReadOnlyList<string> languages
    )
    {
        JsonObject view = new()
        {
            ["name"] = name,
            ["type"] = configured.Type,
            ["command"] = configured.Command,
            ["enabled"] = configured.IsEnabled(),
        };
        void Optional(string key, string value)
        {
            if (value.Length > 0)
            {
                view[key] = value;
            }
        }
        Optional("pack", configured.Pack);
        if (configured.Shared)
        {
            view["shared"] = true;
        }
        Optional(
            "inactive",
            configured switch
            {
                _ when !configured.IsEnabled() => "disabled",
                { Type: RemovedPacks.ProviderType } => RemovedPacks.Message(name, configured.Pack),
                _ => ProviderRouting.Inactive(configured.Languages, languages),
            }
        );
        if (configured.Languages.Length > 0)
        {
            view["languages"] = UiJson.Node(configured.Languages);
        }
        if (configured.Only.Length > 0)
        {
            view["only"] = UiJson.Node(configured.Only);
        }
        return view;
    }

    // The capabilities a provider declares (within its only list) or was seen answering, with their metrics and trend.
    private static JsonNode? ProviderCapabilities(
        string name,
        ProviderConfiguration configured,
        MetricsReport metrics,
        IReadOnlyList<ProviderTrend> trends
    )
    {
        var declared = configured.Capabilities.ToDictionary(p => p.Key, p => p.Value.Tool, StringComparer.Ordinal);
        foreach (var capability in configured.Only.Where(_ => configured.Type is not "mcp"))
        {
            declared.TryAdd(capability, "");
        }
        // the calls harness makes itself have their own place, in the provider's statistics
        var observed = metrics
            .Providers.Where(p => p.Provider == name && !ProviderCallResults.IsInternal(p.Capability))
            .ToDictionary(p => p.Capability, StringComparer.Ordinal);
        var capabilities = declared
            .Keys.Where(c => configured.Only.Length is 0 || configured.Only.Contains(c, StringComparer.Ordinal))
            .Concat(observed.Keys)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(capability =>
            {
                JsonObject item = new()
                {
                    ["capability"] = capability,
                    ["declared"] = declared.ContainsKey(capability),
                };
                if (declared.GetValueOrDefault(capability) is { Length: > 0 } tool)
                {
                    item["tool"] = tool;
                }
                if (observed.TryGetValue(capability, out var row))
                {
                    item["metrics"] = UiJson.Node(row);
                }
                if (trends.FirstOrDefault(t => t.Provider == name && t.Capability == capability) is { } trend)
                {
                    item["trend"] = UiJson.Node(trend);
                }
                return item;
            })
            .ToArray();
        return capabilities.Length is 0 ? null : UiJson.Node(capabilities);
    }

    private static HealthCheck? ProviderHealth(
        string name,
        RoslynCheck? roslyn,
        HealthCheck? autoIndex,
        string? autoIndexProvider
    )
    {
        if (roslyn is not null && roslyn.Provider == name)
        {
            return RoslynProviderFix.Health(roslyn);
        }

        return autoIndexProvider == name ? autoIndex : null;
    }

    /// <summary>
    /// The configured providers by name, with the built-in package providers among them where they serve (nuget in a
    /// C# repository, npm in a TypeScript/JavaScript one, pub in a Dart one, or any by its own table): their
    /// capabilities declared,
    /// as each offers them all.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, ProviderConfiguration>> Listed(
        Dictionary<string, ProviderConfiguration> configured,
        IReadOnlyList<string> languages
    )
    {
        var listed = configured.ToDictionary(StringComparer.Ordinal);
        foreach (var (provider, builtIn) in PackageTools.Serving(configured, languages))
        {
            listed[provider.Name] = builtIn with
            {
                Only = builtIn.Only.Length > 0 ? builtIn.Only : [.. provider.Offered],
            };
        }

        return listed.OrderBy(pair => pair.Key, StringComparer.Ordinal);
    }

    private static async Task<JsonNode?> HooksAsync(
        JsonObject project,
        HarnessDatabase database,
        CancellationToken token
    )
    {
        var root = UiProjectCatalog.Text(project, "root");
        JsonObject result = new() { ["git"] = new JsonArray(), ["clients"] = new JsonArray() };
        try
        {
            var hooks = await GitHooks.ForAsync(await GitRepository.DiscoverAsync(root, token), token);
            result["git_dir"] = hooks.DirectoryPath;
            result["git"] = UiJson.Node(
                hooks
                    .Status()
                    .Select(c => new JsonObjectMap
                    {
                        ["name"] = Path.GetFileName(c.Path),
                        ["installed"] = c.Action is "unchanged",
                    })
                    .ToArray()
            );
        }
        catch (Exception exception) when (ReadError(exception))
        {
            result["git_error"] = exception.Message;
        }
        var installed = false;
        foreach (var client in new[] { "claude-code", "codex" })
        {
            foreach (var target in ClientHookCleanup.Targets(ClientPaths.Current(), client, "all", root))
            {
                JsonObject item = new()
                {
                    ["client"] = client,
                    ["scope"] = target.Scope,
                    ["path"] = target.Path,
                };
                try
                {
                    var command = ClientHookCleanup.Installed(target.Path);
                    installed |= command.Length > 0;
                    if (command.Length > 0)
                    {
                        item["command"] = command;
                    }
                    if (ClientHookCleanup.Problem(target.Path, client) is { Length: > 0 } problem)
                    {
                        item["problem"] = problem;
                    }
                    if (
                        client is "claude-code"
                        && ClientHookCleanup.Installed(target.Path, "session") is { Length: > 0 } session
                    )
                    {
                        item["session"] = session;
                    }
                }
                catch (Exception exception) when (ReadError(exception))
                {
                    item["error"] = exception.Message;
                }
                result["clients"]!.AsArray().Add((JsonNode)item);
            }
        }
        var events = new TelemetryStore(database).Metrics(DateTimeOffset.UtcNow.AddDays(-7)).Hooks;
        result["events"] = UiJson.Node(events);
        if (installed && events.Events is 0)
        {
            result["note"] =
                "A client hook is installed but recorded no event in 7 days: it may not run. Start an agent session with HARNESS_HOOK_DEBUG=1 in its environment and look at the hook's output (Claude Code: verbose mode, ctrl+o): no output means the command does not run, a message says why the event was dropped.";
        }
        return result;
    }

    /// <summary>
    /// The workspace the shared server holds, as its provider last recorded it for the server's repository (TASK-0244);
    /// null for a provider that records none.
    /// </summary>
    private JsonObject? Workspace(Harness.Infrastructure.Processes.Shared.SharedServerRecord record)
    {
        var recorded = new Core.Providers.ProviderWorkspaces(
            Core.Providers.ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath)
        ).Read(record.Provider, record.Root);
        if (recorded is null)
        {
            return null;
        }

        var view = ProviderWorkspaceState.Describe(record.Provider, recorded, record.Holds);
        return new JsonObject
        {
            ["state"] = view.State,
            ["level"] = view.Level,
            ["detail"] = view.Detail,
        };
    }

    /// <summary>
    /// The machine's or one project's shared provider servers (TASK-0232), and the shared providers with none running
    /// that Start can start (TASK-0264).
    /// </summary>
    private async Task<JsonNode?> SharedServersAsync(
        UiReadRequest request,
        IReadOnlyList<JsonObject> projects,
        CancellationToken token
    )
    {
        var only = request.Parameter("project") is { Length: > 0 } id ? id : null;
        List<JsonObject> result = [];
        var running = SharedServerListing.Files(lifecycle.GlobalConfigurationPath).Running();
        foreach (var record in running)
        {
            var project = ProjectOf(projects, record.Root);
            if (only is not null && only != ProjectId(project))
            {
                continue;
            }
            var state = SharedServerListing.State(record);
            JsonObject view = new()
            {
                ["id"] = record.Key,
                ["root"] = record.Root,
                ["provider"] = record.Provider,
                ["state"] = state,
                ["ready"] = state is "ready",
                ["summary"] = SharedServerListing.Summary(record),
            };
            if (Workspace(record) is { } workspace)
            {
                view["workspace"] = workspace;
            }

            result.Add(WithProject(view, project));
        }
        result.AddRange(
            await StoppedServersAsync(projects.Where(p => only is null || ProjectId(p) == only), running, token)
        );
        return UiJson.Node(new JsonObjectMap { ["servers"] = result });
    }

    private static JsonObject? ProjectOf(IEnumerable<JsonObject> projects, string root) =>
        projects.FirstOrDefault(p =>
            PathIdentity.Comparer.Equals(
                GitRepository.PhysicalPath(UiProjectCatalog.Text(p, "root")),
                GitRepository.PhysicalPath(root)
            )
        );

    private static string ProjectId(JsonObject? project) => project is null ? "" : UiProjectCatalog.Text(project, "id");

    private static JsonObject WithProject(JsonObject view, JsonObject? project)
    {
        if (project is not null)
        {
            view["project_id"] = UiProjectCatalog.Text(project, "id");
            view["project_name"] = UiProjectCatalog.Text(project, "name");
        }
        return view;
    }
}
