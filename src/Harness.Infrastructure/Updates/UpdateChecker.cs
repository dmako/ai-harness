using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Updates;

/// <summary>What the release check found: this version, the newest release (null when unknown) and whether it is newer.</summary>
public sealed record UpdateStatus(
    string Current,
    GithubRelease? Release,
    bool? Newer,
    DateTimeOffset? CheckedAt,
    bool Prerelease,
    string? Error = null
)
{
    public string? Latest => Release?.Version?.Text;
    public Uri? Url => Release?.HtmlUrl;
    public string? Notes => Release?.Body;
    public string? Published => Release?.PublishedAt;
}

/// <summary>How harness reaches GitHub for updates; tests replace the handler, the API address or the install folder.</summary>
public sealed class UpdateOptions
{
    public static Uri DefaultReleases { get; } =
        new("https://api.github.com/repos/dmako/ai-harness/releases?per_page=30");

    /// <summary>One handler for the process, so connections are pooled.</summary>
    public static HttpMessageHandler SharedHandler { get; } =
        new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };

    public HttpMessageHandler Handler { get; init; } = SharedHandler;
    public Uri Releases { get; init; } = DefaultReleases;

    /// <summary>The folder whose executables an update replaces; null: the running harness's.</summary>
    public string? InstallDirectory { get; init; }

    /// <summary>The runtime whose archive is installed; null: this process's.</summary>
    public UpdateTarget? Target { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>HARNESS_UPDATE_OFFLINE=1: GitHub is never asked and the newest release is unknown (the tests set it).</summary>
    public bool Offline { get; init; } = Environment.GetEnvironmentVariable("HARNESS_UPDATE_OFFLINE") is "1";

    /// <summary>A generic client name only: nothing about the user or the machine goes to GitHub.</summary>
    internal static HttpClient Client(HttpMessageHandler handler, TimeSpan timeout)
    {
        var client = new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("harness-updater", "1"));
        return client;
    }
}

/// <summary>
/// Asks GitHub's releases API for the newest release (prereleases only when asked for) and compares it with this
/// version. The answer is kept in the global folder (update-check.json) for a day, a failure for an hour, so harness
/// asks GitHub at most once a day; a failure is never thrown: the newest version is then unknown. Another tool's
/// releases (codebase-memory-mcp, TASK-0279) are checked the same way with their own address and cache file.
/// </summary>
public sealed class UpdateChecker(
    string globalDirectory,
    UpdateOptions? options = null,
    string cacheName = "update-check.json"
)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromDays(1);
    public static readonly TimeSpan FailureCacheFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private const int MaxAnswerBytes = 8 * 1024 * 1024;

    private readonly UpdateOptions _options = options ?? new UpdateOptions();

    public string CachePath => Path.Combine(globalDirectory, cacheName);

    /// <summary>
    /// The kept answer, however old, without asking GitHub (null when there is none, or it was kept for the other
    /// prerelease choice), and whether it is due again: older than a day (an hour after a failure), or missing.
    /// </summary>
    public (UpdateStatus? Status, bool Due) Kept(string current, bool prerelease)
    {
        var now = _options.Time.GetUtcNow();
        var cached = ReadCache();
        if (cached is null || cached.Prerelease != prerelease)
        {
            return (null, true);
        }
        var due =
            now - cached.CheckedAt >= (cached.Error is null ? CacheFor : FailureCacheFor) || cached.CheckedAt > now;
        return (Status(current, cached), due);
    }

    /// <param name="current">This harness's version.</param>
    /// <param name="prerelease">Count prereleases as candidates.</param>
    /// <param name="refresh">Ask GitHub even when a recent answer is kept.</param>
    public async Task<UpdateStatus> CheckAsync(
        string current,
        bool prerelease,
        bool refresh,
        CancellationToken cancellationToken
    )
    {
        var now = _options.Time.GetUtcNow();
        var cached = ReadCache();
        if (_options.Offline)
        {
            return new UpdateStatus(
                current,
                null,
                null,
                null,
                prerelease,
                "update checks are off (HARNESS_UPDATE_OFFLINE)"
            );
        }
        if (
            !refresh
            && cached is not null
            && cached.Prerelease == prerelease
            && now - cached.CheckedAt < (cached.Error is null ? CacheFor : FailureCacheFor)
            && cached.CheckedAt <= now
        )
        {
            return Status(current, cached);
        }
        UpdateCache answer;
        try
        {
            var releases = await FetchAsync(cancellationToken).ConfigureAwait(false);
            answer = new UpdateCache
            {
                CheckedAt = now,
                Prerelease = prerelease,
                Release = Newest(releases, prerelease),
            };
        }
        catch (Exception exception) when (Quiet(exception, cancellationToken))
        {
            // offline, rate limited or an unexpected answer: the last known release stays, marked with the error
            answer = new UpdateCache
            {
                CheckedAt = now,
                Prerelease = prerelease,
                Release = cached?.Prerelease == prerelease ? cached.Release : null,
                Error = Describe(exception),
            };
        }
        WriteCache(answer);
        return Status(current, answer);
    }

    /// <summary>The [update] table of the global config.toml; its defaults when the file cannot be read.</summary>
    public static UpdateConfiguration Configured(string globalConfigurationPath)
    {
        try
        {
            return ConfigurationLoader.LoadFiles(globalConfigurationPath, "").Value.Update;
        }
        catch (Exception exception)
            when (exception is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return new UpdateConfiguration();
        }
    }

    /// <summary>The newest release that is not a draft, a prerelease only when asked for, by its tag's version.</summary>
    public static GithubRelease? Newest(IEnumerable<GithubRelease> releases, bool prerelease)
    {
        ArgumentNullException.ThrowIfNull(releases);
        return releases
            .Where(r => !r.Draft && r.Version is { } version && (prerelease || !r.Prerelease && !version.IsPrerelease))
            .OrderByDescending(r => r.Version)
            .FirstOrDefault();
    }

    /// <summary>Whether the release is newer than this version; null when either is no version (a dev build).</summary>
    public static bool? IsNewer(string current, GithubRelease? release) =>
        release?.Version is { } latest && SemanticVersion.TryParse(current, out var installed)
            ? latest > installed
            : null;

    internal async Task<List<GithubRelease>> FetchAsync(CancellationToken cancellationToken)
    {
        using var client = UpdateOptions.Client(_options.Handler, RequestTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, _options.Releases);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                "GitHub answered " + (int)response.StatusCode + " " + response.ReasonPhrase,
                null,
                response.StatusCode
            );
        }
        if (response.Content.Headers.ContentLength > MaxAnswerBytes)
        {
            throw new InvalidDataException("GitHub's answer is too large");
        }
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        return await JsonSerializer
                .DeserializeAsync(stream, UpdateJsonContext.Default.ListGithubRelease, cancellationToken)
                .ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub answered no releases");
    }

    private static UpdateStatus Status(string current, UpdateCache cache) =>
        new(current, cache.Release, IsNewer(current, cache.Release), cache.CheckedAt, cache.Prerelease, cache.Error);

    private static bool Quiet(Exception exception, CancellationToken cancellationToken) =>
        exception
            is HttpRequestException
                or JsonException
                or InvalidDataException
                or IOException
                or NotSupportedException
        || exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private static string Describe(Exception exception) =>
        exception switch
        {
            OperationCanceledException => "GitHub did not answer in time",
            HttpRequestException { StatusCode: not null } => exception.Message,
            HttpRequestException => "cannot reach GitHub (offline?)",
            JsonException => "GitHub's answer was not a release list",
            _ => exception.Message,
        };

    private UpdateCache? ReadCache()
    {
        try
        {
            return File.Exists(CachePath)
                ? JsonSerializer.Deserialize(File.ReadAllBytes(CachePath), UpdateJsonContext.Default.UpdateCache)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteCache(UpdateCache cache)
    {
        var temporary = CachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(globalDirectory);
            File.WriteAllBytes(
                temporary,
                JsonSerializer.SerializeToUtf8Bytes(cache, UpdateJsonContext.Default.UpdateCache)
            );
            File.Move(temporary, CachePath, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // the cache only saves a request
            TryDelete(temporary);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { /* best effort */
        }
    }
}
