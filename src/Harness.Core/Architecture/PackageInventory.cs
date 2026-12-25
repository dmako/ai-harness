using System.Text.Json.Serialization;

namespace Harness.Core.Architecture;

/// <summary>Where a direct package comes from: only a registry package has a registry version.</summary>
public static class PackageSources
{
    /// <summary>A package of the ecosystem's registry or feed, at a version or range.</summary>
    public const string Registry = "registry";

    /// <summary>Another package of the same workspace (npm/yarn/pnpm workspaces, a <c>workspace:</c> range).</summary>
    public const string Workspace = "workspace";

    /// <summary>A local folder or tarball (<c>file:</c>, <c>link:</c>, a relative path).</summary>
    public const string File = "file";

    /// <summary>A git repository (<c>git+…</c>, <c>github:</c>, <c>user/repo</c>).</summary>
    public const string Git = "git";

    /// <summary>A tarball URL.</summary>
    public const string Url = "url";

    /// <summary>A package of the Dart or Flutter SDK (pub <c>sdk:</c>).</summary>
    public const string Sdk = "sdk";

    /// <summary>A local folder of a pub dependency (<c>path:</c>).</summary>
    public const string Path = "path";

    /// <summary>A package server other than the ecosystem's public registry (pub <c>hosted:</c>).</summary>
    public const string Hosted = "hosted";
}

/// <summary>
/// A direct package of one manifest: the registry name (an npm alias's target), what the manifest declares, and the
/// version in use when one is known (NuGet: a pinned version; npm and pub: the version the lock file installs), else
/// null, like a floating NuGet version or an npm range without a lock file.
/// </summary>
public sealed record InventoryPackage(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("declared")] string Declared,
    [property: JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? Version = null
)
{
    /// <summary>The name the manifest gives an aliased package (npm <c>"alias": "npm:name@range"</c>).</summary>
    [JsonPropertyName("alias"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alias { get; init; }

    /// <summary>One of <see cref="PackageSources"/>.</summary>
    [JsonPropertyName("source")]
    public string Source { get; init; } = PackageSources.Registry;

    /// <summary>The address of the server a <see cref="PackageSources.Hosted"/> package is on.</summary>
    [JsonPropertyName("registry"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Registry { get; init; }

    /// <summary>
    /// The manifest section (npm: dependencies, devDependencies, optionalDependencies, peerDependencies; pub:
    /// dependencies, dev_dependencies).
    /// </summary>
    [JsonPropertyName("section"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Section { get; init; }

    /// <summary>Where it is declared: path:line.</summary>
    [JsonPropertyName("at"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? At { get; init; }

    [JsonPropertyName("frameworks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Frameworks { get; init; }

    [JsonPropertyName("conditional"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Conditional { get; init; }

    /// <summary>The declared version still holds an MSBuild property a static read cannot resolve.</summary>
    [JsonPropertyName("unresolved"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unresolved { get; init; }
}

/// <summary>
/// One manifest (a .csproj, a package.json, a pubspec.yaml) with its ecosystem and direct packages, the lock file its versions came
/// from, and notes on what could not be read (a damaged or unsupported lock file).
/// </summary>
public sealed record PackageManifest(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("ecosystem")] string Ecosystem,
    [property: JsonPropertyName("packages")] IReadOnlyList<InventoryPackage> Packages
)
{
    [JsonPropertyName("lock"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lock { get; init; }

    [JsonPropertyName("notes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Notes { get; init; }

    /// <summary>
    /// Packages, direct or not, that pub takes from elsewhere than pub.dev, with their <see cref="PackageSources"/>
    /// value: what package_api must not ask a registry about.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> Elsewhere { get; init; } = new Dictionary<string, string>();

    /// <summary>The ecosystem's rules (NuGet when the name is unknown).</summary>
    [JsonIgnore]
    public PackageEcosystem Rules => PackageEcosystem.Find(Ecosystem) ?? PackageEcosystem.NuGet;

    /// <summary>
    /// The manifest as a build unit of its path, for the package checks that read units
    /// (<see cref="PackageCheck.Findings"/>): each package at its version in use, else as declared. A package of
    /// another ecosystem than NuGet without a version in use, or not from the registry, is unresolved, so neither its
    /// declared text (an npm range, or an exact version no lock file confirms) nor the version of a git, path or other
    /// server's package is taken for a registry version.
    /// </summary>
    public BuildUnit Unit()
    {
        var nuget = ReferenceEquals(Rules, PackageEcosystem.NuGet);
        var unit = new BuildUnit { Name = Name, Path = Path };
        unit.Packages.AddRange(
            Packages.Select(package => new BuildPackage(
                package.Name,
                package.Version ?? (package.Declared.Length is 0 ? null : package.Declared),
                package.Frameworks,
                package.Conditional,
                package.Unresolved
                    || !nuget && (package.Version is null || package.Source is not PackageSources.Registry)
            ))
        );
        return unit;
    }
}

/// <summary>
/// Every direct package of a repository, per manifest, whichever language its Structure view shows (TASK-0286).
/// </summary>
public sealed record PackageInventory(
    [property: JsonPropertyName("manifests")] IReadOnlyList<PackageManifest> Manifests
)
{
    public static PackageInventory Empty { get; } = new([]);

    /// <summary>The ecosystems with at least one manifest, NuGet first.</summary>
    public IReadOnlyList<PackageEcosystem> Ecosystems() =>
        PackageEcosystem.All.Where(ecosystem => Of(ecosystem).Any()).ToArray();

    /// <summary>The manifests of one ecosystem.</summary>
    public IEnumerable<PackageManifest> Of(PackageEcosystem ecosystem) =>
        Manifests.Where(manifest => ReferenceEquals(manifest.Rules, ecosystem));

    /// <summary>Every manifest's notes, each once.</summary>
    public IReadOnlyList<string> Notes() =>
        Manifests.SelectMany(manifest => manifest.Notes ?? []).Distinct(StringComparer.Ordinal).ToArray();
}
