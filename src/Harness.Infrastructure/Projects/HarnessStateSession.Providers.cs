using System.Text.Json;
using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Infrastructure.Git;
using Microsoft.Data.Sqlite;

namespace Harness.Infrastructure.Projects;

public sealed partial class HarnessStateSession
{
    public async Task<ProviderProjectSnapshot> ReadProviderProjectAsync(CancellationToken cancellationToken)
    {
        var snapshot = new ProviderProjectSnapshot(location.Root);
        GitHead? head = null;
        if (location.Repository is { } repository)
        {
            try
            {
                head = await repository.ReadHeadAsync(cancellationToken).ConfigureAwait(false);
                snapshot = snapshot with { Branch = head.Branch, Commit = head.Commit };
            }
            catch (Exception error) when (error is IOException or InvalidDataException)
            { /* Overview retains available identity when Git cannot report HEAD. */
            }
        }
        if (!File.Exists(location.DatabasePath))
        {
            return snapshot;
        }

        try
        {
            var database = await DatabaseAsync(cancellationToken).ConfigureAwait(false);
            if (_registration is { } registration)
            {
                var sync = ReadSync(
                    database,
                    registration.Worktree.Id,
                    head,
                    out var crossBranch,
                    includeRecentRuns: false
                );
                snapshot = snapshot with
                {
                    ProjectId = registration.Project.Id,
                    Stale = sync.GetValueOrDefault("stale") as string ?? "",
                    CrossBranch = crossBranch,
                };
            }
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
        { /* Reading a facade must not initialize or require project state. */
        }
        return snapshot;
    }

    /// <summary>
    /// The provider's settings against the repository, when harness checks them (roslyn-backed-mcp, TASK-0243) and
    /// something is off: what an agent sees before a question fails, with the fix the user can run.
    /// </summary>
    /// <summary>
    /// The provider's workspace for this repository (TASK-0244): its state, the server's readiness verdict, project
    /// and error counts and how long it took, so an agent knows whether its C# answers can be trusted yet.
    /// </summary>
    private JsonElement? WorkspaceOf(string provider)
    {
        if (globalConfigurationPath is null)
        {
            return null;
        }

        if (
            ProviderWorkspaceState
                .For(location.Configuration, location.Root, globalConfigurationPath)
                .FirstOrDefault(view => view.Provider == provider)
            is not { } view
        )
        {
            return null;
        }

        return HarnessJson.SerializeToElement(
            new JsonObjectMap
            {
                ["state"] = view.State,
                ["level"] = view.Level,
                ["detail"] = view.Detail,
                ["verdict"] = view.Recorded?.Verdict ?? "",
                ["projects"] = view.Recorded?.Projects ?? 0,
                ["errors"] = view.Recorded?.Errors ?? 0,
                ["load_ms"] = view.Recorded?.Ms ?? 0,
                ["fix"] = view.State is "failed" ? ProviderWorkspaceView.Retry : null,
            }
        );
    }

    private JsonElement? SettingsCheck(string provider)
    {
        if (globalConfigurationPath is null)
        {
            return null;
        }

        try
        {
            if (
                RoslynProviderFix.Check(location.Configuration, location.Root, globalConfigurationPath) is not { } check
                || check.Provider != provider
                || check.Findings.Count is 0
            )
            {
                return null;
            }

            return HarnessJson.SerializeToElement(
                new JsonObjectMap
                {
                    ["level"] = check.Level,
                    ["detail"] = check.Detail,
                    ["fix"] = check.Fix,
                    ["findings"] = check
                        .Findings.Select(finding => new JsonObjectMap
                        {
                            ["id"] = finding.Id,
                            ["level"] = finding.Level,
                            ["setting"] = finding.Key,
                            ["value"] = finding.Current,
                            ["proposed"] = finding.Proposed,
                            ["message"] = finding.Message,
                        })
                        .ToArray(),
                }
            );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// While codebase-memory's auto_index is off (TASK-0281): why a repository nobody indexed by hand has no graph,
    /// with the fix the user can run. Null when it is on, or the provider or its executable is not there.
    /// </summary>
    private async Task<JsonElement?> AutoIndexCheckAsync(string provider, CancellationToken cancellationToken)
    {
        if (
            CodebaseMemoryAutoIndex.Find(location.Configuration.Value.Providers) is not { } found
            || found.Name != provider
            || await CodebaseMemoryAutoIndex.ReadAsync(found.Provider, cancellationToken).ConfigureAwait(false)
                is not AutoIndexState.Off
            || CodebaseMemoryAutoIndex.Health(found.Name, AutoIndexState.Off) is not { } check
        )
        {
            return null;
        }

        return HarnessJson.SerializeToElement(
            new JsonObjectMap
            {
                ["level"] = check.Level,
                ["detail"] = check.Detail,
                ["fix"] = check.Fix,
                ["findings"] = new[]
                {
                    new JsonObjectMap
                    {
                        ["id"] = "auto-index",
                        ["level"] = check.Level,
                        ["setting"] = CodebaseMemoryAutoIndex.Setting,
                        ["value"] = "false",
                        ["proposed"] = "true",
                        ["message"] = check.Detail,
                    },
                },
            }
        );
    }

    /// <summary>
    /// While codebase-memory cannot start next to Codex's sandbox on Windows (TASK-0282): why, with the steps the user
    /// takes (harness has no fix for it). Null when it can, or the check does not apply.
    /// </summary>
    private JsonElement? RuntimeCheck(string provider) => RuntimeCheck(provider, RuntimeSecurity.Current);

    internal JsonElement? RuntimeCheck(string provider, IRuntimeSecurity security)
    {
        if (
            CodebaseMemoryAutoIndex.Find(location.Configuration.Value.Providers) is not { } found
            || found.Name != provider
            || CodebaseMemoryRuntimeCheck.Check(location.Configuration.Value.Providers, security, location.Root)
                is not { Level: not "ok" } check
        )
        {
            return null;
        }

        return HarnessJson.SerializeToElement(
            new JsonObjectMap
            {
                ["level"] = check.Level,
                ["detail"] = check.Detail,
                ["fix"] = check.Fix,
                ["findings"] = new[]
                {
                    new JsonObjectMap
                    {
                        ["id"] = "runtime-dir",
                        ["level"] = check.Level,
                        ["setting"] = CodebaseMemoryRuntime.Variable,
                        ["value"] = found.Provider.Env.GetValueOrDefault(CodebaseMemoryRuntime.Variable)
                            ?? security.Environment(CodebaseMemoryRuntime.Variable)
                            ?? "",
                        ["proposed"] = CodebaseMemoryRuntime.Suggested,
                        ["message"] = check.Detail,
                    },
                },
            }
        );
    }

    public async Task<JsonElement?> ReadProviderUpdateAsync(
        string provider,
        string serverVersion,
        CancellationToken cancellationToken
    )
    {
        if (globalConfigurationPath is null)
        {
            return null;
        }

        var release = await CodebaseMemoryUpdate
            .CheckAsync(
                location.Configuration.Value.Providers,
                provider,
                serverVersion,
                globalConfigurationPath,
                cancellationToken
            )
            .ConfigureAwait(false);
        return release is null ? null : HarnessJson.SerializeToElement(CodebaseMemoryUpdate.View(release));
    }

    public async Task<IReadOnlyDictionary<string, JsonElement>> ReadProviderStatisticsAsync(
        string provider,
        CancellationToken cancellationToken
    )
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (SettingsCheck(provider) is { } configuration)
        {
            result["configuration"] = configuration;
        }
        else if (RuntimeCheck(provider) is { } runtimeDir)
        {
            result["configuration"] = runtimeDir;
        }
        else if (await AutoIndexCheckAsync(provider, cancellationToken).ConfigureAwait(false) is { } autoIndex)
        {
            result["configuration"] = autoIndex;
        }

        if (WorkspaceOf(provider) is { } workspace)
        {
            result["workspace"] = workspace;
        }

        if (!File.Exists(location.DatabasePath))
        {
            return result;
        }

        try
        {
            var database = await DatabaseAsync(cancellationToken).ConfigureAwait(false);
            using var connection = database.OpenConnection();
            using var command = connection.CreateCommand();
            // what harness did not ask is counted on its own: it is no call, so it has no error or duration (TASK-0324)
            command.CommandText = """
                SELECT COUNT(*) FILTER (WHERE result <> 'skipped'), COUNT(error) FILTER (WHERE result <> 'skipped'),
                    AVG(duration_ms) FILTER (WHERE result <> 'skipped'), AVG(response_bytes) FILTER (WHERE result <> 'skipped'),
                    MAX(at) FILTER (WHERE result <> 'skipped'), COUNT(*) FILTER (WHERE result = 'skipped')
                FROM provider_calls WHERE provider=$provider AND at >= $since AND capability NOT LIKE 'harness:registry.%'
                """;
            command.Parameters.AddWithValue("$provider", provider);
            command.Parameters.AddWithValue(
                "$since",
                DateTimeOffset
                    .UtcNow.AddDays(-1)
                    .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            );
            using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var stats = new Dictionary<string, object?>
                {
                    ["calls"] = reader.GetInt32(0),
                    ["errors"] = reader.GetInt32(1),
                    ["skipped"] = reader.GetInt32(5),
                    ["avg_ms"] = reader.IsDBNull(2) ? 0 : reader.GetDouble(2),
                    ["avg_bytes"] = reader.IsDBNull(3) ? 0 : reader.GetDouble(3),
                };
                if (!reader.IsDBNull(4))
                {
                    stats["last_call_at"] = reader.GetString(4);
                }

                result["recent_24h"] = HarnessJson.SerializeToElement(stats);
            }
            if (
                new Telemetry.TelemetryStore(database)
                    .Degraded(DateTimeOffset.UtcNow, provider)
                    .GetValueOrDefault(provider) is
                { } degraded
            )
            {
                result["degraded"] = HarnessJson.SerializeToElement(
                    new JsonObjectMap
                    {
                        ["calls"] = degraded.Calls,
                        ["failures"] = degraded.Failures,
                        ["error"] = degraded.Error,
                        ["error_count"] = degraded.ErrorCount,
                        ["last_at"] = degraded.LastAt,
                        ["detail"] = degraded.Detail,
                    }
                );
            }
            command.Parameters.Clear();
            command.CommandText = """
                SELECT COUNT(DISTINCT CASE WHEN EXISTS (SELECT 1 FROM context_units h WHERE h.call_id=o.call_id AND h.provider=$provider AND h.path=o.path) THEN CAST(o.call_id AS TEXT)||':'||o.path END), COUNT(DISTINCT CAST(o.call_id AS TEXT)||':'||o.path)
                FROM context_outcomes o JOIN context_calls c ON c.id=o.call_id
                WHERE c.at >= $since AND EXISTS (SELECT 1 FROM context_units u WHERE u.call_id=c.id AND u.provider=$provider)
                """;
            command.Parameters.AddWithValue("$provider", provider);
            command.Parameters.AddWithValue(
                "$since",
                DateTimeOffset
                    .UtcNow.AddDays(-30)
                    .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            );
            using var hits = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await hits.ReadAsync(cancellationToken).ConfigureAwait(false);
            var changed = hits.GetInt32(1);
            if (changed > 0)
            {
                result["context_30d"] = HarnessJson.SerializeToElement(
                    new JsonObjectMap
                    {
                        ["hits"] = hits.GetInt32(0),
                        ["changed"] = changed,
                        ["hit_rate"] = Math.Truncate((double)hits.GetInt32(0) / changed * 100) / 100,
                    }
                );
            }
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or SqliteException or UnauthorizedAccessException)
        { /* Optional observations must not prevent health diagnostics. */
        }
        return result;
    }

    public async Task<IReadOnlyList<string>> ReadPackageEcosystemsAsync(
        string package,
        CancellationToken cancellationToken
    ) =>
        Architecture.PackageFeeds.RepositoryPackages.Ecosystems(
            await Architecture
                .PackageFeeds.RepositoryPackages.InventoryAsync(location.Root, cancellationToken)
                .ConfigureAwait(false),
            package
        );

    public Task<string> ReadWithheldPackageAsync(
        string name,
        string ecosystem,
        bool search,
        CancellationToken cancellationToken
    ) =>
        Architecture.PackageFeeds.RepositoryPackages.WithheldAsync(
            location.Root,
            name,
            ecosystem,
            search,
            cancellationToken
        );

    public async Task<Core.Architecture.ComplexityMetricsStatus?> ReadComplexityMetricsAsync(
        CancellationToken cancellationToken
    )
    {
        if (!location.Configuration.Value.Architecture.Complexity.Metrics.Enabled)
        {
            return null;
        }

        var snapshot = await ReadProviderProjectAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot.ProjectId.Length is 0)
        {
            return new("idle", "the project is not registered yet; run 'harness init'");
        }

        var global = globalConfigurationPath ?? Configuration.ConfigurationPaths.GlobalPath();
        var store = Architecture.Metrics.ComplexityStore.For(global, snapshot.ProjectId);
        return !Architecture.ArchitectureProviders.MeasuresComplexity(location.Configuration.Value, store)
            ? null
            : store.Status(Architecture.Measuring.MeasureQueue.For(global).State(snapshot.ProjectId));
    }
}
