using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Cli.Memory;
using Harness.Core.Graphify;
using Harness.Core.Serialization;
using Harness.Infrastructure.Graphify;
using Harness.Infrastructure.Processes.Shared;
using Harness.Infrastructure.Projects;
using Harness.Web;

namespace Harness.Cli;

internal sealed class DocsSettings
{
    public string Section { get; init; } = "";
}

internal sealed class DocsCommand(TextWriter output, CliErrorOutput error)
{
    public async Task<int> ExecuteAsync(DocsSettings settings, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.Section.Length > 0)
        {
            if (UiAssets.Find(settings.Section) is not { } section)
            {
                await error.Writer.WriteLineAsync(
                    "harness docs: no section "
                        + HarnessJson.Serialize(settings.Section)
                        + " (harness docs lists them)",
                    CancellationToken.None
                );
                return 2;
            }
            await output.WriteLineAsync(section.Body?.Trim(), CancellationToken.None);
            return 0;
        }
        foreach (var document in UiAssets.Documents)
        {
            await output.WriteLineAsync("\n" + document.Title + ":", CancellationToken.None);
            foreach (var section in UiAssets.Sections.Where(s => s.Doc == document.Name))
            {
                await output.WriteLineAsync($"  {section.Slug, -40} {section.Title}", CancellationToken.None);
            }
        }
        await output.WriteLineAsync("\nharness docs <section> prints one.", CancellationToken.None);
        return 0;
    }
}

internal sealed class SessionsListSettings
{
    public bool Json { get; init; }
}

internal sealed class SessionStopSettings : ProjectSettings
{
    public string Id { get; init; } = "";
}

internal sealed class SessionsListCommand(SessionCommandRunner runner)
{
    public Task<int> ExecuteAsync(SessionsListSettings settings, CancellationToken cancellationToken) =>
        runner.RunAsync("list", ".", "", settings.Json, cancellationToken);
}

internal sealed class SessionStartCommand(SessionCommandRunner runner)
{
    public Task<int> ExecuteAsync(ProjectSettings settings, CancellationToken cancellationToken) =>
        runner.RunAsync("start", settings.Project, "", false, cancellationToken);
}

internal sealed class SessionRestartCommand(SessionCommandRunner runner)
{
    public Task<int> ExecuteAsync(ProjectSettings settings, CancellationToken cancellationToken) =>
        runner.RunAsync("restart", settings.Project, "", false, cancellationToken);
}

internal sealed class SessionStopCommand(SessionCommandRunner runner)
{
    public Task<int> ExecuteAsync(SessionStopSettings settings, CancellationToken cancellationToken) =>
        runner.RunAsync("stop", settings.Project, settings.Id, false, cancellationToken);
}

internal sealed class SessionCommandRunner(ProjectLifecycle lifecycle, TextWriter output, CliErrorOutput error)
{
    public async Task<int> RunAsync(string verb, string directory, string id, bool json, CancellationToken token)
    {
        try
        {
            var location = await lifecycle.LocateAsync(directory, allowNonGit: true, token);
            var (command, watch) = GraphifyDiscovery.FromConfig(location.Configuration.Value.Providers);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(verb is "list" ? 20 : 30));
            await using var manager = new GraphifySessionManager(
                new(location.Root, command)
                {
                    WatchArguments = watch,
                    RecordsPath = Path.Combine(
                        Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!,
                        "graphify-sessions.json"
                    ),
                    StartedBy = "harness providers sessions (by hand)",
                }
            );
            var shared = SharedServerListing.Files(lifecycle.GlobalConfigurationPath).Running();
            // Shared servers need no graphify-csharp: without it (not installed, failing) they are still listed
            // and changed, and graphify's sessions are left out with its error.
            Graphify graphify;
            try
            {
                graphify = new(manager, await manager.ListAsync(false, deadline.Token), null);
            }
            catch (Exception exception) when (Failure(exception) && shared.Count > 0 && verb is not "start")
            {
                graphify = new(manager, [], exception);
            }

            return await (
                verb switch
                {
                    "list" => ListAsync(graphify, shared, json),
                    "stop" when id.Length > 0 => StopIdAsync(graphify, shared, id, deadline.Token),
                    "start" or "restart" or "stop" => ChangeAsync(graphify, shared, verb, deadline.Token),
                    _ => throw new InvalidOperationException("unknown session operation"),
                }
            );
        }
        catch (Exception exception) when (Failure(exception))
        {
            await error.Writer.WriteLineAsync(
                "harness providers sessions" + (verb is "list" ? "" : " " + verb) + ": " + exception.Message,
                CancellationToken.None
            );
            return 1;
        }
    }

    private static bool Failure(Exception exception) =>
        exception
            is IOException
                or UnauthorizedAccessException
                or InvalidDataException
                or InvalidOperationException
                or TimeoutException
                or OperationCanceledException
                or System.ComponentModel.Win32Exception
                or JsonException;

    /// <summary>graphify-csharp's sessions, or why they could not be listed (then there are none).</summary>
    private sealed record Graphify(
        GraphifySessionManager Manager,
        IReadOnlyList<GraphifySession> Sessions,
        Exception? Error
    )
    {
        /// <summary>The sessions, or graphify's error when an operation needs graphify-csharp itself.</summary>
        public IReadOnlyList<GraphifySession> Required()
        {
            if (Error is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(Error);
            }

            return Sessions;
        }
    }

    private async Task<int> ListAsync(Graphify graphify, IReadOnlyList<SharedServerRecord> shared, bool json)
    {
        var sessions = graphify.Sessions;
        if (graphify.Error is { } failed)
        {
            await error.Writer.WriteLineAsync(
                "harness providers sessions: graphify-csharp's sessions are not listed: " + failed.Message,
                CancellationToken.None
            );
        }

        if (json)
        {
            var view = new JsonObject
            {
                ["sessions"] = new JsonArray(sessions.Select(SessionJson).Cast<JsonNode?>().ToArray()),
                ["shared"] = new JsonArray(shared.Select(SharedServerListing.Json).Cast<JsonNode?>().ToArray()),
            };
            if (graphify.Error is not null)
            {
                view["graphify_error"] = graphify.Error.Message;
            }

            await output.WriteLineAsync(view.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        if (sessions.Count is 0 && graphify.Error is null)
        {
            await output.WriteLineAsync("No graphify sessions.");
        }

        foreach (var session in sessions)
        {
            await output.WriteLineAsync($"{Short(session.Id), -9} {Home(session.Root), -46} {Summary(session)}");
        }

        foreach (var server in shared)
        {
            await output.WriteLineAsync(SharedServerListing.Line(server, Home));
        }

        return 0;
    }

    private async Task<int> StopIdAsync(
        Graphify graphify,
        IReadOnlyList<SharedServerRecord> shared,
        string id,
        CancellationToken token
    )
    {
        if (shared.FirstOrDefault(server => server.Key.StartsWith(id, StringComparison.Ordinal)) is { } server)
        {
            if (!await SharedServerListing.ChangeAsync(server, "stop", token))
            {
                throw new InvalidOperationException("the shared server " + id + " does not answer");
            }

            await output.WriteLineAsync(
                $"Stopped {server.Key[..8]} ({server.Provider}, {Home(server.Root)}).",
                CancellationToken.None
            );
            return 0;
        }

        var session =
            graphify.Required().FirstOrDefault(s => s.Id.StartsWith(id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("no session " + id);
        await graphify.Manager.StopAsync(session.Id, token);
        await output.WriteLineAsync($"Stopped {Short(session.Id)} ({Home(session.Root)}).", CancellationToken.None);
        return 0;
    }

    private async Task<int> ChangeAsync(
        Graphify graphify,
        IReadOnlyList<SharedServerRecord> shared,
        string verb,
        CancellationToken token
    )
    {
        var manager = graphify.Manager;
        var mine = graphify.Sessions
            .Where(s => s.Reachable && GraphifyDiscovery.PathComparer.Equals(s.Root, manager.Root))
            .ToArray();
        var changed = 0;
        var sharedChanged = 0;
        if (verb is "stop" or "restart")
        {
            // A shared server restarts its server process in place; the next question loads it again.
            foreach (
                var server in shared.Where(server => GraphifyDiscovery.PathComparer.Equals(
                    GraphifyDiscovery.Canonical(server.Root),
                    manager.Root
                ))
            )
            {
                sharedChanged += await SharedServerListing.ChangeAsync(server, verb, token) ? 1 : 0;
            }
        }

        if (sharedChanged > 0)
        {
            await output.WriteLineAsync(
                $"{(verb is "stop" ? "Stopped" : "Restarted")} {sharedChanged} shared server(s) of {Home(manager.Root)}.",
                CancellationToken.None
            );
        }

        if (graphify.Error is not null)
        {
            // Only the shared servers could be changed; without one of the root's, graphify's error is the answer.
            if (sharedChanged is 0)
            {
                graphify.Required();
            }

            return 0;
        }

        if (verb is "stop" or "restart")
        {
            foreach (var session in mine)
            {
                await manager.StopAsync(session.Id, token);
                changed++;
            }
        }
        if (verb is "start" or "restart" && (verb is "restart" || mine.Length is 0))
        {
            changed = await manager.StartAsync(token) is null ? 0 : 1;
        }
        var message = verb switch
        {
            "stop" => $"Stopped {changed} session(s) of {Home(manager.Root)}.",
            _ when changed is 0 =>
                $"{Home(manager.Root)} already has a session (harness providers sessions restart to start afresh).",
            _ =>
                $"Started a session for {Home(manager.Root)}; it loads in the background (harness providers sessions).",
        };
        await output.WriteLineAsync(message, CancellationToken.None);
        return 0;
    }

    private static JsonObject SessionJson(GraphifySession s)
    {
        JsonObject view = new()
        {
            ["id"] = s.Id,
            ["pid"] = s.Pid,
            ["reachable"] = s.Reachable,
            ["state"] = s.State,
            ["ready"] = s.Ready,
            ["root"] = s.Root,
            ["input"] = s.Input,
            ["memory_bytes"] = s.MemoryBytes,
            ["uptime_ms"] = s.UptimeMs,
        };
        foreach (
            var (name, value) in new[]
            {
                ("stage", s.Stage),
                ("started_by", s.StartedBy),
                ("discovery_incomplete", s.DiscoveryIncomplete),
                ("last_query", s.LastQuery),
            }
        )
        {
            if (value.Length > 0)
            {
                view[name] = value;
            }
        }
        if (s.LoadTookMs is not 0)
        {
            view["load_took_ms"] = s.LoadTookMs;
        }
        return view;
    }

    private static string Summary(GraphifySession s)
    {
        List<string> parts =
        [
            s switch
            {
                { Reachable: false } => "not reachable (process gone)",
                { Ready: true } => "ready",
                { Stage.Length: > 0 } => "loading (" + s.Stage + ")",
                _ => "loading",
            },
        ];
        if (s.Remaining() is { TotalSeconds: > 0 } remaining)
        {
            parts[0] += ", about " + Duration((long)Math.Floor(remaining.TotalSeconds + .5)) + " left";
        }
        if (s.MemoryBytes > 0)
        {
            parts.Add((s.MemoryBytes / (double)(1L << 30)).ToString("F1", CultureInfo.InvariantCulture) + " GB");
        }
        if (s.UptimeMs > 0)
        {
            parts.Add("up " + Age(TimeSpan.FromMilliseconds(s.UptimeMs)));
        }
        if (DateTimeOffset.TryParse(s.LastQuery, CultureInfo.InvariantCulture, out var at))
        {
            parts.Add("queried " + Age(DateTimeOffset.UtcNow - at) + " ago");
        }
        if (s.DiscoveryIncomplete.Length > 0)
        {
            parts.Add("discovery incomplete (" + s.DiscoveryIncomplete + "): queries run slow");
        }
        parts.Add(s.StartedBy.Length > 0 ? "started by " + s.StartedBy : "started outside harness");
        return string.Join(", ", parts);
    }

    private static string Duration(long seconds) =>
        seconds switch
        {
            >= 3600 => string.Create(
                CultureInfo.InvariantCulture,
                $"{seconds / 3600}h{seconds / 60 % 60}m{seconds % 60}s"
            ),
            >= 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds / 60}m{seconds % 60}s"),
            _ => seconds.ToString(CultureInfo.InvariantCulture) + "s",
        };

    private static string Age(TimeSpan age) =>
        age.TotalHours switch
        {
            >= 48 => ((long)age.TotalDays).ToString(CultureInfo.InvariantCulture) + "d",
            >= 1 => ((long)age.TotalHours).ToString(CultureInfo.InvariantCulture) + "h",
            _ when age.TotalMinutes >= 1 => ((long)age.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m",
            _ => ((long)age.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s",
        };

    private static string Short(string id) => id[..Math.Min(8, id.Length)];

    private static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }
}
