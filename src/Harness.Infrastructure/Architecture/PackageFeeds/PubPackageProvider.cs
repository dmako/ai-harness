using System.Text;
using Harness.Core.Architecture;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>Where the built-in pub provider reads from: the machine's settings it shares with package checks.</summary>
/// <param name="GlobalConfigurationPath">The machine's config.toml: the pub cache is beside it.</param>
/// <param name="Enabled">False when [architecture.packages] enabled = false: pub.dev is not read.</param>
/// <param name="Offline">True with HARNESS_PUB_OFFLINE: the cache alone.</param>
public sealed record PubProviderOptions(
    string GlobalConfigurationPath,
    bool Enabled = true,
    bool Offline = false,
    HttpClient? Http = null,
    string Location = PubRegistry.Location
);

/// <summary>
/// The built-in pub provider (TASK-0314; provider type builtin, registered as 'pub'): package_api's search and info
/// answered by harness itself from pub.dev (<see cref="PubMetadata"/>). A package the repository takes from elsewhere
/// (an SDK, git, a path, another server, its own workspace) is refused without a request. Info without a version
/// describes the version the repository uses (its lock file's, else the newest one its constraint allows), else the
/// newest stable one.
/// </summary>
public sealed class PubPackageProvider(string name, string root, PubProviderOptions options) : IProvider
{
    public string Name => name;

    public IReadOnlyList<CapabilityInfo> Capabilities() =>
        [
            .. PackageTools.Pub.Offered.Select(capability => new CapabilityInfo(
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
        var offline = options.Offline ? "; HARNESS_PUB_OFFLINE: the cache only" : "";
        return ValueTask.FromResult(
            options.Enabled
                ? new ProviderHealth("ready", "built-in: pub's repository protocol from " + options.Location + offline)
                : new ProviderHealth(
                    "unavailable",
                    "built-in: package lookups are off ([architecture.packages] enabled = false)",
                    "set [architecture.packages] enabled = true, or [providers.pub] enabled = false to stop offering it"
                )
        );
    }

    public async Task<ProviderResult> ExecuteAsync(
        ProviderRequest request,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PackageTools.Pub.Offered.Contains(request.Capability, StringComparer.Ordinal))
        {
            throw new UnsupportedCapabilityException();
        }

        if (!options.Enabled)
        {
            return Failed(request.Capability, "package lookups are off ([architecture.packages] enabled = false)");
        }

        var search = request.Capability is Core.Providers.Capabilities.PackageSearch;
        var withheld = await RepositoryPackages
            .WithheldAsync(root, search ? request.Query : request.Package, Name, search, cancellationToken)
            .ConfigureAwait(false);
        if (withheld.Length > 0)
        {
            return Failed(request.Capability, withheld);
        }

        var metadata = new PubMetadata(
            PubMetadata.CacheFor(options.GlobalConfigurationPath),
            options.Http ?? PubRegistry.Patient,
            location: options.Location
        );
        var mode = options.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network;
        try
        {
            return NpmPackageProvider.Sized(
                search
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

    private ProviderResult Failed(string capability, string message) =>
        new()
        {
            Provider = Name,
            Capability = capability,
            Error = new ProviderException(
                Name,
                message,
                capability is Core.Providers.Capabilities.PackageSearch ? "search" : "package"
            ),
        };

    /// <summary>The names pub.dev's search finds: it gives neither versions nor descriptions, which info does.</summary>
    private async Task<ProviderResult> SearchAsync(
        PubMetadata metadata,
        PackageLookupMode mode,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var limit = request.Limit > 0 ? request.Limit : 20;
        var names = await metadata.SearchAsync(request.Query, limit + 1, mode, token).ConfigureAwait(false);
        if (names is null)
        {
            return Failed(
                request.Capability,
                $"HARNESS_PUB_OFFLINE is set and the cache has no answer of {options.Location} for this search"
            );
        }

        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Items =
            [
                .. names
                    .Take(limit)
                    .Select(package => new ProviderItem
                    {
                        Kind = "package",
                        Name = package,
                        Provider = Name,
                        Tool = "search",
                        Path = options.Location,
                    }),
            ],
            Truncated = names.Count > limit,
        };
    }

    private async Task<ProviderResult> InfoAsync(
        PubMetadata metadata,
        PackageLookupMode mode,
        ProviderRequest request,
        CancellationToken token
    )
    {
        var id = request.Package.Trim();
        if (!PubRegistry.IsName(id))
        {
            return Failed(request.Capability, $"{id} is no pub package name (letters, digits and _)");
        }

        if (await metadata.PackageAsync(id, mode, token).ConfigureAwait(false) is not { } package)
        {
            return Failed(
                request.Capability,
                mode is PackageLookupMode.CacheOnly
                    ? $"{id} is not in the cache of {options.Location} (HARNESS_PUB_OFFLINE is set)"
                    : $"{id} not found in {options.Location}"
            );
        }

        var inventory = await RepositoryPackages.InventoryAsync(root, token).ConfigureAwait(false);
        var uses = RepositoryPackages.Uses(inventory, PackageEcosystem.Pub, id);
        var (version, why) = Chosen(request.Version.Trim(), uses, package);
        if (version is null)
        {
            return Failed(
                request.Capability,
                $"{id} has no version {request.Version.Trim()} in {options.Location}; newest: "
                    + string.Join(", ", Versions(package.Offered).TakeLast(10).Select(v => v.Text))
            );
        }

        var manifest = await metadata.ManifestAsync(package, version.Text, mode, token).ConfigureAwait(false);
        return new()
        {
            Provider = Name,
            Capability = request.Capability,
            Text = Described(package, version, why, manifest),
        };
    }

    private string Described(PubPackage package, PubVersion version, string why, PubManifest? manifest)
    {
        var status = package.Status(version);
        var text = new StringBuilder();
        text.Append(package.Listing.Name).Append(' ').Append(version.Text).Append(" (").Append(options.Location);
        text.Append(status.Latest is { } latest ? "; newer: " + latest : "").Append(")\n");
        Line("Version", why);
        Line("Retracted", status.Retracted ? "this version was retracted by its publisher: do not use it" : "");
        Line("Deprecated", status.Deprecation ?? "");
        Line("Description", NpmPackageProvider.Shorten(manifest?.Description ?? "", 1000));
        Line("Repository", manifest?.Repository ?? "");
        Line("Published", PackageDocuments.Day(package.Release(version.Text)?.Published ?? ""));
        Line("Dart SDK", manifest?.Sdk ?? "");
        PackageDocuments.AppendVulnerabilities(text, status.Vulnerabilities, " none known");
        Line(
            "Dependencies",
            manifest switch
            {
                null => "unknown (this version's pubspec is not known)",
                { Dependencies.Count: 0 } => "none",
                _ => string.Join(
                    ", ",
                    manifest
                        .Dependencies.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                        .Select(pair => (pair.Key + " " + pair.Value).Trim())
                ),
            }
        );
        PackageDocuments.AppendVersions(text, [.. Versions(package.Offered).Select(v => v.Text)]);
        Line(
            "Retracted versions",
            string.Join(
                ", ",
                Versions(package.Listing.Versions.Where(release => release.Retracted).Select(r => r.Version))
                    .Select(v => v.Text)
            )
        );
        return text.ToString();

        void Line(string label, string value) => NpmPackageProvider.Line(text, label, value);
    }

    private static PubVersion[] Versions(IEnumerable<string> versions) =>
        [.. versions.Select(PubVersion.Parse).OfType<PubVersion>().Order()];

    /// <summary>The newest version a constraint allows: a stable one if any, as pub chooses.</summary>
    private static PubVersion? Newest(PubVersion[] versions, string constraint) =>
        PubConstraint.Parse(constraint) is { } range
            ? versions.Where(range.Contains).OrderBy(version => !version.IsPrerelease).ThenBy(v => v).LastOrDefault()
            : null;

    /// <summary>
    /// The version info describes, and why: the one asked for (a version, or the newest a constraint allows); else the
    /// one the repository uses; else the newest stable one.
    /// </summary>
    private static (PubVersion? Version, string Why) Chosen(
        string asked,
        IReadOnlyList<PackageUse> uses,
        PubPackage package
    )
    {
        var offered = Versions(package.Offered);
        if (asked.Length > 0 && asked is not "latest")
        {
            if (package.Release(asked) is not null && PubVersion.Parse(asked) is { } exact)
            {
                return (exact, "");
            }

            return Newest(offered, asked) is { } newest ? (newest, "the newest matching " + asked) : (null, "");
        }

        foreach (var use in asked.Length > 0 ? [] : uses.Where(use => use.Package.Source is PackageSources.Registry))
        {
            if (PubVersion.Parse(use.Package.Version) is { } installed)
            {
                return (installed, $"the one {use.Manifest.Path} uses ({use.Manifest.Lock})");
            }

            if (Newest(offered, use.Package.Declared) is { } allowed)
            {
                var declared = use.Package.Declared.Length > 0 ? use.Package.Declared : "any";
                return (allowed, $"the newest matching {declared} of {use.Manifest.Path} (no lock file says which)");
            }
        }

        return (Newest(offered, "any"), "the newest stable");
    }
}
