using System.Globalization;
using System.Text;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>Where the built-in npm provider reads from: the machine's settings it shares with package checks.</summary>
/// <param name="GlobalConfigurationPath">The machine's config.toml: the npm cache is beside it.</param>
/// <param name="Enabled">False when [architecture.packages] enabled = false: no registry is read.</param>
/// <param name="Offline">True with HARNESS_NPM_OFFLINE: the cache alone.</param>
/// <param name="UserFile">The user's .npmrc: null for this system's, empty for none.</param>
/// <param name="GlobalFile">The global npmrc: null for this system's, empty for none.</param>
/// <param name="Environment">The environment npm settings read: null for this process's.</param>
public sealed record NpmProviderOptions(
    string GlobalConfigurationPath,
    bool Enabled = true,
    bool Offline = false,
    HttpClient? Http = null,
    string? UserFile = null,
    string? GlobalFile = null,
    IReadOnlyDictionary<string, string>? Environment = null
);

/// <summary>
/// The built-in npm provider (TASK-0289; provider type builtin, registered as 'npm'): package_api's search and info
/// answered by harness itself over the npm registry protocol (<see cref="NpmMetadata"/>), with no process to start.
/// Registries and credentials come from the npm configuration of the package folder whose package.json references
/// the package, else the repository root's (<see cref="NpmSettings"/>); a scoped name goes to its scope's registry.
/// Answers go through the npm cache package checks use; credentials never appear in them. Info without a version
/// describes the version the repository uses (its lock file's, else the newest one its range allows), else
/// dist-tags.latest.
/// </summary>
public sealed class NpmPackageProvider(string name, string root, NpmProviderOptions options) : IProvider
{
    /// <summary>The most characters of a description a search result shows.</summary>
    private const int DescriptionLength = 300;

    public string Name => name;

    public IReadOnlyList<CapabilityInfo> Capabilities() =>
        [
            .. PackageTools.Npm.Offered.Select(capability => new CapabilityInfo(
                capability,
                Name,
                "low",
                "medium",
                "live",
                "package"
            )),
        ];

    public ValueTask<ProviderHealth> HealthAsync(bool probe, CancellationToken cancellationToken = default)
    {
        if (!options.Enabled)
        {
            return ValueTask.FromResult(
                new ProviderHealth(
                    "unavailable",
                    "built-in: package lookups are off ([architecture.packages] enabled = false)",
                    "set [architecture.packages] enabled = true, or [providers.npm] enabled = false to stop offering it"
                )
            );
        }

        var settings = Settings(root);
        var detail =
            "built-in: npm registry protocol from "
            + string.Join(
                ", ",
                settings.Registries.Select(registry =>
                    NpmSettings.Display(registry.Location) + " (" + registry.Key + ")"
                )
            )
            + (options.Offline ? "; HARNESS_NPM_OFFLINE: the cache only" : "");
        return ValueTask.FromResult(
            settings.Errors.Count > 0
                ? new ProviderHealth("degraded", detail + "; " + settings.Errors[0], "fix that npm configuration")
                : new ProviderHealth("ready", detail)
        );
    }

    public async Task<ProviderResult> ExecuteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PackageTools.Npm.Offered.Contains(request.Capability, StringComparer.Ordinal))
        {
            throw new UnsupportedCapabilityException();
        }

        if (!options.Enabled)
        {
            return Failed(request.Capability, "package lookups are off ([architecture.packages] enabled = false)");
        }

        var metadata = new NpmMetadata(
            NpmMetadataCache.For(options.GlobalConfigurationPath),
            options.Http ?? NpmRegistry.Patient
        );
        var mode = options.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network;
        try
        {
            return Sized(
                request.Capability is Core.Providers.Capabilities.PackageSearch
                    ? await SearchAsync(metadata, mode, request, cancellationToken).ConfigureAwait(false)
                    : await InfoAsync(metadata, mode, request, cancellationToken).ConfigureAwait(false)
            );
        }
        catch (PackageSourceException error)
        {
            return Failed(request.Capability, error.Explanation);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private NpmSettings Settings(string folder) =>
        NpmSettings.Load(folder, options.UserFile, options.GlobalFile, options.Environment);

    /// <summary>The answer with its size, as the NuGet provider's (TASK-0276): UTF-8 bytes of text and items.</summary>
    internal static ProviderResult Sized(ProviderResult result) =>
        result with
        {
            Bytes =
                Size(result.Text)
                + result.Items.Sum(item =>
                    Size(item.Name) + Size(item.QualifiedName) + Size(item.Label) + Size(item.Snippet) + Size(item.Path)
                ),
        };

    private static int Size(string? text) => string.IsNullOrEmpty(text) ? 0 : Encoding.UTF8.GetByteCount(text);

    private ProviderResult Failed(string capability, string message) =>
        new()
        {
            Provider = Name,
            Capability = capability,
            Error = new ProviderException(
                Name,
                message,
                capability is Core.Providers.Capabilities.PackageSearch ? "search" : "packument"
            ),
        };

    private static string Where(NpmRegistryEntry registry) =>
        NpmSettings.Display(registry.Location) + " (" + registry.Key + ")";

    private async Task<ProviderResult> SearchAsync(
        NpmMetadata metadata,
        PackageLookupMode mode,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var limit = request.Limit > 0 ? request.Limit : 20;
        var settings = Settings(root);
        var registry = settings.RegistryFor(request.Query.Trim());
        var hits = await metadata.SearchAsync(settings, request.Query, limit + 1, mode, token).ConfigureAwait(false);
        if (hits is null)
        {
            return Failed(
                request.Capability,
                $"HARNESS_NPM_OFFLINE is set and the cache has no answer of {Where(registry)} for this search"
            );
        }

        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Items =
            [
                .. hits.Take(limit)
                    .Select(hit => new ProviderItem
                    {
                        Kind = "package",
                        Name = hit.Name,
                        Label = hit.Version,
                        Snippet =
                            Shorten(hit.Description)
                            + (hit.Date.Length > 0 ? " (published " + PackageDocuments.Day(hit.Date) + ")" : ""),
                        Provider = Name,
                        Tool = "search",
                        Path = NpmSettings.Display(registry.Location),
                    }),
            ],
            Truncated = hits.Count > limit,
        };
    }

    private async Task<ProviderResult> InfoAsync(
        NpmMetadata metadata,
        PackageLookupMode mode,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var package = request.Package.Trim();
        var inventory = await RepositoryPackages.InventoryAsync(root, token).ConfigureAwait(false);
        var uses = RepositoryPackages.Uses(inventory, PackageEcosystem.Npm, package);
        var settings = SettingsFor(uses);
        var registry = settings.RegistryFor(package);
        var packument = await metadata.PackumentAsync(settings, package, mode, token).ConfigureAwait(false);
        if (packument is null)
        {
            return Failed(
                request.Capability,
                mode is PackageLookupMode.CacheOnly
                    ? $"{package} is not in the cache of {Where(registry)} (HARNESS_NPM_OFFLINE is set)"
                    : $"{package} not found in {Where(registry)}"
            );
        }

        var versions = packument.Versions.Select(text => NpmVersion.Parse(text)).OfType<NpmVersion>().Order().ToArray();
        var (version, why) = Chosen(request.Version.Trim(), uses, packument, versions);
        if (version is null)
        {
            return Failed(
                request.Capability,
                $"{package} has no version {request.Version.Trim()} in {Where(registry)}; newest: "
                    + string.Join(", ", versions.Skip(Math.Max(0, versions.Length - 10)).Select(v => v.Text))
            );
        }

        var manifest = await metadata.ManifestAsync(settings, package, version, mode, token).ConfigureAwait(false);
        var lookup = await metadata.LookupAsync(settings, [(package, version)], mode, token).ConfigureAwait(false);
        var status = lookup.Packages.GetValueOrDefault(PackageEcosystem.Npm.Key(package, version));
        var published =
            version == packument.Latest
                ? await PublishedAsync(metadata, settings, package, version, mode, token).ConfigureAwait(false)
                : "";

        var text = new StringBuilder();
        Heading(text, package, version, registry, status);
        Line(text, "Version", why);
        About(text, manifest, published);
        Line(text, "Deprecated", Deprecation(version, packument, manifest, status));
        var vulnerabilities = status?.Vulnerabilities ?? [];
        // a registry without npm's advisories endpoint cannot say there are none
        var none = lookup.Notes.Count > 0 ? " unknown (" + lookup.Notes[0] + ")" : " none known";
        PackageDocuments.AppendVulnerabilities(text, vulnerabilities, none);
        Dependencies(text, manifest);
        DistTags(text, packument);
        PackageDocuments.AppendVersions(text, [.. versions.Select(v => v.Text)]);
        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Text = text.ToString(),
        };
    }

    /// <summary>The npm configuration of the package folder that uses it decides the registry, as npm would.</summary>
    private NpmSettings SettingsFor(IReadOnlyList<PackageUse> uses) =>
        Settings(
            uses.Count > 0
                ? Path.GetFullPath(Path.Combine(root, Path.GetDirectoryName(uses[0].Manifest.Path) ?? ""))
                : root
        );

    private static void Heading(
        StringBuilder text,
        string package,
        string version,
        NpmRegistryEntry registry,
        PackageStatus? status
    )
    {
        text.Append(package).Append(' ').Append(version).Append(" (registry: ").Append(Where(registry));
        if (status?.Latest is { } latest)
        {
            text.Append("; newer: ").Append(latest);
        }

        text.Append(")\n");
    }

    private static void About(StringBuilder text, NpmManifest? manifest, string published)
    {
        if (manifest is not null)
        {
            Line(text, "Description", Shorten(manifest.Description, 1000));
            Line(text, "License", manifest.License);
        }

        Line(text, "Published", published.Length > 0 ? PackageDocuments.Day(published) : "");
    }

    /// <summary>The version's deprecation message: its manifest's, else what the lookup or packument says.</summary>
    private static string Deprecation(
        string version,
        NpmPackument packument,
        NpmManifest? manifest,
        PackageStatus? status
    ) =>
        manifest?.Deprecated is { Length: > 0 } deprecated
            ? deprecated
            : status?.Deprecation ?? packument.Deprecations.GetValueOrDefault(version) ?? "";

    private static void Dependencies(StringBuilder text, NpmManifest? manifest)
    {
        if (manifest is null)
        {
            text.Append("(the registry offers no manifest for this version)\n");
            return;
        }

        text.Append("Dependencies:")
            .Append(
                manifest.Dependencies.Count is 0
                    ? " none"
                    : " "
                        + string.Join(
                            ", ",
                            manifest
                                .Dependencies.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                .Select(pair => (pair.Key + " " + pair.Value).Trim())
                        )
            )
            .Append('\n');
    }

    private static void DistTags(StringBuilder text, NpmPackument packument)
    {
        if (packument.Tags.Count > 0)
        {
            Line(
                text,
                "Dist-tags",
                string.Join(
                    ", ",
                    packument
                        .Tags.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => pair.Key + " " + pair.Value)
                )
            );
        }
    }

    /// <summary>
    /// The version info describes, and why: the one asked for (an exact version, a dist-tag or a range); else the one
    /// the repository uses (its lock file's, else the newest its declared range allows); else dist-tags.latest.
    /// </summary>
    private static (string? Version, string Why) Chosen(
        string asked,
        IReadOnlyList<PackageUse> uses,
        NpmPackument packument,
        NpmVersion[] versions
    )
    {
        if (asked.Length > 0)
        {
            if (versions.FirstOrDefault(version => version.Text == asked) is { } exact)
            {
                return (exact.Text, "");
            }

            if (packument.Tags.TryGetValue(asked, out var tagged))
            {
                return (tagged, "dist-tag " + asked);
            }

            return NpmRange.Parse(asked)?.MaxSatisfying(versions) is { } newest
                ? (newest.Text, "the newest matching " + asked)
                : (null, "");
        }

        foreach (var use in uses.Where(use => use.Package.Source is PackageSources.Registry))
        {
            if (use.Package.Version is { Length: > 0 } inUse && NpmVersion.Parse(inUse) is { } installed)
            {
                return (
                    installed.Text,
                    "the one "
                        + use.Manifest.Path
                        + " uses"
                        + (use.Manifest.Lock is { } lockFile ? " (" + lockFile + ")" : "")
                );
            }

            if (NpmRange.Parse(use.Package.Declared)?.MaxSatisfying(versions) is { } allowed)
            {
                return (
                    allowed.Text,
                    "the newest matching "
                        + use.Package.Declared
                        + " of "
                        + use.Manifest.Path
                        + " (no lock file says which)"
                );
            }
        }

        if (packument.Latest is { Length: > 0 } latest)
        {
            return (latest, "dist-tags.latest");
        }

        return (versions.Length > 0 ? versions[^1].Text : null, "the newest");
    }

    /// <summary>
    /// When the latest version was published, from the registry's search (which names it); empty when the search does
    /// not list the package or cannot be read.
    /// </summary>
    private static async Task<string> PublishedAsync(
        NpmMetadata metadata,
        NpmSettings settings,
        string package,
        string version,
        PackageLookupMode mode,
        CancellationToken token
    )
    {
        try
        {
            var hits = await metadata.SearchAsync(settings, package, 5, mode, token).ConfigureAwait(false);
            return hits?.FirstOrDefault(hit => hit.Name == package && hit.Version == version)?.Date ?? "";
        }
        catch (PackageSourceException)
        {
            return "";
        }
    }

    internal static void Line(StringBuilder text, string label, string value)
    {
        if (value.Length > 0)
        {
            text.Append(label).Append(": ").Append(value).Append('\n');
        }
    }

    internal static string Shorten(string text, int length = DescriptionLength)
    {
        var line = string.Join(' ', text.Split((char[])['\n', '\r'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return line.Length > length ? line[..(length - 1)].TrimEnd() + "…" : line;
    }
}
