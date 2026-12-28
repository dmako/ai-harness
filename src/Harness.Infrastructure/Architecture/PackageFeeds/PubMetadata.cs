using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A package's listing with the advisories that still stand.</summary>
public sealed record PubPackage(PubListing Listing, IReadOnlyList<PackageAdvisory> Advisories)
{
    /// <summary>The versions its publisher has not retracted.</summary>
    public IEnumerable<string> Offered =>
        Listing.Versions.Where(release => !release.Retracted).Select(release => release.Version);

    public PubRelease? Release(string version) =>
        Listing.Versions.FirstOrDefault(release => release.Version == version);

    /// <summary>"discontinued" with what replaces it, or null.</summary>
    public string? Discontinued =>
        Listing switch
        {
            { Discontinued: false } => null,
            { ReplacedBy.Length: > 0 } => "discontinued, replaced by " + Listing.ReplacedBy,
            _ => "discontinued, no replacement named",
        };

    /// <summary>What it says of the version in use; retracted versions are neither newer ones nor fixes.</summary>
    public PackageStatus Status(PackageVersion version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return new(
            Listing.Name,
            version.Text,
            PackageCheck.NewerStable(version, Offered)?.Text,
            PackageCheck.Vulnerable(version, Advisories, Offered)
        )
        {
            Ecosystem = PackageEcosystem.Pub,
            Deprecation = Discontinued,
            Retracted = Release(version.Text)?.Retracted ?? false,
        };
    }
}

/// <summary>
/// Newer versions, retractions, discontinued packages and known vulnerabilities of pub packages from pub.dev
/// (TASK-0314), with a cache on disk as npm's: an answer is kept 24 h, and a cache-only lookup (sync's findings,
/// HARNESS_PUB_OFFLINE) uses one up to a week old. Check now (TASK-0327) asks again whatever the age; what pub.dev
/// then does not answer comes from the cache. Whoever calls it gives only packages that come from pub.dev
/// (<see cref="InventoryLookup"/>, <see cref="RepositoryPackages.WithheldAsync"/>).
/// </summary>
public sealed class PubMetadata(
    NpmMetadataCache cache,
    HttpClient? http = null,
    Func<DateTimeOffset>? clock = null,
    string location = PubRegistry.Location,
    RegistryCalls? calls = null
)
{
    private readonly PubRegistry _registry = new(http ?? PubRegistry.Default, location);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <param name="calls">Counts the requests of a lookup harness makes itself; null for nobody.</param>
    public static PubMetadata For(
        string globalConfigurationPath,
        HttpClient? http = null,
        RegistryCalls? calls = null,
        Func<DateTimeOffset>? clock = null
    ) => new(CacheFor(globalConfigurationPath), http, clock, calls: calls);

    /// <summary>
    /// The cache beside the machine's configuration (cache/pub): packages/ (versions and advisories, never pubspecs),
    /// and for package_api manifests/ and search/.
    /// </summary>
    public static NpmMetadataCache CacheFor(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "cache", "pub"));

    /// <summary>Whether this process must not read pub.dev (HARNESS_PUB_OFFLINE=1): the cache alone.</summary>
    public static bool Offline =>
        Environment.GetEnvironmentVariable("HARNESS_PUB_OFFLINE") is { Length: > 0 } value
        && value is not ("0" or "false");

    /// <summary>
    /// The status of each package at the version it is used in, keyed by <see cref="PackageEcosystem.Key"/> of pub.
    /// Once pub.dev cannot be reached the rest comes from the cache alone, so it costs one timeout.
    /// </summary>
    public async Task<PackageLookup> LookupAsync(
        IEnumerable<(string Name, string Version)> packages,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(packages);
        var wanted = packages
            .Select(package => (package.Name, Version: PackageEcosystem.Pub.InUse(package.Version)))
            .Where(package => PubRegistry.IsName(package.Name) && package.Version is not null)
            .DistinctBy(package => PackageEcosystem.Pub.Key(package.Name, package.Version!.Text))
            .ToArray();
        PackageSourceProblem? problem = null;
        var unreachable = false;
        AnswerTimes times = new();
        using var gate = new SemaphoreSlim(6);
        var read = await Task.WhenAll(
                wanted
                    .Select(package => package.Name)
                    .Distinct(StringComparer.Ordinal)
                    .Select(async name =>
                    {
                        await gate.WaitAsync(token).ConfigureAwait(false);
                        var from = Volatile.Read(ref unreachable) ? PackageLookupMode.CacheOnly : mode;
                        try
                        {
                            return (
                                Name: name,
                                Package: await ReadAsync(name, from, token, times).ConfigureAwait(false)
                            );
                        }
                        catch (PackageSourceException error)
                        {
                            Interlocked.CompareExchange(ref problem, PackageSourceProblem.Pub(location, error), null);
                            // an answer that cannot be read says nothing of the next package's
                            if (error.Kind is not "invalid")
                            {
                                Volatile.Write(ref unreachable, true);
                            }

                            return (
                                Name: name,
                                Package: from is PackageLookupMode.Refresh
                                    ? await ReadAsync(name, PackageLookupMode.CacheOnly, token, times)
                                        .ConfigureAwait(false)
                                    : null
                            );
                        }
                        finally
                        {
                            gate.Release();
                        }
                    })
            )
            .ConfigureAwait(false);
        var known = read.ToDictionary(item => item.Name, item => item.Package, StringComparer.Ordinal);
        return new(
            wanted
                .Select(package => known[package.Name]?.Status(package.Version!))
                .OfType<PackageStatus>()
                .ToDictionary(status => status.Key, StringComparer.Ordinal),
            problem is null ? [] : [problem],
            []
        )
        {
            Checked = times.Oldest,
        };
    }

    /// <summary>A package's versions and advisories; null when pub.dev or a cache-only lookup does not have it.</summary>
    public Task<PubPackage?> PackageAsync(string name, PackageLookupMode mode, CancellationToken token) =>
        Named(() => ReadAsync(name, mode, token));

    /// <summary>What a version's pubspec says: from the package just read, the cache, or pub.dev again; else null.</summary>
    public async Task<PubManifest?> ManifestAsync(
        PubPackage package,
        string version,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(package);
        var name = package.Listing.Name;
        var key = name + "@" + version;
        if (package.Release(version)?.Manifest is { } manifest)
        {
            SaveManifest(key, manifest);
            return manifest;
        }

        if (cache.Document(location, "manifests", key) is { } cached && Usable(cached.Fetched, mode))
        {
            return Parsed(cached.Text, PubRegistry.ParseManifest);
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        var listing = await Named(() => _registry.ListingAsync(name, token)).ConfigureAwait(false);
        manifest = listing?.Versions.FirstOrDefault(release => release.Version == version)?.Manifest;
        if (manifest is not null)
        {
            SaveManifest(key, manifest);
        }

        return manifest;
    }

    /// <summary>Up to <paramref name="size"/> names pub.dev's search finds; null when a cache-only lookup has none.</summary>
    public async Task<IReadOnlyList<string>?> SearchAsync(
        string text,
        int size,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(text);
        var asked = text.Trim();
        var key = asked + "|" + size;
        if (
            cache.Document(location, "search", key) is { } cached
            && Usable(cached.Fetched, mode)
            && Parsed(cached.Text, root => PubRegistry.ParseSearch(root).Names) is { } known
        )
        {
            return known;
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        List<string> names = [];
        var page = 1;
        while (page > 0 && names.Count < size)
        {
            var at = page;
            var (found, more) = await Named(() => _registry.SearchAsync(asked, at, token)).ConfigureAwait(false);
            names.AddRange(found.Except(names, StringComparer.Ordinal).ToArray());
            page = more && found.Count > 0 ? page + 1 : 0;
        }

        string[] answer = [.. names.Take(size)];
        cache.SaveDocument(
            location,
            "search",
            key,
            new JsonObject
            {
                ["packages"] = new JsonArray([
                    .. answer.Select(name => (JsonNode)new JsonObject { ["package"] = name }),
                ]),
            }.ToJsonString(),
            Now
        );
        return answer;
    }

    /// <summary>Why pub.dev cannot be read, or null when it can: an empty search, which names no package.</summary>
    public async Task<PackageSourceProblem?> CheckAsync(CancellationToken token)
    {
        try
        {
            await _registry.SearchAsync("", 1, token).ConfigureAwait(false);
            return null;
        }
        catch (PackageSourceException error)
        {
            return PackageSourceProblem.Pub(location, error);
        }
    }

    private Task<T> Named<T>(Func<Task<T>> read) =>
        PackageSourceException.NamingAsync(read, error => PackageSourceProblem.Pub(location, error));

    private bool Usable(DateTimeOffset fetched, PackageLookupMode mode) => PackageMetadata.Usable(Now, fetched, mode);

    /// <param name="times">Gets when the answer was given, if there is one.</param>
    private async Task<PubPackage?> ReadAsync(
        string name,
        PackageLookupMode mode,
        CancellationToken token,
        AnswerTimes? times = null
    )
    {
        var stored = cache.Document(location, "packages", name);
        var cached = stored is { Text.Length: > 0 } document
            ? Parsed(document.Text, root => new PubPackage(PubRegistry.ParseListing(root, name), Advisories(root)))
            : null;
        // an empty document says that pub.dev does not have the package
        if (stored is { } known && Usable(known.Fetched, mode) && (cached is not null || known.Text.Length is 0))
        {
            times?.Add(known.Fetched);
            return cached;
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        var package = await NpmMetadata
            .Shared(cache.Directory, "pub " + location + " " + name, () => FetchAsync(name, cached, token))
            .ConfigureAwait(false);
        times?.Add(Now);
        return package;
    }

    /// <summary>
    /// Reads the package and, as pub itself does, its advisories only when the listing says there are any; those
    /// cached are kept while the listing gives the same time of their last change.
    /// </summary>
    private async Task<PubPackage?> FetchAsync(string name, PubPackage? cached, CancellationToken token)
    {
        PubPackage? package = null;
        var read = await AskAsync(
                RegistryCalls.Versions,
                name,
                () => _registry.ListingAsync(name, token),
                found => found?.Versions.Count
            )
            .ConfigureAwait(false);
        if (read is { } listing)
        {
            var advisories = listing.AdvisoriesUpdated switch
            {
                "" => [],
                var updated when updated == cached?.Listing.AdvisoriesUpdated => cached.Advisories,
                _ => await AskAsync(
                        RegistryCalls.Vulnerabilities,
                        name,
                        () => _registry.AdvisoriesAsync(name, token),
                        found => found.Count
                    )
                    .ConfigureAwait(false),
            };
            package = new(listing, advisories);
        }

        cache.SaveDocument(location, "packages", name, package is null ? "" : Serialize(package), Now);
        return package;
    }

    private Task<T> AskAsync<T>(string kind, string query, Func<Task<T>> request, Func<T, int?> items) =>
        RegistryCalls.AskAsync(calls, PackageTools.PubProviderName, kind, query, request, items);

    /// <summary>What <paramref name="read"/> makes of a cached document; null when it is damaged.</summary>
    private static T? Parsed<T>(string json, Func<JsonElement, T> read)
        where T : class
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return read(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or PackageSourceException)
        {
            return null;
        }
    }

    /// <summary>The listing as pub.dev writes it without the pubspecs, and beside it the advisories as matched.</summary>
    private static string Serialize(PubPackage package) =>
        new JsonObject
        {
            ["name"] = package.Listing.Name,
            ["isDiscontinued"] = package.Listing.Discontinued,
            ["replacedBy"] = package.Listing.ReplacedBy,
            ["advisoriesUpdated"] = package.Listing.AdvisoriesUpdated,
            ["versions"] = new JsonArray([
                .. package.Listing.Versions.Select(release =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["version"] = release.Version,
                            ["retracted"] = release.Retracted,
                            ["published"] = release.Published,
                        }
                ),
            ]),
            ["affecting"] = new JsonArray([
                .. package.Advisories.Select(advisory =>
                    (JsonNode)
                        new JsonObject
                        {
                            ["severity"] = advisory.Severity,
                            ["url"] = advisory.Link,
                            ["versions"] = advisory.Versions,
                        }
                ),
            ]),
        }.ToJsonString();

    private static PackageAdvisory[] Advisories(JsonElement root) =>
        root.TryGetProperty("affecting", out var list) && list.ValueKind is JsonValueKind.Array
            ?
            [
                .. list.EnumerateArray()
                    .Select(item => new PackageAdvisory(
                        item.TryGetProperty("severity", out var severity) && severity.TryGetInt32(out var rank)
                            ? rank
                            : -1,
                        PubRegistry.Text(item, "url"),
                        PubRegistry.Text(item, "versions")
                    )),
            ]
            : throw new PackageSourceException("invalid", "a cached package has no advisories");

    private void SaveManifest(string key, PubManifest manifest)
    {
        JsonObject dependencies = [];
        foreach (var (name, constraint) in manifest.Dependencies)
        {
            dependencies[name] = constraint;
        }

        cache.SaveDocument(
            location,
            "manifests",
            key,
            new JsonObject
            {
                ["description"] = manifest.Description,
                ["repository"] = manifest.Repository,
                ["environment"] = new JsonObject { ["sdk"] = manifest.Sdk },
                ["dependencies"] = dependencies,
            }.ToJsonString(),
            Now
        );
    }
}
