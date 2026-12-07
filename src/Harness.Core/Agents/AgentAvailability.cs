using Harness.Core.Providers;

namespace Harness.Core.Agents;

/// <summary>
/// Whether an agent client can be started on this machine: its command (the HARNESS_CLAUDE_COMMAND /
/// HARNESS_CODEX_COMMAND override, else claude or codex) and where it was found; empty when it was not.
/// </summary>
public sealed record AgentClientAvailability(string Client, string Command, string Path)
{
    public bool Available => Path.Length > 0;

    /// <summary>The client's name for people: Claude Code or Codex.</summary>
    public string Label => AgentAvailability.Label(Client);

    /// <summary>How to make a missing client available; empty when it is.</summary>
    public string Hint => Available ? "" : AgentAvailability.Hint(Client, Command);
}

/// <summary>
/// The agent clients harness can start and whether each is installed, for every part of harness that asks ("is
/// codex present?"): the command is the override variable's value when set, else the client's own name, found the
/// way a shell would (a path as written, a name on PATH, with the Windows executable extensions). Answers are kept
/// for <see cref="CacheFor"/>; <see cref="Refresh"/> reads PATH again at once.
/// </summary>
public static class AgentAvailability
{
    /// <summary>How long a detection is reused before PATH is read again.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private static readonly Lock Gate = new();
    private static IReadOnlyList<AgentClientAvailability>? s_cached;
    private static long s_detectedAt;

    /// <summary>The clients harness can start, in the order to offer them.</summary>
    public static IReadOnlyList<string> Clients => AgentPermissionModes.Clients;

    /// <summary>The variable that names another executable for the client.</summary>
    public static string Variable(string client) =>
        client is AgentClients.Codex ? "HARNESS_CODEX_COMMAND" : "HARNESS_CLAUDE_COMMAND";

    /// <summary>The client's command when no override is set: claude or codex.</summary>
    public static string DefaultCommand(string client) => client is AgentClients.Codex ? "codex" : "claude";

    /// <summary>The override variable's value, or null when it is unset or empty.</summary>
    public static string? Override(string client, Func<string, string?>? environment = null) =>
        (environment ?? Environment.GetEnvironmentVariable)(Variable(client)) is { Length: > 0 } command
            ? command
            : null;

    /// <summary>The executable the client is started with: the override, else claude or codex.</summary>
    public static string Command(string client, Func<string, string?>? environment = null) =>
        Override(client, environment) ?? DefaultCommand(client);

    /// <summary>Claude Code or Codex.</summary>
    public static string Label(string client) =>
        client switch
        {
            AgentClients.Claude => "Claude Code",
            AgentClients.Codex => "Codex",
            _ => client,
        };

    /// <summary>How to make the client available: install it, or point its variable at an executable.</summary>
    public static string Hint(string client, string? command = null) =>
        $"{Label(client)} ({command ?? DefaultCommand(client)}) was not found: install it so that "
        + $"'{DefaultCommand(client)}' is on PATH, or set {Variable(client)} to its executable, then restart harness ui";

    /// <summary>Looks for one client now; the arguments other than the client are for tests.</summary>
    public static AgentClientAvailability Detect(
        string client,
        Func<string, string?>? environment = null,
        string? path = null,
        bool? windows = null,
        Func<string, bool>? exists = null
    )
    {
        var command = Command(client, environment);
        return new(client, command, new ToolLocator(path, windows, exists).Find(command));
    }

    /// <summary>Every client's availability, detected at most once per <see cref="CacheFor"/>.</summary>
    public static IReadOnlyList<AgentClientAvailability> Current()
    {
        lock (Gate)
        {
            if (s_cached is null || Environment.TickCount64 - s_detectedAt > (long)CacheFor.TotalMilliseconds)
            {
                s_cached = [.. Clients.Select(client => Detect(client))];
                s_detectedAt = Environment.TickCount64;
            }
            return s_cached;
        }
    }

    /// <summary>One client's availability (unknown clients are never available).</summary>
    public static AgentClientAvailability Of(string client) =>
        Current().FirstOrDefault(a => a.Client == client) ?? new(client, client, "");

    /// <summary>Whether the client can be started: its command was found.</summary>
    public static bool IsAvailable(string client) => Of(client).Available;

    /// <summary>Forgets the kept answers, so the next question reads PATH again.</summary>
    public static void Refresh()
    {
        lock (Gate)
        {
            s_cached = null;
        }
    }
}
