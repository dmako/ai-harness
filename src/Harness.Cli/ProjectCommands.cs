using System.Text.Json;
using System.Text.Json.Serialization;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Projects;
using Harness.Providers.Packs;
using Harness.Providers.Registry;

namespace Harness.Cli;

internal class ProjectSettings
{
    public string Project { get; init; } = ".";
}

internal sealed class InitSettings : ProjectSettings
{
    public bool DryRun { get; init; }
}

internal class InspectSettings : ProjectSettings
{
    public bool Json { get; init; }
}

internal sealed class StatusSettings : InspectSettings
{
    public int Syncs { get; init; }
}

internal sealed class DoctorSettings : InspectSettings
{
    public bool All { get; init; }

    /// <summary>The check whose fix to apply ('--fix roslyn-config'); empty runs the checks.</summary>
    public string Fix { get; init; } = "";

    public bool DryRun { get; init; }
}

internal static class ProjectOutput
{
    // Omit optional null members; required project/git/worktrees/clients nulls are added explicitly below.
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static async Task WriteStatusAsync(TextWriter output, ProjectInspection inspection)
    {
        var node = HarnessJson.SerializeToNode(inspection.Status(), JsonOptions)!.AsObject();
        foreach (
            var required in new[] { "project", "git", "worktrees", "clients" }.Where(required =>
                !node.ContainsKey(required)
            )
        )
        {
            node[required] = null;
        }

        await output.WriteLineAsync(node.ToJsonString(JsonOptions));
    }

    internal static object DoctorResult(IReadOnlyList<HealthCheck> checks, string? id = null, string? root = null) =>
        new JsonObjectMap
        {
            ["id"] = id,
            ["root"] = root,
            ["healthy"] = checks.All(check => check.Level != "fail"),
            ["failures"] = checks.Count(check => check.Level == "fail"),
            ["warnings"] = checks.Count(check => check.Level == "warn"),
            ["checks"] = checks,
        };
}

internal sealed class InitCommand(ProjectLifecycle lifecycle, TextWriter output)
{
    public async Task<int> ExecuteAsync(InitSettings settings, CancellationToken cancellationToken)
    {
        var result = await lifecycle.InitAsync(settings.Project, settings.DryRun, cancellationToken);
        var location = result.Location;
        await output.WriteLineAsync(
            $"{(result.DryRun ? "Would initialize" : "Initializing")} {location.Root} ({result.Head}):",
            CancellationToken.None
        );
        if (location.StateRoot != location.Root)
        {
            await output.WriteLineAsync(
                $"  (linked worktree: shared state lives in {location.StateRoot})",
                CancellationToken.None
            );
        }

        foreach (var action in result.Actions)
        {
            var relative = action.Path.Length == 0 ? "" : Path.GetRelativePath(location.Root, action.Path);
            var display =
                relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    ? action.Path
                    : relative;
            await output.WriteLineAsync($"  {action.Verb, -9} {display, -28} {action.Note}", CancellationToken.None);
        }

        await output.WriteLineAsync(CancellationToken.None);
        if (result.Registration is not { } registration)
        {
            await output.WriteLineAsync("Dry run: nothing was changed.", CancellationToken.None);
        }
        else
        {
            await output.WriteLineAsync(
                registration switch
                {
                    { Created: true } =>
                        $"Initialized project {registration.Project.Id} (worktree {registration.Worktree.Id}).",
                    { Copied: true } =>
                        $"This is a copy of the project at {registration.PreviousRoot}: assigned new project {registration.Project.Id} (copied from {registration.Project.CopiedFrom}).",
                    { Moved: true } =>
                        $"Project {registration.Project.Id} moved from {registration.PreviousRoot}; location updated.",
                    _ =>
                        $"Already initialized: project {registration.Project.Id} (worktree {registration.Worktree.Id}).",
                },
                CancellationToken.None
            );
        }

        return 0;
    }
}

internal sealed class StatusCommand(ProjectLifecycle lifecycle, TextWriter output)
{
    public async Task<int> ExecuteAsync(StatusSettings settings, CancellationToken cancellationToken)
    {
        var inspection = await lifecycle.InspectAsync(settings.Project, cancellationToken);
        if (settings.Json)
        {
            await ProjectOutput.WriteStatusAsync(output, inspection);
        }
        else
        {
            await output.WriteLineAsync(
                $"Project     {inspection.Project?.Id ?? "not initialized — run 'harness init'"}",
                CancellationToken.None
            );
            await output.WriteLineAsync($"Root        {inspection.Location.Root}", CancellationToken.None);
            if (inspection.Location.StateRoot != inspection.Location.Root)
            {
                await output.WriteLineAsync(
                    $"State root  {inspection.Location.StateRoot} (shared with linked worktrees)",
                    CancellationToken.None
                );
            }

            await output.WriteLineAsync(
                $"Git         {inspection.GitError ?? inspection.Head?.ToString()}",
                CancellationToken.None
            );
            await output.WriteLineAsync(
                $"Database    {inspection.Location.DatabasePath} ({(inspection.Location.Initialized ? $"schema {inspection.SchemaVersion}/19" : "not created")})",
                CancellationToken.None
            );
            if (inspection.Scm is { Status: not Harness.Scm.ScmResolutionStatus.NoScm } scm)
            {
                // how it was chosen, auto-detection included: several SCMs may serve one server
                var detected = scm is { Match: not null, Source: Harness.Scm.ScmChoiceSource.Automatic }
                    ? ", " + scm.Chosen()
                    : "";
                await output.WriteLineAsync($"SCM         {scm.Summary()}{detected}", CancellationToken.None);
            }
            if (inspection.ConfigurationError is not null || inspection.DatabaseError is not null)
            {
                await output.WriteLineAsync(
                    $"Error       {inspection.ConfigurationError ?? inspection.DatabaseError}",
                    CancellationToken.None
                );
            }
        }

        return inspection.GitError is null ? 0 : 1;
    }
}

internal sealed class DoctorCommand(
    ProjectLifecycle lifecycle,
    BuildInformation information,
    TextWriter output,
    Harness.Cli.Scm.ScmHttpOptions scmHttp
)
{
    private Harness.Infrastructure.Scm.ScmConfigurationFile ScmStore =>
        Harness.Infrastructure.Scm.ScmConfigurationFile.ForGlobal(lifecycle.GlobalConfigurationPath);

    public async Task<int> ExecuteAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Fix.Length > 0)
        {
            return await FixAsync(settings, cancellationToken);
        }

        List<object> results = [];
        var failed = false;
        if (settings.All)
        {
            // the machine's SCMs are tested once; each project adds whether its own project is reachable
            var (scmChecks, scmTests) = await Harness.Cli.Scm.ScmDoctor.MachineAsync(
                ScmStore,
                scmHttp.Handler,
                cancellationToken
            );
            var entries = lifecycle.Registry.Load()["projects"]!.AsArray();
            foreach (var entry in entries)
            {
                var root = entry!["root"]?.GetValue<string>() ?? "";
                var id = entry["id"]?.GetValue<string>() ?? "";
                List<HealthCheck> checks;
                if (Directory.Exists(root))
                {
                    var inspection = await lifecycle.InspectAsync(root, cancellationToken);
                    checks =
                    [
                        .. inspection.Checks(information.Version),
                        .. Harness.Cli.Hooks.HookCommandRunner.ClientHookChecks(
                            Harness.Infrastructure.Clients.ClientPaths.Current(),
                            inspection.Location.Root
                        ),
                    ];
                    if (await PackageSourcesAsync(inspection, cancellationToken) is { } packages)
                    {
                        checks.Add(packages);
                    }

                    if (inspection.Scm is { } scm && scmTests.Count > 0)
                    {
                        checks.Add(
                            await Harness.Cli.Scm.ScmDoctor.ProjectCheckAsync(
                                scm,
                                scmTests,
                                scmHttp.Handler,
                                cancellationToken
                            )
                        );
                    }
                }
                else
                {
                    checks =
                    [
                        new HealthCheck(
                            "project",
                            "fail",
                            "repository not found: " + root,
                            "restore it, or remove it from the registry"
                        ),
                    ];
                }

                failed |= checks.Any(check => check.Level == "fail");
                results.Add(ProjectOutput.DoctorResult(checks, id, root));
                if (!settings.Json)
                {
                    await output.WriteLineAsync($"{id}  {root}", CancellationToken.None);
                    await WriteChecksAsync(checks);
                }
            }

            failed |= scmChecks.Any(check => check.Level == "fail");
            if (settings.Json)
            {
                await output.WriteLineAsync(
                    HarnessJson.Serialize(
                        new JsonObjectMap { ["projects"] = results, ["scm"] = ProjectOutput.DoctorResult(scmChecks) },
                        ProjectOutput.JsonOptions
                    ),
                    CancellationToken.None
                );
            }
            else
            {
                await output.WriteLineAsync("SCM connections on this machine", CancellationToken.None);
                await WriteChecksAsync(scmChecks);
            }
        }
        else
        {
            var inspection = await lifecycle.InspectAsync(settings.Project, cancellationToken);
            List<HealthCheck> checks =
            [
                .. inspection.Checks(information.Version),
                .. Harness.Cli.Hooks.HookCommandRunner.ClientHookChecks(
                    Harness.Infrastructure.Clients.ClientPaths.Current(),
                    inspection.Location.Root
                ),
                .. await Harness.Cli.Scm.ScmDoctor.ChecksAsync(
                    ScmStore,
                    inspection.Scm,
                    scmHttp.Handler,
                    cancellationToken
                ),
            ];
            if (await PackageSourcesAsync(inspection, cancellationToken) is { } packages)
            {
                checks.Add(packages);
            }

            if (await NpmRegistriesAsync(inspection, cancellationToken) is { } registries)
            {
                checks.Add(registries);
            }

            if (await PubRegistryAsync(inspection, cancellationToken) is { } pub)
            {
                checks.Add(pub);
            }

            failed = checks.Any(check => check.Level == "fail");
            if (settings.Json)
            {
                await output.WriteLineAsync(
                    HarnessJson.Serialize(ProjectOutput.DoctorResult(checks), ProjectOutput.JsonOptions),
                    CancellationToken.None
                );
            }
            else
            {
                await WriteChecksAsync(checks);
            }
        }

        return failed ? 1 : 0;
    }

    /// <summary>Whether the repository's NuGet package sources can be read for upgrades and vulnerabilities.</summary>
    private async Task<HealthCheck?> PackageSourcesAsync(ProjectInspection inspection, CancellationToken token) =>
        inspection.GitError is null
            ? await Harness.Infrastructure.Architecture.PackageFeeds.PackageSourcesCheck.CheckAsync(
                inspection.Location.Root,
                lifecycle.GlobalConfigurationPath,
                lifecycle.NuGetUserFile,
                null,
                token
            )
            : null;

    /// <summary>Whether the npm registries of the repository's package folders can be read (TASK-0287).</summary>
    private async Task<HealthCheck?> NpmRegistriesAsync(ProjectInspection inspection, CancellationToken token) =>
        inspection.GitError is null
            ? await Harness.Infrastructure.Architecture.PackageFeeds.NpmRegistriesCheck.CheckAsync(
                inspection.Location.Root,
                lifecycle.GlobalConfigurationPath,
                null,
                null,
                null,
                token
            )
            : null;

    /// <summary>Whether pub.dev can be read, for a repository with a pubspec.yaml (TASK-0314).</summary>
    private async Task<HealthCheck?> PubRegistryAsync(ProjectInspection inspection, CancellationToken token) =>
        inspection.GitError is null
            ? await Harness.Infrastructure.Architecture.PackageFeeds.PubRegistryCheck.CheckAsync(
                inspection.Location.Root,
                lifecycle.GlobalConfigurationPath,
                null,
                token
            )
            : null;

    /// <summary>
    /// 'harness doctor --fix &lt;check&gt;': applies the fix harness can make itself, showing the change (only showing
    /// it with --dry-run): roslyn-config, which writes the proposed roslyn-backed-mcp settings, and workspace.
    /// </summary>
    private async Task<int> FixAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        if (settings.Fix == RoslynProviderCheck.Name)
        {
            return await RoslynFixAsync(settings, cancellationToken);
        }

        if (settings.Fix == ProviderWorkspaceView.Check)
        {
            return await WorkspaceFixAsync(settings, cancellationToken);
        }

        if (settings.Fix == CodebaseMemoryAutoIndex.Name)
        {
            return await AutoIndexFixAsync(settings, cancellationToken);
        }

        await output.WriteLineAsync(
            $"harness doctor --fix: no fix for '{settings.Fix}' (fixable: {RoslynProviderCheck.Name}, {ProviderWorkspaceView.Check}, {CodebaseMemoryAutoIndex.Name})",
            CancellationToken.None
        );
        return 2;
    }

    /// <summary>
    /// 'harness doctor --fix roslyn-config': the proposed roslyn-backed-mcp settings written into the provider's table,
    /// each with its old and new value, and the running shared servers to restart for them.
    /// </summary>
    private async Task<int> RoslynFixAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        var fix = await RoslynProviderFix.ApplyAsync(
            settings.Project,
            lifecycle.GlobalConfigurationPath,
            settings.DryRun,
            cancellationToken
        );
        if (settings.Json)
        {
            var json = new System.Text.Json.Nodes.JsonObject
            {
                ["path"] = fix.File.Path,
                ["changed"] = fix.File.Changed,
                ["ok"] = fix.File.Ok,
                ["message"] = fix.File.Message,
                ["provider"] = fix.Provider,
                ["changes"] = new System.Text.Json.Nodes.JsonArray([
                    .. fix.Applied.Select(finding =>
                        (System.Text.Json.Nodes.JsonNode)
                            new System.Text.Json.Nodes.JsonObject
                            {
                                ["key"] = finding.Key,
                                ["from"] = finding.Current,
                                ["to"] = finding.Proposed,
                                ["why"] = finding.Message,
                            }
                    ),
                ]),
                ["running"] = new System.Text.Json.Nodes.JsonArray([
                    .. fix.Running.Select(record => (System.Text.Json.Nodes.JsonNode)record.Key),
                ]),
            };
            await output.WriteLineAsync(json.ToJsonString(), CancellationToken.None);
            return fix.File.Ok ? 0 : 1;
        }

        foreach (var line in RoslynProviderFix.Report(fix))
        {
            await output.WriteLineAsync(line, CancellationToken.None);
        }

        if (fix.File.Changed && settings.DryRun)
        {
            await output.WriteLineAsync("Dry run: nothing was changed.", CancellationToken.None);
        }

        return fix.File.Ok ? 0 : 1;
    }

    /// <summary>
    /// 'harness doctor --fix codebase-memory-index': runs codebase-memory's 'config set auto_index true' (only
    /// showing it with --dry-run), so it indexes a repository on its own (TASK-0281).
    /// </summary>
    private async Task<int> AutoIndexFixAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        var fix = await CodebaseMemoryAutoIndex.ApplyAsync(
            settings.Project,
            lifecycle.GlobalConfigurationPath,
            settings.DryRun,
            cancellationToken
        );
        if (settings.Json)
        {
            var json = new System.Text.Json.Nodes.JsonObject
            {
                ["changed"] = fix.Changed,
                ["ok"] = fix.Ok,
                ["message"] = fix.Message,
                ["provider"] = fix.Provider,
            };
            await output.WriteLineAsync(json.ToJsonString(), CancellationToken.None);
            return fix.Ok ? 0 : 1;
        }

        await output.WriteLineAsync(fix.Message, CancellationToken.None);
        if (fix.Changed && settings.DryRun)
        {
            await output.WriteLineAsync("Dry run: nothing was changed.", CancellationToken.None);
        }

        return fix.Ok ? 0 : 1;
    }

    /// <summary>
    /// 'harness doctor --fix workspace': loads each provider's workspace again now, waiting up to 100 s (a shared
    /// server goes on loading after that), and says the state it is in then (TASK-0244).
    /// </summary>
    private async Task<int> WorkspaceFixAsync(DoctorSettings settings, CancellationToken cancellationToken)
    {
        var location = await lifecycle.LocateAsync(settings.Project, allowNonGit: true, cancellationToken);
        var loaded = location.Configuration;
        var views = ProviderWorkspaceState.For(loaded, location.Root, lifecycle.GlobalConfigurationPath);
        if (views.Count is 0)
        {
            await output.WriteLineAsync(
                "workspace: no provider loads a workspace for this repository",
                CancellationToken.None
            );
            return 0;
        }

        if (settings.DryRun)
        {
            foreach (var view in views)
            {
                await output.WriteLineAsync(
                    $"Would load the workspace of {view.Provider} again now (it is {view.State}).",
                    CancellationToken.None
                );
            }

            await output.WriteLineAsync("Dry run: nothing was changed.", CancellationToken.None);
            return 0;
        }

        var names = views.Select(view => view.Provider).ToHashSet(StringComparer.Ordinal);
        await using (
            var registry = ConfiguredProviders.Build(
                loaded.Value.Providers.Where(pair => names.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal),
                location.Root,
                new ProviderProcessFactory(),
                detectedLanguages: ProviderRouting.DetectLanguages(location.Root),
                observations: new ProviderObservations(
                    ProviderObservations.DirectoryFor(lifecycle.GlobalConfigurationPath)
                ),
                workspaces: new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(lifecycle.GlobalConfigurationPath))
            )
        )
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(100));
            foreach (var provider in registry.Providers().OfType<IProviderWarmup>())
            {
                try
                {
                    await provider.WarmAsync(limit.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await output.WriteLineAsync(
                        $"{provider.Name}: still loading after 100 s; a shared server goes on, harness doctor shows when it is done",
                        CancellationToken.None
                    );
                }
            }
        }

        var after = ProviderWorkspaceState.For(loaded, location.Root, lifecycle.GlobalConfigurationPath);
        foreach (var view in after)
        {
            await output.WriteLineAsync($"{view.Provider}: {view.State}: {view.Detail}", CancellationToken.None);
        }

        if (after.Any(view => view.State is "failed"))
        {
            return 1;
        }

        // the C# files that waited for this workspace are measured now, without another sync (TASK-0301)
        if (
            BackgroundMeasuring.Machine is { } background
            && await background.RequestAsync(location, cancellationToken) is { } problem
        )
        {
            await output.WriteLineAsync(
                "The background measuring could not be started, the next sync tries again: " + problem,
                CancellationToken.None
            );
        }

        return 0;
    }

    private async Task WriteChecksAsync(IReadOnlyList<HealthCheck> checks)
    {
        foreach (var check in checks)
        {
            await output.WriteLineAsync($"[{check.Level, -4}] {check.Name, -12} {check.Detail}");
            if (check.Fix is not null)
            {
                await output.WriteLineAsync($"                    fix: {check.Fix}");
            }
        }

        var failures = checks.Count(check => check.Level == "fail");
        var warnings = checks.Count(check => check.Level == "warn");
        await output.WriteLineAsync(
            failures == 0
                ? $"\nHealthy: 0 failures, {warnings} warning(s)."
                : $"\nUnhealthy: {failures} failure(s), {warnings} warning(s)."
        );
    }
}
