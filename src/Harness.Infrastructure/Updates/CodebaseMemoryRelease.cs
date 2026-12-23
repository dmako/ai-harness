namespace Harness.Infrastructure.Updates;

/// <summary>A tool older than its newest release: the version found, the newer one and where to get it.</summary>
public sealed record ToolRelease(string Tool, string Installed, string Latest, Uri Url)
{
    /// <summary>"codebase-memory-mcp 0.12.1 is older than its newest release, 0.13.0".</summary>
    public string Detail => $"{Tool} {Installed} is older than its newest release, {Latest}";

    /// <summary>How to update it: harness never installs another tool.</summary>
    public string Fix =>
        $"install {Tool} {Latest} from {Url} (or the way you installed it), then restart the clients that run it";
}

/// <summary>
/// codebase-memory-mcp's releases (TASK-0279): whether the version a server reports, or its executable prints, is
/// older than the newest release. The newest release is read as harness reads its own (<see cref="UpdateChecker"/>,
/// kept in codebase-memory-release.json for a day), but never waited for: the kept answer is used, and when it is due
/// GitHub is asked in the background. Offline, with HARNESS_UPDATE_OFFLINE or [update] check = false, and before
/// the first answer, the newest release known is <see cref="Known"/>, the one this harness was checked against.
/// </summary>
public static class CodebaseMemoryRelease
{
    public const string Tool = "codebase-memory-mcp";

    /// <summary>The newest release this harness was checked against: the floor of the newest release known.</summary>
    public const string Known = "0.13.0";

    public const string CacheName = "codebase-memory-release.json";

    public static Uri Releases { get; } =
        new("https://api.github.com/repos/DeusData/codebase-memory-mcp/releases?per_page=30");

    public static Uri Page { get; } = new("https://github.com/DeusData/codebase-memory-mcp/releases");

    private static int s_asking;

    /// <summary>
    /// The version in what a server reports ("codebase-memory-mcp 0.12.1", its serverInfo) or its executable prints
    /// (--version), or a bare version; null when there is none.
    /// </summary>
    public static SemanticVersion? Version(string? reported)
    {
        if (string.IsNullOrWhiteSpace(reported))
        {
            return null;
        }

        foreach (
            var word in reported
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault(line => line.Length > 0)
                ?.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
                .Reverse()
                ?? []
        )
        {
            if (SemanticVersion.TryParse(word, out var version))
            {
                return version;
            }
        }

        return null;
    }

    /// <summary>
    /// The update note for a reported version against the newest release known (<paramref name="latest"/>, never
    /// below <see cref="Known"/>); null when the version is unknown or not older.
    /// </summary>
    public static ToolRelease? Compare(string? reported, GithubRelease? latest = null)
    {
        if (Version(reported) is not { } installed)
        {
            return null;
        }

        var known = SemanticVersion.Parse(Known);
        var (newest, url) =
            latest?.Version is { } released && released > known
                ? (released, latest.HtmlUrl ?? Page)
                : (known, new Uri(Page, "releases/tag/v" + Known));
        return newest > installed ? new ToolRelease(Tool, installed.Text, newest.Text, url) : null;
    }

    /// <summary>
    /// The update note for a reported version, against the kept answer of the release check; when that is due (and
    /// checking is allowed) GitHub is asked in the background for the next time. Never waits on the network.
    /// </summary>
    public static ToolRelease? Check(string? reported, string globalDirectory, bool ask, UpdateOptions? options = null)
    {
        options = Options(options);
        var checker = new UpdateChecker(globalDirectory, options, CacheName);
        var (kept, due) = checker.Kept("", prerelease: false);
        if (ask && due && !options.Offline && Interlocked.CompareExchange(ref s_asking, 1, 0) is 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await checker.CheckAsync("", false, refresh: false, CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    Volatile.Write(ref s_asking, 0);
                }
            });
        }

        return Compare(reported, kept?.Release);
    }

    /// <summary>
    /// The options that ask codebase-memory-mcp's releases instead of harness's (options already naming another
    /// address, a test's, are kept).
    /// </summary>
    public static UpdateOptions Options(UpdateOptions? options = null)
    {
        options ??= new UpdateOptions();
        if (options.Releases != UpdateOptions.DefaultReleases)
        {
            return options;
        }

        return new UpdateOptions
        {
            Handler = options.Handler,
            Releases = Releases,
            Time = options.Time,
            Offline = options.Offline,
        };
    }
}
