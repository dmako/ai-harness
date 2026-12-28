using System.Collections.Concurrent;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// How a registry answered harness doctor: a problem when it could not be read, and whether it answers npm's bulk
/// advisories endpoint (null when unknown).
/// </summary>
public sealed record NpmRegistryState(NpmRegistryEntry Registry, PackageSourceProblem? Problem, bool? Advisories);

/// <summary>
/// Newer versions, deprecations and known vulnerabilities of npm packages from the registries the package folder's
/// npm configuration routes them to (TASK-0287), with a cache on disk as for NuGet: an answer is kept 24 h, and a
/// cache-only lookup (sync's findings, HARNESS_NPM_OFFLINE) uses one up to a week old. A package's name goes only to
/// the registry that serves it; a registry without the advisories endpoint gives a note and is never replaced by
/// another one. Check now (TASK-0327) asks again whatever the age; what a registry then does not answer comes from the
/// cache.
/// </summary>
public sealed class NpmMetadata(
    NpmMetadataCache cache,
    HttpClient? http = null,
    Func<DateTimeOffset>? clock = null,
    Func<NpmCredential, HttpClient>? certificateClients = null,
    RegistryCalls? calls = null
)
{
    /// <summary>Package names per bulk advisories request.</summary>
    private const int BulkSize = 200;

    /// <summary>The versions of a package its advisories are asked and kept for: the most, those in use first.</summary>
    private const int MostVersions = 50;

    /// <summary>Requests to the same registry and package in flight, shared by concurrent lookups of this process.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<Task>> InFlight = new(StringComparer.Ordinal);

    private readonly NpmRegistry _registry = new(http ?? NpmRegistry.Default, certificateClients);

    internal DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    public NpmMetadataCache Cache => cache;

    /// <summary>The protocol requests go through.</summary>
    public NpmRegistry Registry => _registry;

    /// <param name="calls">Counts the requests of a lookup harness makes itself; null for nobody.</param>
    public static NpmMetadata For(
        string globalConfigurationPath,
        HttpClient? http = null,
        RegistryCalls? calls = null,
        Func<DateTimeOffset>? clock = null
    ) => new(NpmMetadataCache.For(globalConfigurationPath), http, clock, calls: calls);

    /// <summary>Whether this process must not read npm registries (HARNESS_NPM_OFFLINE=1): the cache alone.</summary>
    public static bool Offline =>
        Environment.GetEnvironmentVariable("HARNESS_NPM_OFFLINE") is { Length: > 0 } value
        && value is not ("0" or "false");

    /// <summary>
    /// The status of each package at the version it is used in (one without a single version is skipped), keyed by
    /// <see cref="PackageEcosystem.Key"/> of npm: the highest stable version above it up to dist-tags.latest, its
    /// deprecation and the advisories its registry knows.
    /// </summary>
    /// <param name="since">
    /// When a check of several lookups began: what one of them asked is not asked again. Null for one lookup.
    /// </param>
    public async Task<PackageLookup> LookupAsync(
        NpmSettings settings,
        IEnumerable<(string Name, string Version)> packages,
        PackageLookupMode mode,
        CancellationToken token,
        DateTimeOffset? since = null
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(packages);
        var wanted = packages
            .Select(package => (package.Name, Version: PackageEcosystem.Npm.InUse(package.Version)))
            .Where(package => package.Name.Length > 0 && package.Version is not null)
            .DistinctBy(package => PackageEcosystem.Npm.Key(package.Name, package.Version!.Text))
            .ToArray();
        List<PackageSourceProblem> problems = [];
        HashSet<string> notes = new(StringComparer.Ordinal);
        List<PackageStatus> statuses = [];
        AnswerTimes times = new();
        var began = since ?? Now;
        foreach (var group in wanted.GroupBy(package => settings.RegistryFor(package.Name)))
        {
            var registry = group.Key;
            var reading = new Reading(registry, mode) { Since = began, Times = times };
            using var gate = new SemaphoreSlim(6);
            var documents = await Task.WhenAll(
                    group
                        .Select(package => package.Name)
                        .Distinct(StringComparer.Ordinal)
                        .Select(async name =>
                        {
                            await gate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                return (
                                    Name: name,
                                    Packument: await PackumentAsync(settings, reading, name, token)
                                        .ConfigureAwait(false)
                                );
                            }
                            finally
                            {
                                gate.Release();
                            }
                        })
                )
                .ConfigureAwait(false);
            var known = documents.ToDictionary(item => item.Name, item => item.Packument, StringComparer.Ordinal);
            var advisories = await AdvisoriesAsync(
                    settings,
                    reading,
                    group
                        .GroupBy(package => package.Name, StringComparer.Ordinal)
                        .ToDictionary(
                            names => names.Key,
                            names => (IReadOnlyList<string>)[.. names.Select(package => package.Version!.Text)],
                            StringComparer.Ordinal
                        ),
                    notes,
                    token
                )
                .ConfigureAwait(false);
            problems.AddRange(reading.Problems());
            foreach (var (name, version) in group)
            {
                var packument = known.GetValueOrDefault(name);
                var listed = advisories.GetValueOrDefault(name) ?? [];
                if (packument is null && listed.Count is 0)
                {
                    continue;
                }

                var versions = packument?.Versions ?? [];
                statuses.Add(
                    new PackageStatus(
                        name,
                        version!.Text,
                        PackageCheck.NewerStable(version, UpToLatest(packument, versions))?.Text,
                        PackageCheck.Vulnerable(version, listed.Select(advisory => advisory.Advisory), versions)
                    )
                    {
                        Ecosystem = PackageEcosystem.Npm,
                        Deprecation = packument?.Deprecations.GetValueOrDefault(version.Text),
                    }
                );
            }
        }

        return new(
            statuses.ToDictionary(status => status.Key, StringComparer.Ordinal),
            problems.DistinctBy(problem => problem.Location, StringComparer.OrdinalIgnoreCase).ToArray(),
            [.. notes.Order(StringComparer.Ordinal)]
        )
        {
            Checked = times.Oldest,
        };
    }

    /// <summary>
    /// A package's versions, dist-tags and deprecations from the registry that serves it (cached 24 h, a week for a
    /// cache-only lookup); null when it does not have it or a cache-only lookup has nothing.
    /// </summary>
    public Task<NpmPackument?> PackumentAsync(
        NpmSettings settings,
        string name,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        var registry = settings.RegistryFor(name);
        return PackageSourceException.NamingAsync(
            () => PackumentAsync(settings, new Reading(registry, mode, rethrow: true), name, token),
            error => PackageSourceProblem.Npm(registry, settings, error)
        );
    }

    /// <summary>A version's manifest from the registry that serves the package (cached 24 h); null when it has none.</summary>
    public async Task<NpmManifest?> ManifestAsync(
        NpmSettings settings,
        string name,
        string version,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        var entry = settings.RegistryFor(name);
        var registry = entry.Location;
        var key = name + "@" + version;
        if (cache.Document(registry, "manifests", key) is { } cached && Usable(cached.Fetched, mode))
        {
            return cached.Text.Length is 0 ? null : NpmRegistry.ParseManifest(cached.Text);
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        var manifest = await PackageSourceException
            .NamingAsync(
                () =>
                    Shared(cache.Directory, "manifest " + registry + " " + key + " " + Trust(settings, registry), () =>
                        _registry.ManifestAsync(settings, registry, name, version, token)
                    ),
                error => PackageSourceProblem.Npm(entry, settings, error)
            )
            .ConfigureAwait(false);
        cache.SaveDocument(registry, "manifests", key, manifest is null ? "" : Serialize(manifest), Now);
        return manifest;
    }

    /// <summary>
    /// The search results for a text from the default registry, or the scope's when the text starts with a scoped
    /// name (cached 24 h); null when a cache-only lookup has no answer.
    /// </summary>
    public async Task<IReadOnlyList<NpmSearchHit>?> SearchAsync(
        NpmSettings settings,
        string text,
        int size,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(text);
        var entry = settings.RegistryFor(text.Trim());
        var registry = entry.Location;
        var key = text.Trim() + "|" + size;
        if (cache.Document(registry, "search", key) is { } cached && Usable(cached.Fetched, mode))
        {
            return NpmRegistry.ParseSearch(cached.Text);
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        var hits = await PackageSourceException
            .NamingAsync(
                () => _registry.SearchAsync(settings, registry, text.Trim(), size, token),
                error => PackageSourceProblem.Npm(entry, settings, error)
            )
            .ConfigureAwait(false);
        cache.SaveDocument(registry, "search", key, SerializeSearch(hits), Now);
        return hits;
    }

    /// <summary>
    /// Reads each registry the configuration names (GET /-/ping and an empty bulk advisories request, neither
    /// naming a package), as harness doctor does, refreshing whether it answers the advisories endpoint.
    /// </summary>
    /// <param name="registries">The registries to read: null for every one the configuration names.</param>
    public async Task<IReadOnlyList<NpmRegistryState>> CheckRegistriesAsync(
        NpmSettings settings,
        CancellationToken token,
        IEnumerable<NpmRegistryEntry>? registries = null
    )
    {
        ArgumentNullException.ThrowIfNull(settings);
        List<NpmRegistryState> states = [];
        foreach (var registry in registries ?? settings.Registries)
        {
            try
            {
                var offered = await _registry.CheckAsync(settings, registry.Location, token).ConfigureAwait(false);
                cache.SaveAdvisoriesOffered(registry.Location, Now, offered);
                states.Add(new(registry, null, offered));
            }
            catch (PackageSourceException error)
            {
                states.Add(new(registry, PackageSourceProblem.Npm(registry, settings, error), null));
            }
        }

        return states;
    }

    internal bool Usable(DateTimeOffset fetched, PackageLookupMode mode) => PackageMetadata.Usable(Now, fetched, mode);

    private bool Usable(DateTimeOffset fetched, Reading reading) =>
        reading.Mode is PackageLookupMode.Refresh
            ? fetched >= reading.Since && fetched <= Now
            : Usable(fetched, reading.Mode);

    /// <summary>The versions up to dist-tags.latest (all of them without it): npm's latest is what it installs.</summary>
    private static IEnumerable<string> UpToLatest(NpmPackument? packument, IReadOnlyList<string> versions) =>
        packument?.Latest is { } tag && NpmVersion.Parse(tag) is { } latest
            ? versions.Where(text => NpmVersion.Parse(text) is { } version && version <= latest)
            : versions;

    private async Task<NpmPackument?> PackumentAsync(
        NpmSettings settings,
        Reading reading,
        string name,
        CancellationToken token
    )
    {
        var registry = reading.Registry.Location;
        CachedPackument? Cached() =>
            cache.Packument(registry, name) is { } stored && Usable(stored.Fetched, reading) ? stored : null;
        NpmPackument? Answer(CachedPackument? answer)
        {
            if (answer is not null)
            {
                reading.Times.Add(answer.Fetched);
            }

            return answer is { Found: true } ? answer.Packument : null;
        }

        if (Cached() is { } cached)
        {
            return Answer(cached);
        }

        if (reading.Mode is PackageLookupMode.CacheOnly || reading.Failed)
        {
            return null;
        }

        try
        {
            var read = await Shared(
                    cache.Directory,
                    "packument " + registry + " " + name + " " + Trust(settings, registry),
                    async () =>
                    {
                        var packument = await RegistryCalls
                            .AskAsync(
                                calls,
                                PackageTools.NpmProviderName,
                                RegistryCalls.Versions,
                                name,
                                () => _registry.PackumentAsync(settings, registry, name, token),
                                found => found?.Versions.Count
                            )
                            .ConfigureAwait(false);
                        CachedPackument answer = new(
                            Now,
                            packument is not null,
                            packument ?? new(name, [], Empty, Empty)
                        );
                        cache.SavePackument(registry, answer);
                        return answer;
                    }
                )
                .ConfigureAwait(false);
            return Answer(read);
        }
        catch (PackageSourceException error) when (!reading.Rethrow)
        {
            reading.Fail(PackageSourceProblem.Npm(reading.Registry, settings, error));
            return Answer(Cached());
        }
    }

    /// <summary>
    /// The advisories of the packages at the versions in use: cached ones while they cover those versions, the rest
    /// in bulk requests to the registry (a check that fails takes the cached ones after all); nothing (and a note)
    /// when it does not answer the endpoint. The versions cached ones cover are asked about again too, so that two
    /// package folders or repositories using different versions do not take each other's answer away.
    /// </summary>
    private async Task<Dictionary<string, IReadOnlyList<NpmAdvisory>>> AdvisoriesAsync(
        NpmSettings settings,
        Reading reading,
        Dictionary<string, IReadOnlyList<string>> versions,
        HashSet<string> notes,
        CancellationToken token
    )
    {
        var registry = reading.Registry.Location;
        Dictionary<string, IReadOnlyList<NpmAdvisory>> found = new(StringComparer.Ordinal);
        Dictionary<string, IReadOnlyList<string>> missing = new(StringComparer.Ordinal);
        bool TakeCached(string name, IReadOnlyList<string> used)
        {
            if (
                cache.Advisories(registry, name) is not { } cached
                || !Usable(cached.Fetched, reading)
                || !used.All(version => cached.Versions.Contains(version, StringComparer.Ordinal))
            )
            {
                return false;
            }

            reading.Times.Add(cached.Fetched);
            found[name] = cached.Advisories;
            return true;
        }

        foreach (var (name, used) in versions)
        {
            if (!TakeCached(name, used))
            {
                missing[name] = AskedFor(registry, name, used);
            }
        }

        var offered = cache.AdvisoriesOffered(registry);
        if (offered is { Offered: false } known && Usable(known.Fetched, reading))
        {
            notes.Add(NoAdvisories(reading.Registry));
            return found;
        }

        if (missing.Count is 0 || reading.Mode is PackageLookupMode.CacheOnly || reading.Failed)
        {
            return found;
        }

        foreach (var chunk in missing.Chunk(BulkSize))
        {
            NpmAdvisories answer;
            try
            {
                answer = await RegistryCalls
                    .AskAsync(
                        calls,
                        PackageTools.NpmProviderName,
                        RegistryCalls.Vulnerabilities,
                        chunk.Length is 1 ? chunk[0].Key : $"{chunk[0].Key} and {chunk.Length - 1} more",
                        () =>
                            _registry.AdvisoriesAsync(
                                settings,
                                registry,
                                chunk.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
                                token
                            ),
                        found => found.Offered ? found.Packages.Sum(package => package.Value.Count) : null
                    )
                    .ConfigureAwait(false);
            }
            catch (PackageSourceException error)
            {
                reading.Fail(PackageSourceProblem.Npm(reading.Registry, settings, error));
                foreach (var name in missing.Keys.Where(name => !found.ContainsKey(name)))
                {
                    TakeCached(name, versions[name]);
                }

                return found;
            }

            cache.SaveAdvisoriesOffered(registry, Now, answer.Offered);
            if (!answer.Offered)
            {
                notes.Add(NoAdvisories(reading.Registry));
                return found;
            }

            foreach (var (name, used) in chunk)
            {
                var listed = answer.Packages.GetValueOrDefault(name) ?? [];
                var at = Now;
                cache.SaveAdvisories(registry, name, new(at, used, listed));
                reading.Times.Add(at);
                found[name] = listed;
            }
        }

        return found;
    }

    /// <summary>The versions in use, then those the cached advisories still cover.</summary>
    private string[] AskedFor(string registry, string name, IReadOnlyList<string> used)
    {
        var covered =
            cache.Advisories(registry, name) is { } cached && Usable(cached.Fetched, PackageLookupMode.CacheOnly)
                ? cached.Versions
                : [];
        return [.. used, .. covered.Except(used, StringComparer.Ordinal).Take(Math.Max(0, MostVersions - used.Count))];
    }

    private static string NoAdvisories(NpmRegistryEntry registry) =>
        $"{NpmSettings.Display(registry.Location)} ({registry.Key}) does not answer npm's advisories endpoint: "
        + "its packages show newer versions and deprecations but no vulnerabilities";

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    private static string Serialize(NpmManifest manifest)
    {
        var node = new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = manifest.Name,
            ["version"] = manifest.Version,
            ["description"] = manifest.Description,
            ["license"] = manifest.License,
            ["deprecated"] = manifest.Deprecated,
        };
        var dependencies = new System.Text.Json.Nodes.JsonObject();
        foreach (var (name, range) in manifest.Dependencies)
        {
            dependencies[name] = range;
        }

        node["dependencies"] = dependencies;
        return node.ToJsonString();
    }

    private static string SerializeSearch(IReadOnlyList<NpmSearchHit> hits) =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["objects"] = new System.Text.Json.Nodes.JsonArray([
                .. hits.Select(hit =>
                    (System.Text.Json.Nodes.JsonNode)
                        new System.Text.Json.Nodes.JsonObject
                        {
                            ["package"] = new System.Text.Json.Nodes.JsonObject
                            {
                                ["name"] = hit.Name,
                                ["version"] = hit.Version,
                                ["description"] = hit.Description,
                                ["date"] = hit.Date,
                            },
                        }
                ),
            ]),
        }.ToJsonString();

    /// <summary>What tells requests with different CAs beside the system's store apart, so none waits for the other's.</summary>
    private static string Trust(NpmSettings settings, string registry) =>
        settings.AuthoritiesFor(new Uri(registry))?.Key ?? "";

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

    /// <summary>
    /// One registry's part of a lookup: once it could not be read, the rest of its packages come from the cache
    /// alone, so an unreachable registry costs one timeout rather than one per package.
    /// </summary>
    private sealed class Reading(NpmRegistryEntry registry, PackageLookupMode mode, bool rethrow = false)
    {
        private readonly List<PackageSourceProblem> _problems = [];

        public NpmRegistryEntry Registry => registry;

        /// <summary>A check of a registry that failed goes on as a cache-only lookup.</summary>
        public PackageLookupMode Mode =>
            mode is PackageLookupMode.Refresh && Failed ? PackageLookupMode.CacheOnly : mode;

        /// <summary>A check takes answers given since then: its own.</summary>
        public DateTimeOffset Since { get; init; } = DateTimeOffset.MaxValue;

        /// <summary>When the answers used were given.</summary>
        public AnswerTimes Times { get; init; } = new();

        public bool Rethrow => rethrow;

        public bool Failed { get; private set; }

        public IReadOnlyList<PackageSourceProblem> Problems()
        {
            lock (_problems)
            {
                return [.. _problems];
            }
        }

        public void Fail(PackageSourceProblem problem)
        {
            lock (_problems)
            {
                Failed = true;
                _problems.Add(problem);
            }
        }
    }
}
