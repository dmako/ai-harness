using System.Globalization;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture;

public sealed partial class PackageInventoryReader
{
    private readonly Dictionary<string, PubLockFile> _pubLocks = new(StringComparer.Ordinal);

    /// <summary>
    /// The direct packages of each pubspec.yaml (dependencies and dev_dependencies). The version in use and the source
    /// come from the covering pubspec.lock, which already reflects dependency_overrides and pubspec_overrides.yaml (the
    /// latter is not read). A package counts as pub.dev's only when the manifest and the lock file both say so, so a
    /// private package's name is never taken for a public one.
    /// </summary>
    private List<PackageManifest> Pub()
    {
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        var pubspecs = repository
            .Files.Where(file => Path.GetFileName(file) is "pubspec.yaml" && !BuildReader.DartSkipped(file))
            .ToDictionary(FolderOf, file => (Path: file, Pubspec: ecosystem.Pubspec(file)), StringComparer.Ordinal);
        var roots = pubspecs.Keys.ToDictionary(
            folder => folder,
            folder => PubWorkspaceRoot(pubspecs, folder),
            StringComparer.Ordinal
        );
        List<PackageManifest> result = [];
        foreach (var (folder, (path, pubspec)) in pubspecs)
        {
            var root = roots[folder];
            var members = pubspecs
                .Where(item => root is not null && (item.Key == root || roots[item.Key] == root))
                .Select(item => item.Value.Pubspec.Name)
                .ToHashSet(StringComparer.Ordinal);
            var lockFile = PubLockFor(files, folder, root);
            var usable = lockFile is { Problem: null } ? lockFile : null;
            var overrides = root is null ? [] : pubspecs[root].Pubspec.Overrides.ToList();
            overrides.AddRange(pubspec.Overrides);
            var overridden = overrides
                .GroupBy(dependency => dependency.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
            var packages = pubspec
                .Dependencies.DistinctBy(dependency => dependency.Name)
                .Select(dependency => PubPackage(path, dependency, overridden, usable?.Find(dependency.Name), members))
                .ToArray();
            List<string> notes = [];
            if (pubspec.Damaged)
            {
                notes.Add(path + " is not valid YAML; some of its packages may be missing");
            }

            if (lockFile?.Problem is { } problem)
            {
                notes.Add(lockFile.Path + " " + problem + "; declared constraints are kept");
            }
            else if (lockFile is null && packages.Length > 0)
            {
                notes.Add("no pubspec.lock covers " + path + "; declared constraints are kept");
            }

            var name = pubspec.Name.Length > 0 ? pubspec.Name : folder;
            result.Add(
                new(path, name.Length > 0 ? name : ".", PackageEcosystem.Pub.Name, packages)
                {
                    Lock = usable?.Path,
                    Notes = notes.Count is 0 ? null : notes,
                    Elsewhere = Elsewhere(usable, overridden.Values),
                }
            );
        }
        return result;
    }

    /// <summary>
    /// The packages the lock file, or an override without one, takes from elsewhere than pub.dev, transitive ones too.
    /// </summary>
    private static Dictionary<string, string> Elsewhere(PubLockFile? lockFile, IEnumerable<PubDependency> overrides)
    {
        var named =
            lockFile?.Packages.SelectMany(package =>
                new[] { package.Key, package.Value.Name }.Select(name =>
                    (Name: name, PubSource(package.Value.Source, package.Value.Url).Source)
                )
            )
            ?? overrides.Select(package => (package.Name, PubSource(package.Source, package.Url).Source));
        return named
            .Where(package => package.Source is not PackageSources.Registry)
            .DistinctBy(package => package.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(package => package.Name, package => package.Source, StringComparer.OrdinalIgnoreCase);
    }

    private static InventoryPackage PubPackage(
        string path,
        PubDependency declared,
        Dictionary<string, PubDependency> overrides,
        PubLocked? locked,
        HashSet<string> members
    )
    {
        var effective = overrides.GetValueOrDefault(declared.Name) ?? declared;
        var (source, registry) = PubSource(effective.Source, effective.Url);
        var name = declared.Name;
        string? version = null;
        if (locked is not null)
        {
            var (lockedSource, lockedRegistry) = PubSource(locked.Source, locked.Url);
            if (lockedSource is not PackageSources.Registry)
            {
                (source, registry) = (lockedSource, lockedRegistry);
            }

            // an SDK package's version in the lock file is a placeholder (0.0.0)
            version = lockedSource is PackageSources.Sdk ? null : PubVersion.Parse(locked.Version)?.Text;
            name = locked.Source is "hosted" ? locked.Name : name;
        }
        else if (source is PackageSources.Registry && members.Contains(name))
        {
            // the lock file of a pub workspace does not list its own members
            source = PackageSources.Workspace;
        }

        return new(name, declared.Version, version)
        {
            Alias = name == declared.Name ? null : declared.Name,
            Source = source,
            Registry = registry,
            Section = declared.Dev ? "dev_dependencies" : "dependencies",
            At = path + ":" + declared.Line.ToString(CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// The inventory source of pub's, and for a hosted package on another server than pub.dev that server's address
    /// without any credentials in it.
    /// </summary>
    private static (string Source, string? Registry) PubSource(string source, string url) =>
        source switch
        {
            "hosted" when url.Length is 0 => (PackageSources.Registry, null),
            "hosted" => PubHosted(url),
            "sdk" => (PackageSources.Sdk, null),
            "path" => (PackageSources.Path, null),
            "git" => (PackageSources.Git, null),
            _ => (PackageSources.Url, null),
        };

    private static (string Source, string? Registry) PubHosted(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Host.Length is 0)
        {
            return (PackageSources.Hosted, null);
        }

        // pub.dartlang.org is pub.dev's former name, which older lock files still record
        return address.Host is "pub.dev" or "pub.dartlang.org" && address.IsDefaultPort
            ? (PackageSources.Registry, null)
            : (
                PackageSources.Hosted,
                address.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
            );
    }

    /// <summary>
    /// The outermost folder above <paramref name="folder"/> whose pub workspace includes it, directly or through
    /// nested workspaces, or null.
    /// </summary>
    private static string? PubWorkspaceRoot(Dictionary<string, (string Path, Pubspec Pubspec)> pubspecs, string folder)
    {
        string? root = null;
        var member = folder;
        foreach (var at in Ancestors(folder).Skip(1))
        {
            if (
                pubspecs.TryGetValue(at, out var candidate)
                && candidate.Pubspec.Workspace.Any(glob => Matches(glob, Relative(at, member)))
            )
            {
                root = member = at;
            }
        }
        return root;
    }

    /// <summary>
    /// A workspace member's lock file is its root's (pub keeps none for the members), any other package's its own; a
    /// lock file of an unrelated project above does not cover it.
    /// </summary>
    private PubLockFile? PubLockFor(HashSet<string> files, string folder, string? root)
    {
        var path = Join(root ?? folder, "pubspec.lock");
        if (!files.Contains(path))
        {
            return null;
        }

        if (!_pubLocks.TryGetValue(path, out var lockFile))
        {
            lockFile = PubLockFile.Read(repository, path);
            _pubLocks.Add(path, lockFile);
        }
        return lockFile;
    }
}
