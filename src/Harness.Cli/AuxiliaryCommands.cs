using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Cli.Memory;
using Harness.Core.Serialization;
using Harness.Core.Projects;
using Harness.Infrastructure.Git;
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

/// <summary>harness providers sessions: the machine's shared provider servers, listed, restarted and stopped.</summary>
internal sealed class SessionCommandRunner(ProjectLifecycle lifecycle, TextWriter output, CliErrorOutput error)
{
    public async Task<int> RunAsync(string verb, string directory, string id, bool json, CancellationToken token)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(verb is "list" ? 20 : 30));
            var shared = SharedServerListing.Files(lifecycle.GlobalConfigurationPath).Running();
            return await (
                verb switch
                {
                    "list" => ListAsync(shared, json),
                    "stop" when id.Length > 0 => StopIdAsync(shared, id, deadline.Token),
                    "restart" or "stop" => ChangeAsync(shared, directory, verb, deadline.Token),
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

    private async Task<int> ListAsync(IReadOnlyList<SharedServerRecord> shared, bool json)
    {
        if (json)
        {
            var view = new JsonObject
            {
                ["shared"] = new JsonArray(shared.Select(SharedServerListing.Json).Cast<JsonNode?>().ToArray()),
            };
            await output.WriteLineAsync(view.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        if (shared.Count is 0)
        {
            await output.WriteLineAsync("No shared provider servers.");
        }

        foreach (var server in shared)
        {
            await output.WriteLineAsync(SharedServerListing.Line(server, Home));
        }

        return 0;
    }

    private async Task<int> StopIdAsync(IReadOnlyList<SharedServerRecord> shared, string id, CancellationToken token)
    {
        var server =
            shared.FirstOrDefault(server => server.Key.StartsWith(id, StringComparison.Ordinal))
            ?? throw new InvalidOperationException("no shared server " + id);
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

    /// <summary>Stops or restarts the shared servers of the project holding <paramref name="directory"/>.</summary>
    private async Task<int> ChangeAsync(
        IReadOnlyList<SharedServerRecord> shared,
        string directory,
        string verb,
        CancellationToken token
    )
    {
        var location = await lifecycle.LocateAsync(directory, allowNonGit: true, token);
        var root = GitRepository.PhysicalPath(location.Root);
        var changed = 0;
        // A shared server restarts its server process in place; the next question loads it again.
        foreach (
            var server in shared.Where(server =>
                PathIdentity.Comparer.Equals(GitRepository.PhysicalPath(server.Root), root)
            )
        )
        {
            changed += await SharedServerListing.ChangeAsync(server, verb, token) ? 1 : 0;
        }

        await output.WriteLineAsync(
            $"{(verb is "stop" ? "Stopped" : "Restarted")} {changed} shared server(s) of {Home(root)}.",
            CancellationToken.None
        );
        return 0;
    }

    private static string Home(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? "~" + path[home.Length..]
            : path;
    }
}
