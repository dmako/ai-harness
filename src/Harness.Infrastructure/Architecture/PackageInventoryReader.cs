using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using Harness.Core.Architecture;
using Harness.Infrastructure.Workspaces;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// Every direct package of a repository, per manifest (TASK-0286), whichever language <see cref="BuildReader"/>
/// picks for Structure and Layers: NuGet packages of each .csproj/.fsproj/.vbproj as <see cref="StaticMsBuild"/>
/// evaluates them, and npm packages of each package.json outside node_modules and generated folders, at the version
/// the nearest lock file covering the manifest installs (package-lock.json v1-v3, yarn.lock v1 and Yarn 2+,
/// pnpm-lock.yaml 5.x, 6.x and 9.0), and pub packages of each pubspec.yaml at the version its pubspec.lock records (TASK-0313). A manifest without such a lock file keeps
/// its declared ranges, with no version in use.
/// </summary>
public sealed partial class PackageInventoryReader(AnalysisRepository repository, EcosystemReader ecosystem)
{
    /// <summary>Lock files by precedence when a folder has several: npm's shrinkwrap wins, as in npm.</summary>
    private static readonly string[] LockNames =
    [
        "npm-shrinkwrap.json",
        "package-lock.json",
        "yarn.lock",
        "pnpm-lock.yaml",
    ];

    private static readonly string[] Sections =
    [
        "dependencies",
        "devDependencies",
        "optionalDependencies",
        "peerDependencies",
    ];

    private readonly Dictionary<string, NpmLockFile> _locks = new(StringComparer.Ordinal);

    public PackageInventory Read()
    {
        List<PackageManifest> manifests = [.. NuGet(), .. Npm(), .. Pub()];
        return new(manifests.OrderBy(manifest => manifest.Path, WorkspaceNameComparer.Instance).ToArray());
    }

    private IEnumerable<PackageManifest> NuGet()
    {
        foreach (
            var file in repository.Files.Where(file =>
                !BuildReader.DotnetSkipped(file)
                && Path.GetExtension(file).ToUpperInvariant() is ".CSPROJ" or ".FSPROJ" or ".VBPROJ"
            )
        )
        {
            var packages = ecosystem
                .Build.Evaluate(file)
                .Packages.Select(package => new InventoryPackage(
                    package.Name,
                    package.Version,
                    PackageEcosystem.NuGet.InUse(package.Version, package.Unresolved)?.Text
                )
                {
                    At = package.At.Length is 0 ? null : package.At,
                    Frameworks = package.Frameworks.Count is 0 ? null : package.Frameworks,
                    Conditional = package.Conditional,
                    Unresolved = package.Unresolved,
                })
                .ToArray();
            yield return new(file, Path.GetFileNameWithoutExtension(file), PackageEcosystem.NuGet.Name, packages);
        }
    }

    /// <summary>A package.json read for the inventory: its name, workspace globs and declared dependencies.</summary>
    private sealed record NpmManifest(
        string Path,
        string Folder,
        string Name,
        IReadOnlyList<string> Workspaces,
        IReadOnlyList<(string Section, string Key, string Spec)> Dependencies,
        bool Valid
    );

    private List<PackageManifest> Npm()
    {
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        var manifests = repository
            .Files.Where(file => Path.GetFileName(file) is "package.json" && !NpmSkipped(file))
            .Select(ReadManifest)
            .ToDictionary(manifest => manifest.Folder, StringComparer.Ordinal);
        List<PackageManifest> result = [];
        foreach (var manifest in manifests.Values)
        {
            if (!manifest.Valid)
            {
                result.Add(
                    new(manifest.Path, ManifestName(manifest), PackageEcosystem.Npm.Name, [])
                    {
                        Notes = [manifest.Path + " is not valid JSON; its packages are not listed"],
                    }
                );
                continue;
            }

            var root = WorkspaceRoot(manifests, files, manifest.Folder);
            var members = root is null ? new HashSet<string>(StringComparer.Ordinal) : Members(manifests, files, root);
            var lockFile = LockFor(files, manifest.Folder, root);
            List<string> notes = [];
            if (lockFile?.Problem is { } problem)
            {
                notes.Add(lockFile.Path + " " + problem + "; declared ranges are kept");
            }

            var usable = lockFile is { Problem: null } ? lockFile : null;
            var folder = usable is null ? "" : Relative(usable.Directory, manifest.Folder);
            var places = new Places(manifest.Path, repository.Read(manifest.Path));
            var packages = manifest
                .Dependencies.Select(dependency => Package(dependency, usable, folder, members, manifests.Keys, places))
                .ToArray();
            var declared = manifest.Dependencies.Select(dependency => (dependency.Key, dependency.Spec));
            if (usable is YarnBerryLock yarn && yarn.CatalogNote(folder, declared) is { } note)
            {
                notes.Add(note);
            }

            result.Add(
                new(manifest.Path, ManifestName(manifest), PackageEcosystem.Npm.Name, packages)
                {
                    Lock = usable?.Path,
                    Notes = notes.Count is 0 ? null : notes,
                }
            );
        }
        return result;
    }

    private static string ManifestName(NpmManifest manifest)
    {
        if (manifest.Name.Length > 0)
        {
            return manifest.Name;
        }

        return manifest.Folder.Length is 0 ? "." : manifest.Folder;
    }

    private static InventoryPackage Package(
        (string Section, string Key, string Spec) dependency,
        NpmLockFile? lockFile,
        string folder,
        HashSet<string> members,
        IEnumerable<string> folders,
        Places places
    )
    {
        var (section, key, spec) = dependency;
        var (source, name) = Classify(key, spec);
        string? version = null;
        // pnpm also records where a link: dependency points, which may be a workspace package, and Yarn's resolutions
        // may put a registry package in place of any declared one
        if (
            source is PackageSources.Registry
            || (lockFile is PnpmLock && spec.StartsWith("link:", StringComparison.Ordinal))
            || (lockFile is YarnBerryLock yarn && yarn.Redirects(folder, key, spec))
        )
        {
            var locked = lockFile?.Find(folder, key, spec);
            if (locked is { Link: true })
            {
                var target = Join(lockFile!.Directory, locked.Resolved);
                source = folders.Contains(target, StringComparer.Ordinal)
                    ? PackageSources.Workspace
                    : PackageSources.File;
            }
            else if (locked is { Source: { } elsewhere })
            {
                source = elsewhere;
            }
            else if (locked is not null)
            {
                source = PackageSources.Registry;
                name = locked.Name.Length > 0 ? locked.Name : name;
                version = NpmVersion.Parse(locked.Version)?.Text;
            }
            else if (members.Contains(key))
            {
                source = PackageSources.Workspace;
            }
        }

        return new(name, spec, version)
        {
            Alias = name == key ? null : key,
            Source = source,
            Section = section,
            At = places.At(section, key),
        };
    }

    /// <summary>
    /// Where a declared dependency comes from, as npm reads its spec, and its registry name (an alias's target).
    /// </summary>
    internal static (string Source, string Name) Classify(string key, string spec)
    {
        var text = spec.Trim();
        if (NpmLockFile.Alias(text) is var (name, _))
        {
            return (PackageSources.Registry, name);
        }

        if (text.StartsWith("workspace:", StringComparison.Ordinal))
        {
            return (PackageSources.Workspace, key);
        }

        if (
            text is "." or ".."
            || new[] { "file:", "link:", "portal:", "exec:", "./", "../", "/", "~/" }.Any(prefix =>
                text.StartsWith(prefix, StringComparison.Ordinal)
            )
        )
        {
            return (PackageSources.File, key);
        }

        if (
            new[] { "git+", "git:", "git@", "ssh:", "github:", "gitlab:", "bitbucket:", "gist:" }.Any(prefix =>
                text.StartsWith(prefix, StringComparison.Ordinal)
            )
        )
        {
            return (PackageSources.Git, key);
        }

        if (
            text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        )
        {
            var git =
                text.EndsWith(".git", StringComparison.Ordinal) || text.Contains(".git#", StringComparison.Ordinal);
            return (git ? PackageSources.Git : PackageSources.Url, key);
        }

        // GitHub shorthand: user/repo, user/repo#ref.
        if (
            !text.StartsWith('@', StringComparison.Ordinal)
            && text.Contains('/', StringComparison.Ordinal)
            && !text.Contains(' ', StringComparison.Ordinal)
            && !text.Contains(':', StringComparison.Ordinal)
        )
        {
            return (PackageSources.Git, key);
        }

        return (PackageSources.Registry, key);
    }

    private NpmManifest ReadManifest(string path)
    {
        var folder = FolderOf(path);
        using var document = ecosystem.Json(path);
        if (document is null || document.RootElement.ValueKind is not JsonValueKind.Object)
        {
            return new(path, folder, "", [], [], false);
        }

        var root = document.RootElement;
        var name =
            root.TryGetProperty("name", out var value) && value.ValueKind is JsonValueKind.String
                ? value.GetString()!
                : "";
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<(string, string, string)> dependencies = [];
        foreach (var section in Sections)
        {
            if (!root.TryGetProperty(section, out var items) || items.ValueKind is not JsonValueKind.Object)
            {
                continue;
            }

            dependencies.AddRange(
                items
                    .EnumerateObject()
                    .Where(item => item.Value.ValueKind is JsonValueKind.String && seen.Add(item.Name))
                    .Select(item => (section, item.Name, item.Value.GetString()!))
            );
        }

        List<string> workspaces = [];
        if (root.TryGetProperty("workspaces", out var globs))
        {
            if (globs.ValueKind is JsonValueKind.Object)
            {
                _ = globs.TryGetProperty("packages", out globs);
            }

            if (globs.ValueKind is JsonValueKind.Array)
            {
                workspaces.AddRange(
                    globs
                        .EnumerateArray()
                        .Where(item => item.ValueKind is JsonValueKind.String)
                        .Select(item => item.GetString()!)
                );
            }
        }

        return new(path, folder, name, workspaces, dependencies, true);
    }

    /// <summary>
    /// The nearest folder at or above <paramref name="folder"/> whose package.json workspaces or
    /// pnpm-workspace.yaml include it, or null.
    /// </summary>
    private string? WorkspaceRoot(Dictionary<string, NpmManifest> manifests, HashSet<string> files, string folder)
    {
        foreach (var at in Ancestors(folder))
        {
            var globs = Globs(manifests, files, at);
            if (globs.Count > 0 && (at == folder || globs.Any(glob => Matches(glob, Relative(at, folder)))))
            {
                return at;
            }
        }
        return null;
    }

    private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.Ordinal);

    /// <summary>
    /// The names of the workspace packages under <paramref name="root"/>, found once for all of its members.
    /// </summary>
    private HashSet<string> Members(Dictionary<string, NpmManifest> manifests, HashSet<string> files, string root)
    {
        if (_members.TryGetValue(root, out var members))
        {
            return members;
        }

        var globs = Globs(manifests, files, root);
        members = manifests
            .Values.Where(manifest =>
                manifest.Name.Length > 0
                && Under(manifest.Folder, root)
                && manifest.Folder != root
                && globs.Any(glob => Matches(glob, Relative(root, manifest.Folder)))
            )
            .Select(manifest => manifest.Name)
            .ToHashSet(StringComparer.Ordinal);
        _members.Add(root, members);
        return members;
    }

    private readonly Dictionary<string, List<string>> _globs = new(StringComparer.Ordinal);

    private List<string> Globs(Dictionary<string, NpmManifest> manifests, HashSet<string> files, string folder)
    {
        if (_globs.TryGetValue(folder, out var cached))
        {
            return cached;
        }

        List<string> globs = [];
        if (manifests.TryGetValue(folder, out var manifest))
        {
            globs.AddRange(manifest.Workspaces);
        }

        var pnpm = Join(folder, "pnpm-workspace.yaml");
        if (files.Contains(pnpm))
        {
            globs.AddRange(PnpmGlobs(repository.Read(pnpm)));
        }

        _globs.Add(folder, globs);
        return globs;
    }

    /// <summary>The package globs listed under <c>packages:</c> in a pnpm-workspace.yaml (negations skipped).</summary>
    internal static List<string> PnpmGlobs(string text)
    {
        List<string> globs = [];
        var inPackages = false;
        foreach (var line in AnalysisRepository.Lines(text))
        {
            var item = line.Trim();
            if (item.StartsWith("packages:", StringComparison.Ordinal))
            {
                inPackages = true;
            }
            else if (inPackages && item.StartsWith("- ", StringComparison.Ordinal))
            {
                var glob = item[2..].Trim().Trim('\'', '"');
                if (!glob.StartsWith('!', StringComparison.Ordinal))
                {
                    globs.Add(glob);
                }
            }
            else if (inPackages && item.Length > 0 && !item.StartsWith('#', StringComparison.Ordinal))
            {
                inPackages = false;
            }
        }
        return globs;
    }

    /// <summary>
    /// The nearest lock file covering the manifest in <paramref name="folder"/>: one in its own folder, or in its
    /// workspace root's. A lock file of another, unrelated project above it does not cover it.
    /// </summary>
    private NpmLockFile? LockFor(HashSet<string> files, string folder, string? root)
    {
        foreach (var at in Ancestors(folder))
        {
            if (at != folder && at != root)
            {
                continue;
            }

            if (LockNames.Select(name => Join(at, name)).FirstOrDefault(files.Contains) is { } path)
            {
                if (!_locks.TryGetValue(path, out var lockFile))
                {
                    lockFile = NpmLockFile.Read(repository, path);
                    _locks.Add(path, lockFile);
                }
                return lockFile;
            }
        }
        return null;
    }

    /// <summary>
    /// The lines of a package.json on which each quoted text appears, so each dependency's line is found without
    /// scanning the file again.
    /// </summary>
    private sealed class Places
    {
        private readonly string _path;
        private readonly Dictionary<string, List<int>> _lines = new(StringComparer.Ordinal);

        public Places(string path, string text)
        {
            _path = path;
            var lines = AnalysisRepository.Lines(text);
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                var start = line.IndexOf('"', StringComparison.Ordinal);
                while (start >= 0)
                {
                    var end = line.IndexOf('"', start + 1, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        break;
                    }

                    var found = CollectionsMarshal.GetValueRefOrAddDefault(
                        _lines,
                        line[(start + 1)..end],
                        out _
                    ) ??= [];
                    if (found.Count is 0 || found[^1] != index)
                    {
                        found.Add(index);
                    }

                    start = line.IndexOf('"', end + 1, StringComparison.Ordinal);
                }
            }
        }

        /// <summary>path:line of the key's first mention after its section's, else the path, or null without the section.</summary>
        public string? At(string section, string key)
        {
            if (!_lines.TryGetValue(section, out var sections))
            {
                return null;
            }

            var found = _lines.GetValueOrDefault(key) ?? [];
            var at = found.FindIndex(index => index >= sections[0]);
            return at < 0 ? _path : _path + ":" + (found[at] + 1).ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>package.json files of dependencies, build output and generated folders are not the repository's.</summary>
    internal static bool NpmSkipped(string file) =>
        BuildReader.TsGenerated(file) || file.Split('/').Any(part => part is "bin" or "obj" or "bower_components");

    /// <summary>Workspace globs compared with a folder so far; it must not grow with the square of the packages.</summary>
    internal int GlobMatches { get; private set; }

    private bool Matches(string glob, string relative)
    {
        GlobMatches++;
        return relative.Length > 0 && glob.Trim() is { Length: > 0 } trimmed && BuildReader.Glob(trimmed, relative);
    }

    private static string FolderOf(string path) =>
        Path.GetDirectoryName(path)?.Replace('\\', '/') is { Length: > 0 } value ? value : "";

    private static IEnumerable<string> Ancestors(string folder)
    {
        var at = folder;
        while (true)
        {
            yield return at;
            if (at.Length is 0)
            {
                yield break;
            }

            var slash = at.LastIndexOf('/', StringComparison.Ordinal);
            at = slash < 0 ? "" : at[..slash];
        }
    }

    private static bool Under(string folder, string root) =>
        root.Length is 0 || folder == root || folder.StartsWith(root + "/", StringComparison.Ordinal);

    /// <summary><paramref name="folder"/> relative to <paramref name="root"/>, "" when they are the same.</summary>
    private static string Relative(string root, string folder)
    {
        if (folder == root)
        {
            return "";
        }

        if (root.Length is 0)
        {
            return folder;
        }

        return folder.StartsWith(root + "/", StringComparison.Ordinal) ? folder[(root.Length + 1)..] : folder;
    }

    /// <summary>A repository-relative path of <paramref name="relative"/> under <paramref name="folder"/>, normalised.</summary>
    private static string Join(string folder, string relative)
    {
        List<string> parts = folder.Length is 0 ? [] : [.. folder.Split('/')];
        foreach (var part in relative.Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part is "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
                continue;
            }

            parts.Add(part);
        }
        return string.Join('/', parts);
    }
}
