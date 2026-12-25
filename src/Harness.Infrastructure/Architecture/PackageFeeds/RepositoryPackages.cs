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
        (DateTimeOffset Read, PackageInventory Inventory)
    > Inventories = new(StringComparer.Ordinal);

    /// <summary>
    /// The repository's package inventory (every manifest's direct packages); empty when the repository cannot be
    /// read.
    /// </summary>
    public static async Task<PackageInventory> InventoryAsync(string root, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(root);
        var key = Path.GetFullPath(root);
        if (Inventories.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.Read < Kept)
        {
            return cached.Inventory;
        }

        PackageInventory inventory;
        try
        {
            var member = new WorkspaceMember("", key, key);
            inventory = await new ArchitectureReader([member]).InventoryAsync(member, token).ConfigureAwait(false);
        }
        catch (Exception error)
            when (Workspaces.WorkspaceEvidenceReader.ReadError(error) || error is InvalidOperationException)
        {
            inventory = PackageInventory.Empty;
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
    /// The ecosystems package_api serves (by name: nuget, npm) whose manifests reference the package directly; pub has
    /// no package provider.
    /// </summary>
    public static IReadOnlyList<string> Ecosystems(PackageInventory inventory, string package)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return
        [
            .. PackageEcosystem
                .All.Where(ecosystem =>
                    PackageTools.Ecosystems.Contains(ecosystem.Name, StringComparer.Ordinal)
                    && Uses(inventory, ecosystem, package).Count > 0
                )
                .Select(ecosystem => ecosystem.Name),
        ];
    }
}
