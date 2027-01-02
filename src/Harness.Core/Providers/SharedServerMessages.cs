namespace Harness.Core.Providers;

/// <summary>
/// What a harness process tells a shared server's broker beside MCP (TASK-0322), so that background work gives way to
/// agents' questions of every process. The broker keeps both from the server; an older broker or server ignores them.
/// </summary>
public static class SharedServerMessages
{
    /// <summary>In a tool call's <c>_meta</c>: true for background work.</summary>
    public const string Background = "harness/background";

    /// <summary>In a background call's result <c>_meta</c>: the milliseconds the broker held it back, which it did not take.</summary>
    public const string HeldMs = "harness/held_ms";

    /// <summary>The notification that a question, which may take several calls, begins (<c>open</c>) or has ended.</summary>
    public const string Question = "notifications/harness/question";

    /// <summary>
    /// The notification a connection of harness's own work (a sync, the background measurer) begins with: what it calls
    /// does not make the background measurer's server someone else's (TASK-0348).
    /// </summary>
    public const string OwnWork = "notifications/harness/own-work";
}
