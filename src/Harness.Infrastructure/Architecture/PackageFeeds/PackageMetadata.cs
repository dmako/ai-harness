using System.Collections.Concurrent;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// How a lookup may read: the network for what is not fresh, the cache alone, or the network whatever the cache has
/// (Check now), where a source that cannot be read leaves its cached answers in use.
/// </summary>
public enum PackageLookupMode
{
    Network,
    CacheOnly,
    Refresh,
}

/// <summary>
/// A lookup's answer: each package's status by <see cref="PackageCheck.Key"/>, the sources that could not be read
/// (and NuGet packages left without a source by package source mapping), and notes for what was skipped.
/// </summary>
public sealed record PackageLookup(
    IReadOnlyDictionary<string, PackageStatus> Packages,
    IReadOnlyList<PackageSourceProblem> Problems,
    IReadOnlyList<string> Notes
)
{
    /// <summary>When the oldest answer behind the statuses was given; null when no source has answered.</summary>
    public DateTimeOffset? Checked { get; init; }
}

/// <summary>The times of the answers a lookup used, of which the oldest counts.</summary>
internal sealed class AnswerTimes
{
    private readonly Lock _gate = new();
    private DateTimeOffset? _oldest;

    public DateTimeOffset? Oldest
    {
        get
        {
            lock (_gate)
            {
                return _oldest;
            }
        }
    }

    public void Add(DateTimeOffset? fetched)
    {
        lock (_gate)
        {
            _oldest = _oldest is { } oldest && !(fetched < oldest) ? oldest : fetched;
        }
    }
}

/// <summary>
/// Newer stable versions and known vulnerabilities of NuGet packages from the sources the project's NuGet
/// configuration resolves to (TASK-0141), through the V3 protocol and a cache on disk: a version list or service index
/// is kept 24 h, the vulnerability index is read again after 24 h and only its changed pages are downloaded. A
/// cache-only lookup (sync's findings, HARNESS_NUGET_OFFLINE) uses what is cached up to a week old. Check now
/// (TASK-0327) asks again whatever the age; a source that then fails is read as a cache-only lookup reads it.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "NuGet's V3 protocol names packages in lower case."
)]
public sealed class PackageMetadata(
    PackageMetadataCache cache,
    HttpClient? http = null,
    Func<DateTimeOffset>? clock = null,
    RegistryCalls? calls = null
)
{
    /// <summary>How long a cached answer counts as fresh.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromHours(24);

    /// <summary>The oldest cached answer a cache-only lookup uses.</summary>
    public static readonly TimeSpan KeptAtMost = TimeSpan.FromDays(7);

    /// <summary>Requests to the same source and package in flight, shared by concurrent lookups of this process.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task>> InFlight = new(StringComparer.Ordinal);

    private readonly NuGetFeed _feed = new(http ?? NuGetFeed.Default);

    internal DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>The feed requests go through (the built-in NuGet provider's too).</summary>
    internal NuGetFeed Feed => _feed;

    /// <param name="calls">Counts the requests of a lookup harness makes itself; null for nobody.</param>
    public static PackageMetadata For(
        string globalConfigurationPath,
        HttpClient? http = null,
        RegistryCalls? calls = null,
        Func<DateTimeOffset>? clock = null
    ) => new(PackageMetadataCache.For(globalConfigurationPath), http, clock, calls);

    /// <summary>Whether this process must not read package sources (HARNESS_NUGET_OFFLINE=1): the cache alone.</summary>
    public static bool Offline =>
        Environment.GetEnvironmentVariable("HARNESS_NUGET_OFFLINE") is { Length: > 0 } value
        && value is not ("0" or "false");

    public PackageMetadataCache Cache => cache;

    /// <summary>
    /// The status of each package at the version it is used in (unresolved or floating versions are skipped), from
    /// the enabled http(s) sources NuGet would take it from; packages that package source mapping gives no source are
    /// one of the problems.
    /// </summary>
    public async Task<PackageLookup> LookupAsync(
        NuGetSettings settings,
        IEnumerable<(string Name, string Version)> packages,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(packages);
        var wanted = packages
            .Select(package => (package.Name, Version: PackageEcosystem.NuGet.InUse(package.Version)))
            .Where(package => package.Name.Length > 0 && package.Version is not null)
            .DistinctBy(package => PackageCheck.Key(package.Name, package.Version!.Text))
            .ToArray();
        List<PackageSourceProblem> problems = [];
        if (wanted.Length > 0 && PackageSourceProblem.Unmapped(settings, wanted.Select(p => p.Name)) is { } unmapped)
        {
            problems.Add(unmapped);
        }

        HashSet<string> notes = new(StringComparer.Ordinal);
        Dictionary<string, Reading> sources = new(StringComparer.OrdinalIgnoreCase);
        foreach (
            var source in wanted
                .SelectMany(package => settings.SourcesFor(package.Name))
                .DistinctBy(source => source.Location, StringComparer.OrdinalIgnoreCase)
        )
        {
            if (!Http(source))
            {
                notes.Add($"{source.Key} is a local folder: its packages are not looked up");
                continue;
            }

            var credential = settings.Credentials.GetValueOrDefault(source.Key);
            try
            {
                sources[source.Location] = await ReadAsync(source, credential, mode, token).ConfigureAwait(false);
            }
            catch (PackageSourceException error)
            {
                problems.Add(PackageSourceProblem.NuGet(source, credential, error));
                sources[source.Location] =
                    mode is PackageLookupMode.Refresh
                        ? await ReadAsync(source, credential, PackageLookupMode.CacheOnly, token).ConfigureAwait(false)
                        : new(null, [], mode);
            }
        }

        using var gate = new SemaphoreSlim(6);
        var statuses = await Task.WhenAll(
                wanted.Select(async package =>
                {
                    await gate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        return await StatusAsync(settings, sources, package.Name, package.Version!, problems, token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        gate.Release();
                    }
                })
            )
            .ConfigureAwait(false);
        AnswerTimes times = new();
        foreach (var source in sources.Values.Where(source => source.Answers.Oldest is not null))
        {
            times.Add(source.Answers.Oldest);
            times.Add(source.Fetched.Oldest);
        }

        return new(
            statuses
                .OfType<PackageStatus>()
                .ToDictionary(status => PackageCheck.Key(status.Name, status.Version), StringComparer.Ordinal),
            problems.DistinctBy(problem => problem.Location, StringComparer.OrdinalIgnoreCase).ToArray(),
            [.. notes]
        )
        {
            Checked = times.Oldest,
        };
    }

    /// <summary>
    /// A source's service index and vulnerability pages, and how the versions of its packages are read.
    /// </summary>
    private sealed class Reading(NuGetService? service, IReadOnlyList<VulnerabilityPage> pages, PackageLookupMode mode)
    {
        private int _failed;

        public NuGetService? Service => service;

        public IReadOnlyList<VulnerabilityPage> Pages => pages;

        /// <summary>When the service index and the vulnerability index were read.</summary>
        public AnswerTimes Fetched { get; } = new();

        /// <summary>When what the source said of the packages themselves was read.</summary>
        public AnswerTimes Answers { get; } = new();

        /// <summary>A check asks a source that failed nothing more: the rest comes from the cache, after one timeout.</summary>
        public PackageLookupMode Mode =>
            mode is PackageLookupMode.Refresh && Volatile.Read(ref _failed) is 1 ? PackageLookupMode.CacheOnly : mode;

        public void Fail() => Volatile.Write(ref _failed, 1);
    }

    private async Task<Reading> ReadAsync(
        NuGetSource source,
        NuGetCredential? credential,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        var (service, fetched) = await ServiceAsync(source, credential, mode, token).ConfigureAwait(false);
        var index = service is { Vulnerabilities.Length: > 0 }
            ? await VulnerabilitiesAsync(source, service, credential, mode, token).ConfigureAwait(false)
            : null;
        Reading reading = new(service, index?.Pages ?? [], mode);
        reading.Fetched.Add(fetched);
        if (index is not null)
        {
            reading.Fetched.Add(index.Fetched);
        }

        return reading;
    }

    /// <summary>
    /// Reads each enabled http(s) source's service index from the source itself (as harness doctor does), refreshing
    /// the cache; the sources that could not be read.
    /// </summary>
    public async Task<IReadOnlyList<PackageSourceProblem>> CheckSourcesAsync(
        NuGetSettings settings,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        List<PackageSourceProblem> problems = [];
        foreach (var source in settings.Sources.Where(source => source.Enabled && Http(source)))
        {
            try
            {
                var service = await _feed
                    .ServiceAsync(source.Location, settings.Credentials.GetValueOrDefault(source.Key), token)
                    .ConfigureAwait(false);
                Save(source, service);
            }
            catch (PackageSourceException error)
            {
                problems.Add(
                    PackageSourceProblem.NuGet(source, settings.Credentials.GetValueOrDefault(source.Key), error)
                );
            }
        }

        return problems;
    }

    private void Save(NuGetSource source, NuGetService service) =>
        cache.SaveService(
            source.Location,
            new(Now, service.BaseAddress, service.Vulnerabilities, service.Search, service.Registrations)
        );

    /// <summary>
    /// A source's service index, from the cache while it is fresh (one an earlier harness stored without the search
    /// and registrations resources is read again), else from the source; null when a cache-only lookup has none.
    /// </summary>
    internal async Task<NuGetService?> ServiceForAsync(
        NuGetSettings settings,
        NuGetSource source,
        PackageLookupMode mode,
        CancellationToken token
    ) =>
        (
            await ServiceAsync(source, settings.Credentials.GetValueOrDefault(source.Key), mode, token)
                .ConfigureAwait(false)
        ).Service;

    /// <summary>The versions a source lists for a package (cached 24 h); null when it does not have the package.</summary>
    internal async Task<IReadOnlyList<string>?> VersionListAsync(
        NuGetSettings settings,
        NuGetSource source,
        NuGetService service,
        string id,
        PackageLookupMode mode,
        CancellationToken token
    ) =>
        await VersionsAsync(source, service, settings.Credentials.GetValueOrDefault(source.Key), id, mode, token)
            .ConfigureAwait(false)
            is { Found: true } list
            ? list.Versions
            : null;

    /// <summary>Whether a cached answer of this age may be used.</summary>
    internal bool IsUsable(DateTimeOffset fetched, PackageLookupMode mode) => Usable(fetched, mode);

    internal static bool Http(NuGetSource source) =>
        Uri.TryCreate(source.Location, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    private bool Usable(DateTimeOffset fetched, PackageLookupMode mode) => Usable(Now, fetched, mode);

    /// <summary>Whether a cached answer may be used in this mode; a check asks again whatever its age.</summary>
    internal static bool Usable(DateTimeOffset now, DateTimeOffset fetched, PackageLookupMode mode) =>
        mode is not PackageLookupMode.Refresh
        && now - fetched is var age
        && age >= TimeSpan.Zero
        && age < (mode is PackageLookupMode.CacheOnly ? KeptAtMost : Fresh);

    private async Task<(NuGetService? Service, DateTimeOffset? Fetched)> ServiceAsync(
        NuGetSource source,
        NuGetCredential? credential,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        if (
            cache.Service(source.Location) is { } cached
            && Usable(cached.Fetched, mode)
            && (cached.Complete || mode is PackageLookupMode.CacheOnly)
        )
        {
            return (
                new(cached.BaseAddress, cached.Vulnerabilities, cached.Search, cached.Registrations),
                cached.Fetched
            );
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return (null, null);
        }

        var service = await Shared(cache.Directory, "service " + source.Location, () =>
                AskAsync(
                    RegistryCalls.Source,
                    PackageSourceProblem.Shown(source.Key),
                    () => _feed.ServiceAsync(source.Location, credential, token),
                    _ => 0
                )
            )
            .ConfigureAwait(false);
        Save(source, service);
        return (service, Now);
    }

    /// <summary>
    /// The vulnerability index, read again once a day or for a check, a page downloaded when it changed; null when a
    /// cache-only lookup has none.
    /// </summary>
    private async Task<CachedVulnerabilities?> VulnerabilitiesAsync(
        NuGetSource source,
        NuGetService service,
        NuGetCredential? credential,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        var cached = cache.Vulnerabilities(source.Location);
        if (cached is not null && Usable(cached.Fetched, mode) || mode is PackageLookupMode.CacheOnly)
        {
            return cached is not null && Usable(cached.Fetched, mode) ? cached : null;
        }

        return await Shared(cache.Directory, "vulnerabilities " + source.Location, () =>
                AskAsync(
                    RegistryCalls.Vulnerabilities,
                    PackageSourceProblem.Shown(source.Key),
                    () => ReadVulnerabilitiesAsync(source, service, credential, cached, token),
                    _ => 0
                )
            )
            .ConfigureAwait(false);
    }

    /// <summary>Reads the index and its changed pages, and only once all of them are there replaces the cached ones.</summary>
    private async Task<CachedVulnerabilities> ReadVulnerabilitiesAsync(
        NuGetSource source,
        NuGetService service,
        NuGetCredential? credential,
        CachedVulnerabilities? cached,
        CancellationToken token
    )
    {
        var pages = await _feed
            .VulnerabilityIndexAsync(service.Vulnerabilities, credential, token)
            .ConfigureAwait(false);
        List<(string Name, string Text)> changed = [];
        foreach (var page in pages)
        {
            var known = cached?.Pages.FirstOrDefault(old => old.Name == page.Name);
            if (known is null || known.Updated != page.Updated || !cache.HasPage(source.Location, page.Name))
            {
                var text = await _feed.TextAsync(page.Location, credential, token).ConfigureAwait(false);
                _ = NuGetFeed.ParseVulnerabilityPage(text); // one that cannot be read replaces no good page
                changed.Add((page.Name, text));
            }
        }

        foreach (var (name, text) in changed)
        {
            cache.SavePage(source.Location, name, text);
        }

        CachedVulnerabilities index = new(Now, pages);
        cache.SaveVulnerabilities(source.Location, index);
        return index;
    }

    private Task<T> AskAsync<T>(string kind, string query, Func<Task<T>> request, Func<T, int?> items) =>
        RegistryCalls.AskAsync(calls, PackageTools.ProviderName, kind, query, request, items);

    private async Task<PackageStatus?> StatusAsync(
        NuGetSettings settings,
        Dictionary<string, Reading> sources,
        string name,
        PackageVersion version,
        List<PackageSourceProblem> problems,
        CancellationToken token
    )
    {
        List<string> versions = [];
        List<PackageAdvisory> advisories = [];
        var found = false;
        foreach (var source in settings.SourcesFor(name))
        {
            if (!sources.TryGetValue(source.Location, out var read) || read.Service is not { } service)
            {
                continue;
            }

            foreach (var page in read.Pages)
            {
                if (cache.Page(source.Location, page.Name).TryGetValue(name, out var listed))
                {
                    advisories.AddRange(listed);
                    read.Answers.Add(read.Fetched.Oldest);
                }
            }

            var list = await VersionsAsync(settings, source, service, read, name, problems, token)
                .ConfigureAwait(false);
            if (list is not null)
            {
                read.Answers.Add(list.Fetched);
            }

            if (list is { Found: true })
            {
                found = true;
                versions.AddRange(list.Versions);
            }
        }

        if (!found && advisories.Count is 0)
        {
            return null;
        }

        return new(
            name,
            version.Text,
            PackageCheck.NewerStable(version, versions)?.Text,
            PackageCheck.Vulnerable(version, advisories, versions)
        );
    }

    /// <summary>
    /// The versions a source lists, or null with its problem; a check then takes the cached ones.
    /// </summary>
    private async Task<CachedVersions?> VersionsAsync(
        NuGetSettings settings,
        NuGetSource source,
        NuGetService service,
        Reading read,
        string name,
        List<PackageSourceProblem> problems,
        CancellationToken token
    )
    {
        var credential = settings.Credentials.GetValueOrDefault(source.Key);
        var mode = read.Mode;
        try
        {
            return await VersionsAsync(source, service, credential, name, mode, token).ConfigureAwait(false);
        }
        catch (PackageSourceException error)
        {
            lock (problems)
            {
                problems.Add(PackageSourceProblem.NuGet(source, credential, error));
            }

            // an answer that cannot be read says nothing of the next package's
            if (error.Kind is not "invalid")
            {
                read.Fail();
            }

            return mode is PackageLookupMode.Refresh
                ? await VersionsAsync(source, service, credential, name, PackageLookupMode.CacheOnly, token)
                    .ConfigureAwait(false)
                : null;
        }
    }

    private async Task<CachedVersions?> VersionsAsync(
        NuGetSource source,
        NuGetService service,
        NuGetCredential? credential,
        string name,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        if (cache.Versions(source.Location, name) is { } cached && Usable(cached.Fetched, mode))
        {
            return cached;
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        return await Shared(cache.Directory, "versions " + source.Location + " " + name.ToLowerInvariant(), async () =>
            {
                var list = await AskAsync(
                        RegistryCalls.Versions,
                        name,
                        () => _feed.VersionsAsync(service.BaseAddress, name, credential, token),
                        found => found?.Count
                    )
                    .ConfigureAwait(false);
                CachedVersions read = new(Now, list is not null, list ?? []);
                cache.SaveVersions(source.Location, name, read);
                return read;
            })
            .ConfigureAwait(false);
    }

    /// <summary>
    /// One request per key and cache at a time in this process; later callers wait for the first one's answer. The cache
    /// is part of it because the request fills it: one that joined another cache's request would find its own empty.
    /// </summary>
    /// <param name="cache">The directory of the cache the answer is kept in.</param>
    /// <param name="request">Asks the source.</param>
    internal static async Task<T> Shared<T>(string cache, string key, Func<Task<T>> request)
    {
        key += " " + cache;
        var lazy = InFlight.GetOrAdd(key, _ => new Lazy<Task>(request));
        try
        {
            return await ((Task<T>)lazy.Value).ConfigureAwait(false);
        }
        finally
        {
            InFlight.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, lazy));
        }
    }
}
