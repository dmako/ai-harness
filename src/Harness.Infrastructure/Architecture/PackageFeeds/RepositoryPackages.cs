using System.Collections.Concurrent;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Core.Workspaces;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>One manifest's direct reference to a package.</summary>
public sealed record PackageUse(PackageManifest Manifest, InventoryPackage Package);

/// <summary>
/// The repository's package inventory as package_api reads it (TASK-0289): which ecosystem's manifests reference a
/// package, and the version they use. An inventory is read once and kept for a short while, so the questions of one
/// session do not walk the repository each time.
/// </summary>
public static class RepositoryPackages
{
    /// <summary>How long a read inventory answers before the repository is read again.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromSeconds(30);

    private static readonly ConcurrentDictionary<
        string,
        (DateTimeOffset Read, PackageInventory? Inventory)
    > Inventories = new(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, (DateTimeOffset Read, bool Uses)> PubUse = new(
        StringComparer.Ordinal
    );

    /// <summary>
    /// The repository's package inventory (every manifest's direct packages); empty when the repository cannot be
    /// read.
    /// </summary>
    public static async Task<PackageInventory> InventoryAsync(string root, CancellationToken token) =>
        await ReadAsync(root, token).ConfigureAwait(false) ?? PackageInventory.Empty;

    /// <summary>The inventory, or null when the repository cannot be read.</summary>
    private static async Task<PackageInventory?> ReadAsync(string root, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(root);
        var key = Path.GetFullPath(root);
        if (Inventories.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Read < Kept)
        {
            return cached.Inventory;
        }

        PackageInventory? inventory;
        try
        {
            var member = new WorkspaceMember("", key, key);
            inventory = await new ArchitectureReader([member]).InventoryAsync(member, token).ConfigureAwait(false);
        }
        catch (Exception error)
            when (Workspaces.WorkspaceEvidenceReader.ReadError(error) || error is InvalidOperationException)
        {
            inventory = null;
        }

        Inventories[key] = (DateTimeOffset.UtcNow, inventory);
        return inventory;
    }

    /// <summary>Each manifest's direct reference to the package, by the ecosystem's name rules.</summary>
    public static IReadOnlyList<PackageUse> Uses(PackageInventory inventory, PackageEcosystem ecosystem, string package)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(ecosystem);
        return
        [
            .. inventory
                .Of(ecosystem)
                .SelectMany(manifest =>
                    manifest
                        .Packages.Where(used => ecosystem.Names.Equals(used.Name, package))
                        .Select(used => new PackageUse(manifest, used))
                ),
        ];
    }

    /// <summary>
    /// The ecosystems package_api serves (by name: nuget, npm, pub) whose manifests reference the package directly; pub's
    /// count only where they take it from pub.dev.
    /// </summary>
    public static IReadOnlyList<string> Ecosystems(PackageInventory inventory, string package)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return
        [
            .. PackageEcosystem
                .All.Where(ecosystem =>
                    PackageTools.Ecosystems.Contains(ecosystem.Name, StringComparer.Ordinal)
                    && Uses(inventory, ecosystem, package)
                        .Any(use =>
                            !ReferenceEquals(ecosystem, PackageEcosystem.Pub)
                            || use.Package.Source is PackageSources.Registry
                        )
                )
                .Select(ecosystem => ecosystem.Name),
        ];
    }

    /// <summary>
    /// Whether the repository has a pubspec.yaml: from git's file list, else (no git repository) from folders down to
    /// four below the root.
    /// </summary>
    public static async Task<bool> UsesPubAsync(string root, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(root);
        var key = Path.GetFullPath(root);
        if (PubUse.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Read < Kept)
        {
            return cached.Uses;
        }

        bool uses;
        try
        {
            var repository = await AnalysisRepository.OpenAsync(key, token).ConfigureAwait(false);
            uses = repository.Files.Any(file => Path.GetFileName(file) is "pubspec.yaml");
        }
        catch (Exception error)
            when (Workspaces.WorkspaceEvidenceReader.ReadError(error) || error is InvalidOperationException)
        {
            uses =
                Directory.Exists(key)
                && Directory
                    .EnumerateFiles(
                        key,
                        "pubspec.yaml",
                        new EnumerationOptions
                        {
                            RecurseSubdirectories = true,
                            MaxRecursionDepth = 4,
                            IgnoreInaccessible = true,
                        }
                    )
                    .Any();
        }

        PubUse[key] = (DateTimeOffset.UtcNow, uses);
        return uses;
    }

    /// <summary>
    /// Why no registry may be asked about a name (TASK-0314), or empty when one may: the repository has it only as a
    /// pub package that is not pub.dev's, so asking would tell a public server the name of private code. A name its
    /// NuGet or npm manifests use too is theirs to ask about, but not pub.dev's.
    /// </summary>
    /// <param name="name">The package asked about, or a search's whole text.</param>
    /// <param name="ecosystem">The ecosystem asked for; empty for none.</param>
    /// <param name="search">A search: the names of the SDK's own packages (flutter) are public words there.</param>
    public static async Task<string> WithheldAsync(
        string root,
        string name,
        string ecosystem,
        bool search,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(ecosystem);
        if (name.Trim().Length is 0 || !await UsesPubAsync(root, token).ConfigureAwait(false))
        {
            return "";
        }

        return await ReadAsync(root, token).ConfigureAwait(false) is { } inventory
            ? Withheld(inventory, name, ecosystem, search)
            : "the repository's packages cannot be read, so harness cannot tell a private pub package from a public "
                + "one: nothing was asked";
    }

    /// <summary>As <see cref="WithheldAsync"/>, of an inventory already read.</summary>
    public static string Withheld(PackageInventory inventory, string name, string ecosystem, bool search)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        ArgumentNullException.ThrowIfNull(name);
        // name@version names the package too
        var package = name.Trim();
        package = package.IndexOf('@', StringComparison.Ordinal) is > 0 and var at ? package[..at].Trim() : package;
        if (PrivatePub(inventory, package) is not { } found || search && found.Source is PackageSources.Sdk)
        {
            return "";
        }

        var others = new[] { PackageEcosystem.NuGet, PackageEcosystem.Npm };
        if (
            ecosystem != PackageEcosystem.Pub.Name
            && Array.Exists(
                others,
                other => Uses(inventory, other, package).Any(use => use.Package.Source is PackageSources.Registry)
            )
        )
        {
            return "";
        }

        var origin = found.Source switch
        {
            PackageSources.Sdk => "part of the Dart or Flutter SDK",
            PackageSources.Git => "a git dependency",
            PackageSources.Path => "a path dependency",
            PackageSources.Workspace => "a package of this repository",
            _ => "from another package server than pub.dev",
        };
        return $"{package} is {origin} here ({found.Where}), not a package of pub.dev: its name is sent to no package "
            + "registry; search_project shows how this repository uses it";
    }

    /// <summary>
    /// Where the repository has the name as a pub package that is not pub.dev's; null when it does not, or a lock file
    /// records it from pub.dev.
    /// </summary>
    private static (string Source, string Where)? PrivatePub(PackageInventory inventory, string name)
    {
        bool Named(string? other) => string.Equals(other, name, StringComparison.OrdinalIgnoreCase);

        var manifests = inventory.Of(PackageEcosystem.Pub).ToArray();
        var uses = manifests
            .SelectMany(manifest => manifest.Packages.Select(package => (manifest.Path, Package: package)))
            .Where(use => Named(use.Package.Name) || Named(use.Package.Alias))
            .ToArray();
        if (
            Array.Exists(
                uses,
                use => use.Package is { Source: PackageSources.Registry, Version: not null } && Named(use.Package.Name)
            )
        )
        {
            return null;
        }

        if (uses.FirstOrDefault(use => use.Package.Source is not PackageSources.Registry) is { Package: { } used } use)
        {
            return (used.Source, use.Path);
        }

        foreach (var manifest in manifests)
        {
            if (Named(manifest.Name))
            {
                return (PackageSources.Workspace, manifest.Path);
            }

            if (manifest.Elsewhere.TryGetValue(name, out var source))
            {
                return (source, manifest.Lock ?? manifest.Path);
            }
        }

        return null;
    }
}
