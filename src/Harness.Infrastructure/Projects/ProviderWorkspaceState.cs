using System.Globalization;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Projects;

/// <summary>
/// A provider's workspace as harness shows it (TASK-0244): <c>not loaded</c>, <c>loading</c>, <c>reloading</c>,
/// <c>ready</c>, <c>stale</c>, <c>failed</c>, or the server's verdict when it is loaded but not ready
/// (<c>restore-needed</c>, <c>build-needed</c>, <c>analyzer-limited</c>).
/// </summary>
public sealed record ProviderWorkspaceView(string Provider, string State, string Level, string Detail)
{
    /// <summary>What was recorded, when the server that holds it still runs; null otherwise.</summary>
    public ProviderWorkspace? Recorded { get; init; }

    public static readonly string Check = "workspace";

    /// <summary>The fix a failed load offers: load it again now.</summary>
    public static readonly string Retry =
        "harness doctor --fix workspace (loads it again now; Restart in harness ui stops its server)";

    /// <summary>What the server says to do about its verdict (restore-needed, build-needed), as the check's fix.</summary>
    public string? Hint { get; init; }

    public HealthCheck Health() => new(Check, Level, Provider + ": " + Detail, State is "failed" ? Retry : Hint);

    /// <summary>
    /// The level of a server's verdict on a loaded workspace (TASK-0260): one that needs a restore or a build answers
    /// from an incomplete compilation, a warning; analyzer-limited answers exactly but without some analyzers' results,
    /// shown only (the user's choice).
    /// </summary>
    public static string VerdictLevel(string verdict) => verdict is "restore-needed" or "build-needed" ? "warn" : "ok";

    /// <summary>The fix a verdict that warns offers: the server's hint, else the command it names.</summary>
    public static string? VerdictHint(string verdict, string detail)
    {
        if (VerdictLevel(verdict) is "ok")
        {
            return null;
        }

        if (detail.Length > 0)
        {
            return detail;
        }

        return verdict is "restore-needed" ? "dotnet restore" : "dotnet build";
    }
}

public static class ProviderWorkspaceState
{
    /// <summary>
    /// The workspace of every enabled provider whose load step reports readiness, for the repository: what the
    /// provider recorded, as long as the server it was recorded for still runs. A C#-only provider is left out of a
    /// repository without a solution or project to load.
    /// </summary>
    public static IReadOnlyList<ProviderWorkspaceView> For(
        LoadedConfiguration loaded,
        string root,
        string globalConfigurationPath
    )
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var store = new ProviderWorkspaces(ProviderWorkspaces.DirectoryFor(globalConfigurationPath));
        List<ProviderWorkspaceView> views = [];
        foreach (var (name, provider) in loaded.Value.Providers.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (
                !provider.IsEnabled()
                || provider.Type is not "mcp"
                || provider.Load is null
                || provider.Readiness is null
                || !UsedHere(provider, root)
            )
            {
                continue;
            }

            views.Add(Describe(name, store.Read(name, root), Alive(globalConfigurationPath, name, root)));
        }

        return views;
    }

    /// <summary>Whether the provider serves the repository: a C#-only one needs a solution or project to load.</summary>
    public static bool UsedHere(ProviderConfiguration provider, string root)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.Languages is not ["csharp"]
            || SolutionDiscovery.AtRoot(root).Count > 0
            || SolutionDiscovery.Below(root).Count > 0;
    }

    /// <summary>
    /// Whether harness ui offers Start for the provider in the repository (TASK-0264): an enabled shared MCP server
    /// with a load step that serves it, the same ones a sync or an MCP call wakes (TASK-0261).
    /// </summary>
    public static bool Startable(ProviderConfiguration provider, string root)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return provider.IsEnabled()
            && provider.Type is "mcp"
            && provider.Shared
            && provider.Load is not null
            && UsedHere(provider, root);
    }

    /// <summary>The view of what was recorded; <paramref name="alive"/> says whether its server still runs.</summary>
    public static ProviderWorkspaceView Describe(
        string provider,
        ProviderWorkspace? recorded,
        Func<ProviderWorkspace, bool> alive
    )
    {
        ArgumentNullException.ThrowIfNull(alive);
        if (recorded is null || !alive(recorded))
        {
            return new(
                provider,
                "not loaded",
                "ok",
                "no workspace loaded; an agent session loads it in the background when it starts, else the first C# question does"
            );
        }

        var size = recorded.Projects > 0 ? recorded.Projects.ToString(CultureInfo.InvariantCulture) + " projects" : "";
        var solution = recorded.Solution.Length > 0 ? Path.GetFileName(recorded.Solution) : "the workspace";
        var took = recorded.Ms > 0 ? " in " + Seconds(recorded.Ms) : "";
        var since = " since " + recorded.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        return recorded.State switch
        {
            "loading" => new(provider, "loading", "ok", "loading " + solution + since + "; a question waits for it")
            {
                Recorded = recorded,
            },
            "reloading" => new(
                provider,
                "reloading",
                "ok",
                "reloading " + solution + " after a solution or project change" + since + "; a question waits for it"
            )
            {
                Recorded = recorded,
            },
            "failed" => new(
                provider,
                "failed",
                "warn",
                "loading " + solution + " failed" + took + ": " + recorded.Detail
            )
            {
                Recorded = recorded,
            },
            _ when recorded.Stale => new(
                provider,
                "stale",
                "warn",
                Join(solution + " is behind the files on disk; the server reloads it at the next question", size)
            )
            {
                Recorded = recorded,
            },
            _ when recorded.Verdict is "" or "ready" => new(
                provider,
                "ready",
                "ok",
                Join(solution + " loaded" + took, size, Errors(recorded.Errors))
                    + (recorded.Verdict.Length is 0 ? "; readiness not reported yet" : "")
            )
            {
                Recorded = recorded,
            },
            // The server's own verdict (Roslyn-Backed-MCP 5.5.0 reports ready after a restore, TASK-0259): a restore
            // or build it needs warns with its hint as the fix; analyzer-limited is shown only.
            _ => new(
                provider,
                recorded.Verdict,
                ProviderWorkspaceView.VerdictLevel(recorded.Verdict),
                Join(solution + " loaded" + took + " but " + recorded.Verdict, size, Errors(recorded.Errors))
                    + (recorded.Detail.Length > 0 ? ": " + recorded.Detail : "")
            )
            {
                Recorded = recorded,
                Hint = ProviderWorkspaceView.VerdictHint(recorded.Verdict, recorded.Detail),
            },
        };
    }

    /// <summary>
    /// A shared workspace lives while its broker's running server holds it (a server started after it was recorded,
    /// with no load of its own, does not); an unshared one while the harness process that ran it.
    /// </summary>
    private static Func<ProviderWorkspace, bool> Alive(string globalConfigurationPath, string provider, string root) =>
        recorded =>
            recorded.Shared
                ? RoslynProviderFix
                    .Running(globalConfigurationPath, provider, root)
                    .Any(record => record.Holds(recorded))
                : Running(recorded.Pid);

    private static bool Running(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static string Errors(int errors) =>
        errors > 0 ? errors.ToString(CultureInfo.InvariantCulture) + " workspace errors" : "";

    private static string Join(string first, params string[] rest) =>
        string.Join(", ", new[] { first }.Concat(rest.Where(part => part.Length > 0)));

    private static string Seconds(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
}
