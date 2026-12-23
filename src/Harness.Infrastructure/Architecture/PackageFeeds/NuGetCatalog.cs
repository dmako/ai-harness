using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Harness.Core.Architecture;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A package lookup that found nothing: why, with the sources asked and what they answered.</summary>
public sealed class PackageNotFoundException : Exception
{
    public PackageNotFoundException() { }

    public PackageNotFoundException(string message)
        : base(message) { }

    public PackageNotFoundException(string message, Exception innerException)
        : base(message, innerException) { }
}

/// <summary>A package version found on a source: the source, the version as it lists it and every version it has.</summary>
public sealed record PackageVersionFound(
    NuGetSource Source,
    NuGetService Service,
    string Version,
    IReadOnlyList<string> Versions
);

/// <summary>
/// A package version's files: from the machine's global packages folder when it is restored there, else from its
/// .nupkg (downloaded into the NuGet cache once, then read from there).
/// </summary>
public sealed class PackageFiles(string origin, IReadOnlyDictionary<string, Func<byte[]>> files)
{
    /// <summary>Where they come from: the .nupkg in the cache, or the restored folder.</summary>
    public string Origin => origin;

    /// <summary>The package's file paths ('/'-separated, as in the .nupkg).</summary>
    public IReadOnlyCollection<string> Paths => (IReadOnlyCollection<string>)files.Keys;

    public byte[] Read(string path) => files[path]();

    public bool Has(string path) => files.ContainsKey(path);

    public static PackageFiles FromArchive(string origin, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        Dictionary<string, Func<byte[]>> files = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            foreach (var entry in archive.Entries.Where(entry => entry.Length > 0 || entry.Name.Length > 0))
            {
                var path = Uri.UnescapeDataString(entry.FullName.Replace('\\', '/'));
                if (!Wanted(path) || entry.Length > 64L * 1024 * 1024)
                {
                    continue;
                }

                using var stream = entry.Open();
                using var copy = new MemoryStream();
                stream.CopyTo(copy);
                var bytes = copy.ToArray();
                files[path] = () => bytes;
            }
        }
        catch (InvalidDataException error)
        {
            throw new PackageSourceException("invalid", "the package is not a valid .nupkg: " + error.Message);
        }

        return new(origin, files);
    }

    public static PackageFiles FromFolder(string folder)
    {
        Dictionary<string, Func<byte[]>> files = new(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            var path = Path.GetRelativePath(folder, file).Replace('\\', '/');
            if (Wanted(path))
            {
                files[path] = () => File.ReadAllBytes(file);
            }
        }

        return new(folder, files);
    }

    /// <summary>
    /// The files read: assemblies and their documentation under lib/ and ref/, the nuspec, and every file in a skills
    /// folder (<see cref="PackageSkills"/>).
    /// </summary>
    private static bool Wanted(string path) =>
        path.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase) && !path.Contains('/', StringComparison.Ordinal)
        || PackageSkills.InSkillsFolder(path)
        || (
            path.StartsWith("lib/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("ref/", StringComparison.OrdinalIgnoreCase)
        )
            && (
                path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            );
}

/// <summary>
/// The built-in NuGet provider's reads (TASK-0268) over the sources the repository's NuGet configuration resolves to
/// (<see cref="NuGetSettings.SourcesFor"/>: &lt;clear/&gt;, disabled sources, package source mapping, credentials):
/// search through each source's SearchQueryService, a version's metadata through its registrations (else its .nuspec),
/// its known vulnerabilities from the advisory cache package checks keep, and its files from the global packages
/// folder or its .nupkg. Every answer goes through the NuGet cache with the package checks' freshness; a cache-only
/// catalog (HARNESS_NUGET_OFFLINE) reads nothing from the network.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Globalization",
    "CA1308:Normalize strings to uppercase",
    Justification = "NuGet's V3 protocol names packages and versions in lower case."
)]
public sealed class NuGetCatalog(
    PackageMetadata metadata,
    NuGetSettings settings,
    PackageLookupMode mode,
    string globalPackages = ""
)
{
    /// <summary>The machine's global packages folder (NUGET_PACKAGES, else ~/.nuget/packages).</summary>
    public static string DefaultGlobalPackages() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    private PackageMetadataCache Cache => metadata.Cache;

    /// <summary>The package's sources NuGet would read (http ones; a local folder is not read).</summary>
    private IReadOnlyList<NuGetSource> SourcesFor(string id) =>
        [.. settings.SourcesFor(id).Where(PackageMetadata.Http)];

    /// <summary>
    /// Packages matching the query from every enabled source, a package listed once (the first source's answer) and
    /// only from a source package source mapping lets it come from.
    /// </summary>
    public async Task<(IReadOnlyList<PackageSearchHit> Hits, IReadOnlyList<string> Problems)> SearchAsync(
        string query,
        int take,
        CancellationToken token
    )
    {
        List<PackageSearchHit> hits = [];
        List<string> problems = [];
        var sources = settings.Sources.Where(source => source.Enabled && PackageMetadata.Http(source)).ToArray();
        if (sources.Length is 0)
        {
            problems.Add("no enabled http(s) package source in " + Configured());
        }

        foreach (var source in sources)
        {
            try
            {
                if (
                    await metadata.ServiceForAsync(settings, source, mode, token).ConfigureAwait(false)
                    is not { } service
                )
                {
                    problems.Add($"{source.Key}: not in the cache (HARNESS_NUGET_OFFLINE)");
                    continue;
                }

                if (service.Search.Length is 0)
                {
                    problems.Add($"{source.Key}: offers no search service");
                    continue;
                }

                var location =
                    service.Search
                    + "?q="
                    + Uri.EscapeDataString(query)
                    + "&take="
                    + take.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + "&prerelease=false&semVerLevel=2.0.0";
                if (
                    await DocumentAsync(source, "search", Hash(location), location, token).ConfigureAwait(false)
                    is not { } json
                )
                {
                    problems.Add($"{source.Key}: no search answer in the cache (HARNESS_NUGET_OFFLINE)");
                    continue;
                }

                hits.AddRange(
                    PackageDocuments
                        .ParseSearch(json, source.Key)
                        .Where(hit => settings.SourcesFor(hit.Id).Any(allowed => allowed.Key == source.Key))
                );
            }
            catch (PackageSourceException error)
            {
                problems.Add(Named(source, error).Explanation);
            }
        }

        return ([.. hits.DistinctBy(hit => hit.Id, StringComparer.OrdinalIgnoreCase).Take(take)], problems);
    }

    /// <summary>
    /// The version of a package to read (the asked one, else the newest stable, else the newest) and the first source
    /// that has it; a package no allowed source has, or a version it does not list, is not found.
    /// </summary>
    public async Task<PackageVersionFound> FindAsync(string id, string version, CancellationToken token)
    {
        var sources = SourcesFor(id);
        if (sources.Count is 0)
        {
            throw new PackageNotFoundException(
                settings.Mapping.Count > 0 && settings.SourcesFor(id).Count is 0
                    ? $"package source mapping in {string.Join(", ", settings.MappingFiles)} gives {id} no source"
                    : $"no enabled http(s) package source for {id} in {Configured()}"
            );
        }

        List<string> problems = [];
        List<string> asked = [];
        foreach (var source in sources)
        {
            asked.Add(source.Key);
            try
            {
                if (
                    await metadata.ServiceForAsync(settings, source, mode, token).ConfigureAwait(false)
                    is not { } service
                )
                {
                    problems.Add($"{source.Key}: not in the cache");
                    continue;
                }

                var versions = await metadata
                    .VersionListAsync(settings, source, service, id, mode, token)
                    .ConfigureAwait(false);
                if (versions is null)
                {
                    continue;
                }

                if (Pick(versions, version) is { } listed)
                {
                    return new(source, service, listed, versions);
                }

                problems.Add($"{source.Key} has no version {version} of {id}");
            }
            catch (PackageSourceException error)
            {
                problems.Add(Named(source, error).Explanation);
            }
        }

        throw new PackageNotFoundException(
            $"package {id}{(version.Length > 0 ? " " + version : "")} not found on {string.Join(", ", asked)}"
                + (problems.Count > 0 ? " (" + string.Join("; ", problems) + ")" : "")
                + (mode is PackageLookupMode.CacheOnly ? "; HARNESS_NUGET_OFFLINE reads the cache only" : "")
        );
    }

    /// <summary>
    /// A version's metadata: its registration leaf when the source has registrations, else its .nuspec; null when the
    /// source has neither (or a cache-only catalog has not stored them).
    /// </summary>
    public Task<PackageDetails?> DetailsAsync(string id, PackageVersionFound found, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(found);
        return PackageSourceException.NamingAsync(
            () => ReadDetailsAsync(id, found, token),
            error => Named(found.Source, error)
        );
    }

    private async Task<PackageDetails?> ReadDetailsAsync(string id, PackageVersionFound found, CancellationToken token)
    {
        var lower = id.ToLowerInvariant();
        var wanted = NuGetVersion.Parse(found.Version);
        if (found.Service.Registrations.Length > 0)
        {
            var location = found.Service.Registrations.TrimEnd('/') + "/" + Uri.EscapeDataString(lower) + "/index.json";
            if (
                await DocumentAsync(found.Source, "registrations", lower, location, token).ConfigureAwait(false) is
                { } index
            )
            {
                foreach (var page in PackageDocuments.ParseRegistrationIndex(index))
                {
                    if (!Within(wanted, page))
                    {
                        continue;
                    }

                    var items = page.Items;
                    if (items is null && page.Location.Length > 0)
                    {
                        var text = await DocumentAsync(
                                found.Source,
                                "registrations",
                                lower + "-" + page.Lower + "-" + page.Upper,
                                page.Location,
                                token
                            )
                            .ConfigureAwait(false);
                        items = text is null ? null : PackageDocuments.ParseRegistrationPage(text);
                    }

                    if (items?.FirstOrDefault(item => Same(item.Version, found.Version)) is { } details)
                    {
                        return details;
                    }
                }
            }
        }

        // no registrations: the flat container's .nuspec
        var nuspec =
            found.Service.BaseAddress.TrimEnd('/')
            + "/"
            + Uri.EscapeDataString(lower)
            + "/"
            + Uri.EscapeDataString(found.Version.ToLowerInvariant())
            + "/"
            + Uri.EscapeDataString(lower)
            + ".nuspec";
        return
            await DocumentAsync(found.Source, "registrations", lower + "-" + found.Version + "-nuspec", nuspec, token)
                .ConfigureAwait(false)
                is { } xml
            ? PackageDocuments.ParseNuspec(xml)
            : null;
    }

    /// <summary>The version's known vulnerabilities, from the advisory cache package checks keep (and refresh).</summary>
    public async Task<PackageStatus?> StatusAsync(string id, string version, CancellationToken token)
    {
        var lookup = await metadata.LookupAsync(settings, [(id, version)], mode, token).ConfigureAwait(false);
        return lookup.Packages.GetValueOrDefault(PackageCheck.Key(id, version));
    }

    /// <summary>
    /// The version's files: the global packages folder's copy when it is restored there, else its .nupkg from the
    /// cache, downloaded from the source the first time.
    /// </summary>
    public Task<PackageFiles> FilesAsync(string id, PackageVersionFound found, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(found);
        return PackageSourceException.NamingAsync(
            () => ReadFilesAsync(id, found, token),
            error => Named(found.Source, error)
        );
    }

    private async Task<PackageFiles> ReadFilesAsync(string id, PackageVersionFound found, CancellationToken token)
    {
        var lower = id.ToLowerInvariant();
        var version = found.Version.ToLowerInvariant();
        if (Restored(lower, version) is { } restored)
        {
            return restored;
        }

        var path = Cache.PackagePath(found.Source.Location, lower, version);
        if (File.Exists(path))
        {
            return PackageFiles.FromArchive(path, await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            throw new PackageNotFoundException(
                $"{id} {found.Version} is not downloaded yet and HARNESS_NUGET_OFFLINE reads the cache only"
            );
        }

        var location =
            found.Service.BaseAddress.TrimEnd('/')
            + "/"
            + Uri.EscapeDataString(lower)
            + "/"
            + Uri.EscapeDataString(version)
            + "/"
            + Uri.EscapeDataString(lower)
            + "."
            + Uri.EscapeDataString(version)
            + ".nupkg";
        var credential = settings.Credentials.GetValueOrDefault(found.Source.Key);
        var content =
            await PackageMetadata
                .Shared("package " + location, () => metadata.Feed.BytesAsync(location, credential, token))
                .ConfigureAwait(false)
            ?? throw new PackageNotFoundException(
                $"{found.Source.Key} lists {id} {found.Version} but has no .nupkg for it"
            );
        var files = PackageFiles.FromArchive(path, content);
        Cache.SavePackage(found.Source.Location, lower, version, content);
        return files;
    }

    /// <summary>
    /// The files of a version already on this machine, with no source asked: its restored copy in the global packages
    /// folder, else its .nupkg in the cache from any source the package may come from; null when neither has it.
    /// </summary>
    public async Task<PackageFiles?> LocalFilesAsync(string id, string version, CancellationToken token)
    {
        var lower = id.ToLowerInvariant();
        var normalized = NuGetVersion.Parse(version) is { } parsed ? Normalized(parsed) : version.ToLowerInvariant();
        if (Restored(lower, normalized) is { } restored)
        {
            return restored;
        }

        foreach (var source in SourcesFor(id))
        {
            var path = Cache.PackagePath(source.Location, lower, normalized);
            if (File.Exists(path))
            {
                return PackageFiles.FromArchive(path, await File.ReadAllBytesAsync(path, token).ConfigureAwait(false));
            }
        }

        return null;
    }

    /// <summary>A version as NuGet names its folders: three numbers at least (the fourth when not 0), lower case.</summary>
    private static string Normalized(NuGetVersion version)
    {
        var numbers = version.Numbers.Take(version.Numbers[3] is 0 ? 3 : 4);
        var text = string.Join('.', numbers.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return (version.IsPrerelease ? text + "-" + string.Join('.', version.Labels) : text).ToLowerInvariant();
    }

    /// <summary>The restored copy of a version in the global packages folder, null when it is not restored there.</summary>
    private PackageFiles? Restored(string lower, string version)
    {
        if (globalPackages.Length is 0)
        {
            return null;
        }

        var restored = Path.Combine(globalPackages, lower, version);
        return
            File.Exists(Path.Combine(restored, ".nupkg.metadata"))
            || File.Exists(Path.Combine(restored, lower + ".nuspec"))
            ? PackageFiles.FromFolder(restored)
            : null;
    }

    /// <summary>
    /// A document of a source, from the cache while it is fresh, else read again (a cache-only catalog keeps to the
    /// cache); null when the source does not have it or the cache has not.
    /// </summary>
    private async Task<string?> DocumentAsync(
        NuGetSource source,
        string kind,
        string name,
        string location,
        CancellationToken token
    )
    {
        if (Cache.Document(source.Location, kind, name) is { } cached && metadata.IsUsable(cached.Fetched, mode))
        {
            return cached.Text.Length > 0 ? cached.Text : null;
        }

        if (mode is PackageLookupMode.CacheOnly)
        {
            return null;
        }

        var credential = settings.Credentials.GetValueOrDefault(source.Key);
        var text = await PackageMetadata
            .Shared(kind + " " + location, () => metadata.Feed.OptionalTextAsync(location, credential, token))
            .ConfigureAwait(false);
        // a document the source does not have is stored empty, so it is not asked for again while fresh
        Cache.SaveDocument(source.Location, kind, name, text ?? "");
        return text;
    }

    private PackageSourceProblem Named(NuGetSource source, PackageSourceException error) =>
        error.Problem ?? PackageSourceProblem.NuGet(source, settings.Credentials.GetValueOrDefault(source.Key), error);

    private string Configured() =>
        settings.Files.Count > 0 || settings.UserFile.Length > 0
            ? string.Join(", ", settings.Files.Append(settings.UserFile).Where(file => file.Length > 0))
            : "the NuGet configuration";

    /// <summary>The listed version to read: the asked one (as NuGet compares versions), else the newest stable, else the newest.</summary>
    private static string? Pick(IReadOnlyList<string> versions, string asked)
    {
        var parsed = versions
            .Select(text => (Text: text, Version: NuGetVersion.Parse(text)))
            .Where(pair => pair.Version is not null)
            .ToArray();
        if (asked.Length > 0)
        {
            var wanted = NuGetVersion.Parse(asked);
            return parsed.FirstOrDefault(pair => wanted is not null && pair.Version == wanted).Text
                ?? versions.FirstOrDefault(text => text.Equals(asked, StringComparison.OrdinalIgnoreCase));
        }

        return parsed.Where(pair => !pair.Version!.IsPrerelease).OrderBy(pair => pair.Version).LastOrDefault().Text
            ?? parsed.OrderBy(pair => pair.Version).LastOrDefault().Text;
    }

    private static bool Same(string left, string right) =>
        NuGetVersion.Parse(left) is { } a && NuGetVersion.Parse(right) is { } b
            ? a == b
            : left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private static bool Within(NuGetVersion? version, RegistrationPage page) =>
        version is null
        || (NuGetVersion.Parse(page.Lower) is not { } lower || lower <= version)
            && (NuGetVersion.Parse(page.Upper) is not { } upper || version <= upper);

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
}
