using System.IO.Enumeration;
using System.Text.Json;
using Harness.Core.Projects;
using Harness.Core.Providers;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

/// <summary>
/// The workspace a load step opens in the server (TASK-0244): loaded in the background when a session starts, reloaded
/// by a sync when the solution or project files changed, closed when harness no longer needs it, and its state and
/// readiness written for harness doctor, harness ui and provider_status.
/// </summary>
public partial class GenericMcpProvider
{
    private readonly CancellationTokenSource _lifetime = new();
    private int _readinessDue;
    private int _warmed;

    /// <summary>Where the workspace's state is written; none when null.</summary>
    public ProviderWorkspaces? Workspaces { get; init; }

    /// <summary>
    /// Opens the load step's workspace now, so the first question does not wait for it, and asks its readiness. A
    /// failure is recorded, and the first question reports it again.
    /// </summary>
    public async Task WarmAsync(CancellationToken cancellationToken = default)
    {
        if (_configuration.Load is not { } load)
        {
            return;
        }

        Volatile.Write(ref _warmed, 1);
        try
        {
            _ = await LoadAsync(load, cancellationToken).ConfigureAwait(false);
            await ReadinessAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Recorded as failed by the load; the question that needs it gets the error.
        }
    }

    /// <summary>
    /// A warmed provider (an agent session's) whose server process was replaced loads again in the background, as
    /// when the session started, instead of leaving the load to the next question. A failure is recorded by the load.
    /// </summary>
    private void LoadOnRestart(McpProcessClient client)
    {
        if (Volatile.Read(ref _warmed) is 0 || _configuration.Load is not { } load)
        {
            return;
        }

        CancellationToken token;
        try
        {
            token = _lifetime.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        _ = Task.Run(
            async () =>
            {
                try
                {
                    if (Volatile.Read(ref _loaded) is { } loaded && ReferenceEquals(loaded.Client, client))
                    {
                        return;
                    }

                    _ = await LoadAsync(load, token).ConfigureAwait(false);
                    ReadinessInBackground();
                }
                catch (Exception)
                {
                    // Recorded as failed by the load, or the provider is gone; the next question asks again.
                }
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// A probe's answer for a shared server whose broker does not run: idle, not started, since a probe only asks for
    /// its tools and would leave a server without its workspace. Null when the server runs or is not shared.
    /// </summary>
    private ProviderHealth? StoppedSharedServer()
    {
        if (
            _shared is null
            || _factory is not ISharedServerProbe { Shares: true } probe
            || probe.IsRunning(_shared.Key)
        )
        {
            return null;
        }

        return new(
            "idle",
            "the shared server is not running (it stops after "
                + Duration(_shared.Idle)
                + " without a call); it starts, and loads the workspace, on the next question"
        );
    }

    private static string Duration(TimeSpan span) =>
        span switch
        {
            { TotalHours: >= 1 } => Number(span.TotalHours) + " h",
            { TotalMinutes: >= 1 } => Number(span.TotalMinutes) + " min",
            _ => Number(span.TotalSeconds) + " s",
        };

    private static string Number(double value) =>
        value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>After a question's load: the readiness, asked in the background when this load has none yet.</summary>
    private void ReadinessInBackground()
    {
        if (Interlocked.Exchange(ref _readinessDue, 0) is 0)
        {
            return;
        }

        var token = _lifetime.Token;
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await ReadinessAsync(token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best effort: the provider may be gone; the next load asks again.
                }
            },
            CancellationToken.None
        );
    }

    /// <summary>
    /// The solution the load step names: empty when its arguments do not use <c>{solution}</c>, null when they do
    /// and the repository has no single one.
    /// </summary>
    private string? SolutionOf(LoadMapping mapping)
    {
        if (
            !mapping.Args.Values.Any(value =>
                value.ValueKind is JsonValueKind.String
                && value.GetString()!.Contains("{solution}", StringComparison.Ordinal)
            )
        )
        {
            return "";
        }

        var solution = SolutionDiscovery.Find(_root);
        return solution.Length is 0 ? null : solution;
    }

    /// <summary>
    /// Closes a workspace harness no longer needs: the one this process or the same shared server opened for a
    /// solution that is gone or no longer the one found. A failure only leaves it open.
    /// </summary>
    private async Task CloseUnneededAsync(
        LoadMapping mapping,
        McpProcessClient client,
        ProviderWorkspace? previous,
        string? solution,
        CancellationToken cancellationToken
    )
    {
        if (mapping.Close.Length is 0)
        {
            return;
        }

        HashSet<string> unneeded = new(StringComparer.Ordinal);
        if (Volatile.Read(ref _loaded) is { } loaded && ReferenceEquals(loaded.Client, client) && loaded.Solution != solution)
        {
            unneeded.Add(loaded.Value);
        }

        if (
            previous is { Workspace.Length: > 0, Solution.Length: > 0 }
            && _shared is not null
            && previous.Key == _shared.Key
            && previous.Solution != solution
        )
        {
            unneeded.Add(previous.Workspace);
        }

        foreach (var workspace in unneeded)
        {
            try
            {
                _ = await client
                    .CallToolAsync(
                        mapping.Close,
                        McpMapping.Arguments(
                            mapping.CloseArgs,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["root"] = _root,
                                ["load"] = workspace,
                            }
                        ),
                        cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // Left open: the server frees it when it stops.
            }
        }
    }

    /// <summary>
    /// A sync's refresh whose call reloads the load step's workspace: only when a file it names changed (or the sync
    /// is full), only when a server already holds a workspace (a sync never starts one to reload it), and as a load
    /// when the server had not opened this solution yet. Null when the refresh is not about the workspace.
    /// </summary>
    private async Task<RefreshResult?> WorkspaceRefreshAsync(
        RefreshMapping mapping,
        RefreshRequest request,
        CancellationToken cancellationToken
    )
    {
        if (
            _configuration.Load is not { } load
            || !mapping.Args.Values.Any(value =>
                value.ValueKind is JsonValueKind.String
                && value.GetString()!.Contains("{load}", StringComparison.Ordinal)
            )
        )
        {
            return null;
        }

        if (!request.Full && mapping.Paths.Length > 0 && !(request.Changed ?? []).Any(path => Touches(mapping.Paths, path)))
        {
            return new(true, "no solution or project file changed");
        }

        if (!HoldsWorkspace())
        {
            return new(true, "no running server holds a workspace to reload");
        }

        var before = Workspaces?.Read(Name, _root);
        var workspace = await LoadAsync(load, cancellationToken).ConfigureAwait(false);
        var solution = Volatile.Read(ref _loaded)?.Solution ?? "";
        if (
            Workspaces is not null
            && (before is null || before.Workspace != workspace || before.Key != (_shared?.Key ?? ""))
        )
        {
            await ReadinessAsync(cancellationToken).ConfigureAwait(false);
            return new(false, load.Tool + ": loaded " + Described(solution));
        }

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var current = Workspaces?.Read(Name, _root) ?? new() { Solution = solution, Workspace = workspace };
        RecordWorkspace(current with { State = "reloading" });
        try
        {
            var result = await ObservedAsync(
                    mapping.Tool,
                    _supervisor.CallToolAsync(
                        mapping.Tool,
                        McpMapping.Arguments(
                            mapping.Args,
                            new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["root"] = _root,
                                ["load"] = workspace,
                            }
                        ),
                        cancellationToken
                    )
                )
                .ConfigureAwait(false);
            if (result.IsError is true)
            {
                throw McpMapping.ToolError(Name, mapping.Tool, result);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            RecordWorkspace(
                current with
                {
                    State = "failed",
                    Ms = Elapsed(started),
                    Detail = error is ProviderException provider ? provider.Detail : error.Message,
                }
            );
            throw;
        }

        RecordWorkspace(current with { State = "loaded", Ms = Elapsed(started) });
        await ReadinessAsync(cancellationToken).ConfigureAwait(false);
        return new(false, mapping.Tool + ": reloaded " + Described(solution));
    }

    /// <summary>
    /// Asks the server how ready the loaded workspace is and records its verdict, project count, errors, hint and
    /// staleness. A failed answer leaves the load's state and says why in its detail.
    /// </summary>
    private async Task ReadinessAsync(CancellationToken cancellationToken)
    {
        _ = Interlocked.Exchange(ref _readinessDue, 0);
        if (_configuration.Readiness is not { } mapping || Volatile.Read(ref _loaded) is not { } loaded)
        {
            return;
        }

        CallToolResult result;
        try
        {
            result = await _supervisor
                .CallToolAsync(
                    mapping.Tool,
                    McpMapping.Arguments(
                        mapping.Args,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["root"] = _root,
                            ["load"] = loaded.Value,
                        }
                    ),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return;
        }

        var current =
            Workspaces?.Read(Name, _root)
            ?? new()
            {
                State = "loaded",
                Solution = loaded.Solution,
                Workspace = loaded.Value,
            };
        if (result.IsError is true)
        {
            RecordWorkspace(current with { Detail = "readiness: " + McpMapping.FirstLine(McpMapping.Text(result)) });
            return;
        }

        var body = McpMapping.Body(result);
        string Field(string path) => path.Length is 0 ? "" : McpMapping.String(McpMapping.Lookup(body, path));
        RecordWorkspace(
            current with
            {
                State = "loaded",
                Verdict = Field(mapping.Verdict),
                Projects = int.TryParse(Field(mapping.Projects), out var projects) ? projects : current.Projects,
                Errors = int.TryParse(Field(mapping.Errors), out var errors) ? errors : current.Errors,
                Detail = Field(mapping.Hint),
                Stale = Field(mapping.Behind).Equals("true", StringComparison.OrdinalIgnoreCase),
            }
        );
    }

    /// <summary>
    /// The load's state once it answered: what the last record said about the same workspace of the same server is
    /// kept (a second session's load is answered from the server's cache), else a new state whose readiness is due.
    /// </summary>
    private void RecordLoaded(ProviderWorkspace? previous, string solution, string workspace, long ms)
    {
        if (
            previous is { State: "loaded" }
            && previous.Workspace == workspace
            && previous.Solution == solution
            && previous.Key == (_shared?.Key ?? "")
        )
        {
            RecordWorkspace(previous);
            return;
        }

        RecordWorkspace(
            new()
            {
                State = "loaded",
                Solution = solution,
                Workspace = workspace,
                Ms = ms,
                Projects = previous?.Solution == solution ? previous.Projects : 0,
            }
        );
        if (_configuration.Readiness is not null)
        {
            _ = Interlocked.Exchange(ref _readinessDue, 1);
        }
    }

    private void RecordWorkspace(ProviderWorkspace workspace) =>
        Workspaces?.Write(
            Name,
            _root,
            workspace with
            {
                At = DateTimeOffset.UtcNow,
                Shared = _shared is not null,
                Key = _shared?.Key ?? "",
                Pid = _shared is null ? Environment.ProcessId : 0,
            }
        );

    /// <summary>A shared server is running for this configuration; an unshared one has loaded in this process.</summary>
    private bool HoldsWorkspace() =>
        _shared is null
            ? Volatile.Read(ref _loaded) is not null
            : _factory is not ISharedServerProbe probe || probe.IsRunning(_shared.Key);

    private static bool Touches(IReadOnlyList<string> names, string path)
    {
        var name = Path.GetFileName(path);
        return names.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true));
    }

    private static string Described(string solution) => solution.Length is 0 ? "the workspace" : Path.GetFileName(solution);

    private static long Elapsed(long started) =>
        (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
}
