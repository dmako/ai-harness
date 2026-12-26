using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Harness.Core.Projects;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Configuration;

/// <summary>One Roslyn-Backed-MCP setting: its default (the server's when unset) and what it does to harness's use.</summary>
public sealed record RoslynSetting(string Name, string Default, string Effect);

/// <summary>
/// One problem with a roslyn-backed-mcp setting: the setting (an env variable, or timeout_ms / memory_mb of the
/// provider's table), its value now and, when harness can propose one, the value to set.
/// </summary>
public sealed record RoslynFinding(string Id, string Level, string Message, string Key, string Current, string Proposed)
{
    /// <summary>Whether the setting is one of the server's env variables rather than a key of the table.</summary>
    public bool Env => Key.StartsWith(RoslynProviderCheck.Prefix, StringComparison.Ordinal);

    /// <summary>The change the fix makes: "KEY: old to new".</summary>
    public string Change => $"{Key}: {(Current.Length > 0 ? Current : "(unset)")} to {Proposed}";
}

/// <summary>What harness knows about a roslyn-backed-mcp provider's repository, to check its settings against.</summary>
public sealed record RoslynContext
{
    public required string Root { get; init; }

    /// <summary>The worktrees the provider serves; the root alone when none are known.</summary>
    public IReadOnlyList<string> Worktrees { get; init; } = [];

    /// <summary>The projects of the solution the server loads (0 when there is none to count).</summary>
    public int Projects { get; init; }

    /// <summary>The solutions one server loads: harness starts one server per worktree, each loading one.</summary>
    public int Solutions { get; init; } = 1;

    /// <summary>The provider's recorded loads, slow calls and limit failures for this repository.</summary>
    public IReadOnlyList<ProviderObservedCall> Observed { get; init; } = [];

    /// <summary>The highest memory a running shared server of the provider used, in bytes (0: none running).</summary>
    public long PeakMemoryBytes { get; init; }

    /// <summary>How often running shared servers of the provider were restarted past their memory bound.</summary>
    public int Restarts { get; init; }

    /// <summary>
    /// When the provider's configuration last changed: a failure recorded before it happened under other settings
    /// and no longer counts (a duration still does).
    /// </summary>
    public DateTimeOffset Since { get; init; } = DateTimeOffset.MinValue;
}

/// <summary>A roslyn-backed-mcp provider's settings checked against its repository: harness doctor's roslyn-config.</summary>
public sealed record RoslynCheck(string Provider, string Table, IReadOnlyList<RoslynFinding> Findings)
{
    public string Level
    {
        get
        {
            if (Findings.Any(finding => finding.Level is "fail"))
            {
                return "fail";
            }

            return Findings.Count > 0 ? "warn" : "ok";
        }
    }

    public string Detail =>
        Findings.Count is 0
            ? $"[providers.{Table}] settings fit the repository"
            : string.Join("; ", Findings.Select(finding => finding.Message));

    /// <summary>The fix to run when a finding has a value to propose; null when every finding is the user's to settle.</summary>
    public string? Fix =>
        Findings.Any(finding => finding.Proposed.Length > 0)
            ? $"harness doctor --fix {RoslynProviderCheck.Name} (shows the change first; restart the provider after it)"
            : null;
}

/// <summary>
/// The settings of the Roslyn-Backed-MCP server (Darylmcd.RoslynMcp, as pinned by the roslyn-backed-mcp pack) that can
/// make it refuse or fail harness's questions, checked against the repository, what the provider was measured doing
/// (<see cref="ProviderObservations"/>) and its running shared servers, before a question fails (TASK-0243).
/// </summary>
public static partial class RoslynProviderCheck
{
    public const string Name = "roslyn-config";
    public const string Pack = "roslyn-backed-mcp";
    public const string Package = "Darylmcd.RoslynMcp";
    public const string Prefix = "ROSLYNMCP_";

    public const string SanctionedRoots = "ROSLYNMCP_SANCTIONED_ROOTS";
    public const string MaxWorkspaces = "ROSLYNMCP_MAX_WORKSPACES";
    public const string RequestTimeout = "ROSLYNMCP_REQUEST_TIMEOUT_SECONDS";
    public const string BuildTimeout = "ROSLYNMCP_BUILD_TIMEOUT_SECONDS";
    public const string RateLimit = "ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS";
    public const string RateWindow = "ROSLYNMCP_RATE_LIMIT_WINDOW_SECONDS";
    public const string FailOpen = "ROSLYNMCP_PATH_VALIDATION_FAIL_OPEN";

    /// <summary>A solution's load, per project: about two minutes for a hundred projects on a warm machine.</summary>
    private const double LoadSecondsPerProject = 1.2;

    /// <summary>A loaded solution's memory: about 1 GB for a hundred projects, plus the server itself.</summary>
    private const int MegabytesPerProject = 10;

    private const int ServerMegabytes = 400;

    /// <summary>A measured or estimated duration this close to its limit is reported before it fails.</summary>
    private const double Near = 0.8;

    /// <summary>
    /// The settings of Darylmcd.RoslynMcp 5.5.0 that can change what harness gets from it (its README and binaries):
    /// the reference and the pack's comments list the same.
    /// </summary>
    public static IReadOnlyList<RoslynSetting> Settings { get; } =
    [
        new(
            SanctionedRoots,
            "(none)",
            "the only folders a path may name; unset, every path is refused and nothing loads"
        ),
        new(MaxWorkspaces, "16", "solutions one server holds at once; a load past it is refused"),
        new(RequestTimeout, "120", "seconds any one call may take, the solution's load included"),
        new(BuildTimeout, "300", "seconds a build may take, and the budget of a load's restore"),
        new("ROSLYNMCP_RESTORE_TIMEOUT_SECONDS", "90", "seconds a load's or reload's automatic restore may take"),
        new(RateLimit, "120", "calls one server answers per window, all sessions together; more are refused"),
        new(RateWindow, "60", "the rate limit's window, in seconds"),
        new("ROSLYNMCP_TEST_TIMEOUT_SECONDS", "600", "seconds a test run may take"),
        new("ROSLYNMCP_VULN_SCAN_TIMEOUT_SECONDS", "300", "seconds a NuGet vulnerability scan may take"),
        new("ROSLYNMCP_SCRIPT_TIMEOUT_SECONDS", "10", "seconds an evaluate_csharp script may take"),
        new("ROSLYNMCP_PREVIEW_MAX_ENTRIES", "20", "refactoring previews kept per store"),
        new("ROSLYNMCP_PREVIEW_TTL_MINUTES", "5", "how long a refactoring preview lives"),
        new("ROSLYNMCP_OBSERVABILITY_SINK", "file", "its diagnostic log: file, stderr or disabled"),
        new(
            FailOpen,
            "false (not documented)",
            "true lets every path through when no root is sanctioned; harness sets the roots instead"
        ),
        new(
            "ROSLYNMCP_REFERENCE_RESPONSE_MAX_BYTES",
            "(not documented)",
            "caps a reference answer's size; a smaller cap truncates callers and references"
        ),
        new(
            "ROSLYNMCP_TOOL_TIERS",
            "(not documented)",
            "which tool tiers it offers; a tier without the tools harness maps degrades the provider"
        ),
    ];

    /// <summary>The setting's value in the provider's env, else its default; empty when it has no default.</summary>
    public static string Value(ProviderConfiguration provider, string key)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (provider.Env.TryGetValue(key, out var value))
        {
            return value;
        }

        return
            Settings.FirstOrDefault(setting => setting.Name == key) is { } known && known.Default.All(char.IsAsciiDigit)
            ? known.Default
            : "";
    }

    /// <summary>The enabled provider that runs Roslyn-Backed-MCP: the pack's, or one starting its package or tool.</summary>
    public static (string Name, ProviderConfiguration Provider)? Find(
        IReadOnlyDictionary<string, ProviderConfiguration> providers
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var (name, provider) in providers.OrderBy(pair => pair.Key != Pack).ThenBy(pair => pair.Key))
        {
            if (provider.IsEnabled() && provider.Type is "mcp" && IsRoslyn(name, provider))
            {
                return (name, provider);
            }
        }

        return null;
    }

    private static bool IsRoslyn(string name, ProviderConfiguration provider) =>
        provider.Pack == Pack
        || name == Pack
        || provider.Args.Any(arg => arg.StartsWith(Package + "@", StringComparison.OrdinalIgnoreCase))
        || Path.GetFileNameWithoutExtension(provider.Command).Equals("roslynmcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>The C# projects a .slnx, .sln or .csproj loads: 0 when there is nothing to count.</summary>
    public static int ProjectCount(string solution)
    {
        if (solution.Length is 0 || !File.Exists(solution))
        {
            return 0;
        }

        try
        {
            return Path.GetExtension(solution).ToUpperInvariant() switch
            {
                ".CSPROJ" => 1,
                ".SLNX" => SlnxProject.Count(File.ReadAllText(solution)),
                ".SLN" => SlnProject.Count(File.ReadAllText(solution)),
                _ => 0,
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    [GeneratedRegex(@"<Project\s[^>]*Path\s*=\s*""[^""]+\.csproj""", RegexOptions.IgnoreCase)]
    private static partial Regex SlnxProject { get; }

    [GeneratedRegex(@"^Project\(.*""[^""]+\.csproj""", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SlnProject { get; }

    /// <summary>The solution the provider loads: its load's path when it names one, else the one found.</summary>
    public static string Solution(ProviderConfiguration provider, string root)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (
            provider.Load?.Args.TryGetValue("path", out var path) is true
            && path.ValueKind is JsonValueKind.String
            && path.GetString() is { Length: > 0 } named
            && !named.Contains('{', StringComparison.Ordinal)
        )
        {
            return Path.GetFullPath(Path.Combine(root, named));
        }

        return SolutionDiscovery.Find(root);
    }

    /// <summary>Every finding of the provider's settings against the repository and what it was measured doing.</summary>
    public static RoslynCheck Evaluate(string name, ProviderConfiguration provider, RoslynContext context)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(context);
        context = context with
        {
            Observed = context.Observed.Where(call => call.Ok && !call.TimedOut || call.At >= context.Since).ToArray(),
        };
        List<RoslynFinding> findings = [];
        findings.AddRange(Roots(provider, context));
        findings.AddRange(Workspaces(provider, context));
        var load = LoadSeconds(provider, context);
        findings.AddRange(Timeout(provider, context, RequestTimeout, "the solution's load and every call", load));
        findings.AddRange(
            Timeout(provider, context, BuildTimeout, "a build and a load's restore", Longest(context, IsBuild))
        );
        findings.AddRange(NamedTimeouts(provider, context));
        findings.AddRange(Rate(provider, context));
        findings.AddRange(HarnessTimeout(provider, context, load));
        findings.AddRange(Memory(provider, context));
        return new(name, name, Consistent(provider, findings));
    }

    /// <summary>
    /// A raised request timeout raises timeout_ms with it, so harness does not give up on a call the server is still
    /// allowed to answer: one fix leaves nothing for the next check to propose.
    /// </summary>
    private static List<RoslynFinding> Consistent(ProviderConfiguration provider, List<RoslynFinding> findings)
    {
        if (
            findings.FirstOrDefault(finding => finding.Key is RequestTimeout && finding.Proposed.Length > 0)
                is not { } request
            || !long.TryParse(request.Proposed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
        )
        {
            return findings;
        }

        var needed = seconds * 1000;
        var current = provider.TimeoutMs > 0 ? provider.TimeoutMs : 30000;
        var harness = findings.FindIndex(finding => finding.Key is "timeout_ms");
        var proposed =
            harness >= 0
            && long.TryParse(
                findings[harness].Proposed,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var given
            )
                ? Math.Max(given, needed)
                : needed;
        if (proposed <= current)
        {
            return findings;
        }

        var value = proposed.ToString(CultureInfo.InvariantCulture);
        if (harness >= 0)
        {
            findings[harness] = findings[harness] with { Proposed = value };
        }
        else
        {
            findings.Add(
                new(
                    "timeout-ms",
                    "warn",
                    $"timeout_ms ({current / 1000} s) must outlast the {RequestTimeout} proposed ({seconds} s)",
                    "timeout_ms",
                    provider.TimeoutMs.ToString(CultureInfo.InvariantCulture),
                    value
                )
            );
        }

        return findings;
    }

    /// <summary>The sanctioned roots must hold every worktree the provider serves.</summary>
    private static IEnumerable<RoslynFinding> Roots(ProviderConfiguration provider, RoslynContext context)
    {
        var value = provider.Env.GetValueOrDefault(SanctionedRoots, "");
        if (value.Trim().Length is 0)
        {
            if (Value(provider, FailOpen).Equals("true", StringComparison.OrdinalIgnoreCase))
            {
                yield return new(
                    "sanctioned-roots",
                    "warn",
                    $"{SanctionedRoots} is not set and {FailOpen} lets every path through: the server may read any folder",
                    SanctionedRoots,
                    "",
                    "{root}"
                );
                yield break;
            }

            yield return new(
                "sanctioned-roots",
                "fail",
                $"{SanctionedRoots} is not set: the server refuses every path, so the solution never loads",
                SanctionedRoots,
                "",
                "{root}"
            );
            yield break;
        }

        var worktrees = context.Worktrees.Count > 0 ? context.Worktrees : [context.Root];
        var outside = worktrees.Where(worktree => !Covered(value, worktree, provider.Dir is "project")).ToArray();
        if (outside.Length > 0)
        {
            yield return new(
                "sanctioned-roots",
                "fail",
                $"{SanctionedRoots} ({value}) does not hold {string.Join(", ", outside)}: the server refuses its paths",
                SanctionedRoots,
                value,
                "{root}"
            );
        }
    }

    private static bool Covered(string value, string worktree, bool startsInRoot)
    {
        var full = Path.GetFullPath(worktree).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (
            var entry in value
                .Replace("{root}", full, StringComparison.Ordinal)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        )
        {
            if (entry is "." && startsInRoot)
            {
                return true;
            }

            if (entry is "." || !Path.IsPathFullyQualified(entry))
            {
                continue;
            }

            var root = Path.GetFullPath(entry).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (
                string.Equals(full, root, PathIdentity.Comparison)
                || full.StartsWith(root + Path.DirectorySeparatorChar, PathIdentity.Comparison)
            )
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The server must hold every solution harness has it load.</summary>
    private static IEnumerable<RoslynFinding> Workspaces(ProviderConfiguration provider, RoslynContext context)
    {
        var value = Value(provider, MaxWorkspaces);
        var needed = Math.Max(1, context.Solutions);
        var refused = context.Observed.Any(call =>
            !call.Ok && call.Error.Contains("already tracking", StringComparison.OrdinalIgnoreCase)
        );
        if (
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var max)
            && max >= needed
            && !refused
        )
        {
            yield break;
        }

        var proposed = Math.Max(Math.Max(needed, 16), refused && max > 0 ? max * 2 : 0);
        yield return new(
            "max-workspaces",
            "warn",
            refused
                ? $"the server refused a load: {MaxWorkspaces} ({value}) is full"
                : $"{MaxWorkspaces} is {Shown(value)}, fewer than the {needed} solution(s) harness has one server load",
            MaxWorkspaces,
            provider.Env.GetValueOrDefault(MaxWorkspaces, ""),
            proposed.ToString(CultureInfo.InvariantCulture)
        );
    }

    private static string Shown(string value) => value.Length > 0 ? value : "not a number";

    /// <summary>
    /// The load's duration in seconds: the longest measured, else estimated from the solution's projects; with
    /// whether it was measured.
    /// </summary>
    private static (double Seconds, string How) LoadSeconds(ProviderConfiguration provider, RoslynContext context)
    {
        var tool = provider.Load?.Tool ?? "";
        var measured = context
            .Observed.Where(call => call.Ok && tool.Length > 0 && call.Tool == tool)
            .Select(call => call.Ms / 1000.0)
            .DefaultIfEmpty(0)
            .Max();
        return measured > 0
            ? (measured, $"measured {Seconds(measured)} s")
            : (
                context.Projects * LoadSecondsPerProject,
                $"about {Seconds(context.Projects * LoadSecondsPerProject)} s for {context.Projects} projects"
            );
    }

    private static (double Seconds, string How) Longest(RoslynContext context, Func<ProviderObservedCall, bool> which)
    {
        var longest = context.Observed.Where(which).Select(call => call.Ms / 1000.0).DefaultIfEmpty(0).Max();
        return (longest, $"measured {Seconds(longest)} s");
    }

    private static bool IsBuild(ProviderObservedCall call) =>
        call.Tool.StartsWith("build", StringComparison.OrdinalIgnoreCase);

    private static string Seconds(double seconds) => Math.Ceiling(seconds).ToString(CultureInfo.InvariantCulture);

    /// <summary>A server timeout against what it bounds: failed at it, or measured or estimated near it.</summary>
    private static IEnumerable<RoslynFinding> Timeout(
        ProviderConfiguration provider,
        RoslynContext context,
        string key,
        string bounds,
        (double Seconds, string How) took
    )
    {
        var value = Value(provider, key);
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit) || limit <= 0)
        {
            yield break;
        }

        var failures = context.Observed.Count(call => !call.Ok && call.Error.Contains(key, StringComparison.Ordinal));
        if (failures > 0)
        {
            yield return new(
                Id(key),
                "warn",
                $"{failures} call(s) failed at {key} ({Seconds(limit)} s), which bounds {bounds}",
                key,
                provider.Env.GetValueOrDefault(key, ""),
                RoundUp(Math.Max(limit * 2, took.Seconds * 2), 30)
            );
        }
        else if (took.Seconds >= limit * Near)
        {
            yield return new(
                Id(key),
                "warn",
                $"{key} ({Seconds(limit)} s) bounds {bounds}, which took {took.How}",
                key,
                provider.Env.GetValueOrDefault(key, ""),
                RoundUp(took.Seconds * 2, 30)
            );
        }
    }

    /// <summary>A failure that names another of the server's timeouts: twice the value it has.</summary>
    private static IEnumerable<RoslynFinding> NamedTimeouts(ProviderConfiguration provider, RoslynContext context) =>
        context
            .Observed.Where(call => !call.Ok)
            .SelectMany(call => NamedSetting.Matches(call.Error).Select(match => match.Value))
            .Where(key =>
                key is not (RequestTimeout or BuildTimeout) && key.Contains("TIMEOUT", StringComparison.Ordinal)
            )
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .Select(key =>
            {
                var value = Value(provider, key);
                var proposed = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var limit)
                    ? RoundUp(limit * 2, 1)
                    : "";
                return new RoslynFinding(
                    Id(key),
                    "warn",
                    $"a call failed at {key} ({(value.Length > 0 ? value : "its default")})",
                    key,
                    provider.Env.GetValueOrDefault(key, ""),
                    proposed
                );
            });

    [GeneratedRegex(@"ROSLYNMCP_[A-Z_]+")]
    private static partial Regex NamedSetting { get; }

    /// <summary>The rate limit must let one impact walk through, and must not have refused calls.</summary>
    private static IEnumerable<RoslynFinding> Rate(ProviderConfiguration provider, RoslynContext context)
    {
        var value = Value(provider, RateLimit);
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) || limit <= 0)
        {
            yield break;
        }

        var refused = context.Observed.Count(call =>
            !call.Ok && call.Error.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        );
        if (refused > 0)
        {
            yield return new(
                "rate-limit",
                "warn",
                $"{refused} call(s) were refused at {RateLimit} ({limit} per {Value(provider, RateWindow)} s)",
                RateLimit,
                provider.Env.GetValueOrDefault(RateLimit, ""),
                Math.Max(limit * 2, ProviderLimits.WalkCalls * 2).ToString(CultureInfo.InvariantCulture)
            );
        }
        else if (limit < ProviderLimits.WalkCalls)
        {
            yield return new(
                "rate-limit",
                "warn",
                $"{RateLimit} ({limit} per {Value(provider, RateWindow)} s, every session together) is below the "
                    + $"{ProviderLimits.WalkCalls} calls one impact search may make",
                RateLimit,
                provider.Env.GetValueOrDefault(RateLimit, ""),
                (ProviderLimits.WalkCalls * 2).ToString(CultureInfo.InvariantCulture)
            );
        }
    }

    /// <summary>
    /// harness's own timeout_ms: it must outlast the load, and the server's request timeout, or harness gives up on
    /// an answer the server is still working on.
    /// </summary>
    private static IEnumerable<RoslynFinding> HarnessTimeout(
        ProviderConfiguration provider,
        RoslynContext context,
        (double Seconds, string How) load
    )
    {
        var limit = (provider.TimeoutMs > 0 ? provider.TimeoutMs : 30000) / 1000.0;
        var server = double.TryParse(
            Value(provider, RequestTimeout),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var request
        )
            ? request
            : 0;
        var timedOut = context.Observed.Count(call => call.TimedOut);
        var current = provider.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        if (timedOut > 0)
        {
            yield return new(
                "timeout-ms",
                "warn",
                $"{timedOut} call(s) outlasted timeout_ms ({Seconds(limit)} s) and were given up",
                "timeout_ms",
                current,
                Milliseconds(Math.Max(limit * 2, load.Seconds * 2))
            );
        }
        else if (load.Seconds >= limit * Near)
        {
            yield return new(
                "timeout-ms",
                "warn",
                $"timeout_ms ({Seconds(limit)} s) is near the load, which took {load.How}",
                "timeout_ms",
                current,
                Milliseconds(load.Seconds * 2)
            );
        }
        else if (server > limit)
        {
            yield return new(
                "timeout-ms",
                "warn",
                $"timeout_ms ({Seconds(limit)} s) is below {RequestTimeout} ({Seconds(server)} s): harness gives up on a call the server still answers",
                "timeout_ms",
                current,
                Milliseconds(server)
            );
        }
    }

    /// <summary>memory_mb must hold the loaded solution and its growth, measured or estimated.</summary>
    private static IEnumerable<RoslynFinding> Memory(ProviderConfiguration provider, RoslynContext context)
    {
        if (!provider.Shared || provider.MemoryMb <= 0)
        {
            yield break;
        }

        var estimate = ServerMegabytes + context.Projects * MegabytesPerProject;
        var peak = context.PeakMemoryBytes / 1048576.0;
        var needed = Math.Max(estimate, peak);
        var current = provider.MemoryMb.ToString(CultureInfo.InvariantCulture);
        if (context.Restarts > 0 && peak >= provider.MemoryMb * Near)
        {
            yield return new(
                "memory-mb",
                "warn",
                $"its shared server was restarted {context.Restarts} time(s) past memory_mb ({current} MB), using up to {Math.Ceiling(peak)} MB",
                "memory_mb",
                current,
                RoundUp(needed * 1.5, 512)
            );
        }
        else if (needed >= provider.MemoryMb * Near)
        {
            var how =
                peak >= estimate
                    ? $"its shared server uses up to {Math.Ceiling(peak)} MB"
                    : $"{context.Projects} projects need about {estimate} MB";
            yield return new(
                "memory-mb",
                "warn",
                $"memory_mb ({current} MB) is near what the server needs: {how}; past it the server is restarted and loads again",
                "memory_mb",
                current,
                RoundUp(needed * 1.5, 512)
            );
        }
    }

    private static string Id(string key) =>
        string.Concat(
            key[Prefix.Length..]
                .Replace("_SECONDS", "", StringComparison.Ordinal)
                .Select(letter => letter is '_' ? '-' : char.ToLower(letter, CultureInfo.InvariantCulture))
        );

    private static string RoundUp(double value, int step) =>
        ((long)Math.Ceiling(value / step) * step).ToString(CultureInfo.InvariantCulture);

    private static string Milliseconds(double seconds) =>
        ((long)Math.Ceiling(seconds / 60) * 60000).ToString(CultureInfo.InvariantCulture);
}
