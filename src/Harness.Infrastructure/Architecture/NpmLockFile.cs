using System.Text.Json;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// What a lock file installs for one dependency: its registry name ("" for the declared one), version, whether it is a
/// link to <paramref name="Resolved"/>, and where it comes from when the lock file says it is not a registry.
/// </summary>
internal sealed record NpmLocked(
    string Name,
    string Version,
    bool Link = false,
    string Resolved = "",
    string? Source = null
);

/// <summary>
/// An npm lock file read once: <c>package-lock.json</c> (or <c>npm-shrinkwrap.json</c>) v1, v2, v3,
/// <c>yarn.lock</c> v1 or of Yarn 2+ (<see cref="YarnBerryLock"/>), or <c>pnpm-lock.yaml</c> (<see cref="PnpmLock"/>). A
/// damaged or unsupported file has a <see cref="Problem"/> and finds nothing.
/// </summary>
internal abstract class NpmLockFile
{
    /// <summary>The largest lock file read; npm lock files of large monorepos reach tens of MB.</summary>
    internal const long MaxBytes = 64L * 1024 * 1024;

    protected NpmLockFile(string path) => Path = path;

    /// <summary>Repository-relative path.</summary>
    public string Path { get; }

    /// <summary>Directory of the lock file, "" at the root.</summary>
    public string Directory =>
        System.IO.Path.GetDirectoryName(Path)?.Replace('\\', '/') is { Length: > 0 } value ? value : "";

    /// <summary>Why nothing is read from it, or null.</summary>
    public string? Problem { get; protected set; }

    /// <summary>
    /// What is installed for <paramref name="key"/> (the name in the manifest) declared as <paramref name="declared"/>
    /// in the manifest at <paramref name="folder"/>, relative to the lock file's directory ("" for the same).
    /// </summary>
    public abstract NpmLocked? Find(string folder, string key, string declared);

    /// <summary>Reads the lock file at <paramref name="path"/>; never throws for its content.</summary>
    public static NpmLockFile Read(AnalysisRepository repository, string path)
    {
        var name = System.IO.Path.GetFileName(path);
        try
        {
            using var stream = Open(repository, path);
            return name switch
            {
                "yarn.lock" => YarnLock.Parse(path, stream, repository),
                "pnpm-lock.yaml" => PnpmLock.Parse(path, stream),
                _ => PackageLock.Parse(path, stream),
            };
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return new Unsupported(path, "cannot be read: " + error.Message.Split('\n')[0]);
        }
    }

    internal static FileStream Open(AnalysisRepository repository, string path)
    {
        var stream = new FileStream(
            repository.Resolve(path),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024
        );
        if (stream.Length > MaxBytes)
        {
            stream.Dispose();
            throw new InvalidDataException("exceeds the 64 MiB lock file limit");
        }
        return stream;
    }

    /// <summary>The registry name and range of an <c>npm:name@range</c> alias, or null.</summary>
    internal static (string Name, string Range)? Alias(string spec)
    {
        if (!spec.StartsWith("npm:", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = spec[4..];
        var at = rest.IndexOf('@', 1, StringComparison.Ordinal);
        return at < 0 ? (rest, "") : (rest[..at], rest[(at + 1)..]);
    }

    /// <summary>Whether a lock file's text is a package name a registry could be asked about.</summary>
    protected static bool IsName(string name)
    {
        var slash = name.IndexOf('/', StringComparison.Ordinal);
        var scoped = name.StartsWith('@', StringComparison.Ordinal);
        return name.Length <= 214
            && !name.Any(character => char.IsWhiteSpace(character) || character is ':' or '\\' or '?' or '#' or '%')
            && (scoped ? slash > 1 && !name[(slash + 1)..].Contains('/', StringComparison.Ordinal) : slash < 0);
    }

    private sealed class Unsupported : NpmLockFile
    {
        public Unsupported(string path, string problem)
            : base(path) => Problem = problem;

        public override NpmLocked? Find(string folder, string key, string declared) => null;
    }

    /// <summary>
    /// package-lock.json: v2 and v3 keep every installed folder under <c>packages</c> (<c>node_modules/a</c>,
    /// <c>packages/x/node_modules/a</c>), found as Node resolves a module, from the manifest's folder upward; v1 keeps
    /// the root's tree under <c>dependencies</c>.
    /// </summary>
    private sealed class PackageLock : NpmLockFile
    {
        private readonly Dictionary<string, NpmLocked> _packages = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NpmLocked> _dependencies = new(StringComparer.Ordinal);

        private PackageLock(string path)
            : base(path) { }

        public static PackageLock Parse(string path, Stream stream)
        {
            var lockFile = new PackageLock(path);
            try
            {
                using var document = JsonDocument.Parse(
                    stream,
                    new JsonDocumentOptions { AllowTrailingCommas = true, MaxDepth = 256 }
                );
                lockFile.Load(document.RootElement);
            }
            catch (JsonException error)
            {
                lockFile._packages.Clear();
                lockFile._dependencies.Clear();
                lockFile.Problem = "damaged JSON: " + error.Message.Split('\n')[0];
            }
            return lockFile;
        }

        private void Load(JsonElement root)
        {
            if (root.ValueKind is not JsonValueKind.Object)
            {
                Problem = "not a package-lock object";
                return;
            }

            var number = LockfileVersion(root);
            if (number is 0)
            {
                return;
            }

            // versions 2 and 3 list what is installed by folder; version 2 also keeps version 1's dependencies
            if (
                number >= 2
                && root.TryGetProperty("packages", out var packages)
                && packages.ValueKind is JsonValueKind.Object
            )
            {
                LoadPackages(packages);
                return;
            }

            if (root.TryGetProperty("dependencies", out var dependencies))
            {
                LoadDependencies(dependencies);
            }
        }

        /// <summary>The lockfileVersion when it is read (1 to 3); else 0, with the problem said.</summary>
        private int LockfileVersion(JsonElement root)
        {
            var version = root.TryGetProperty("lockfileVersion", out var value) ? value : default;
            var number = version.ValueKind is JsonValueKind.Number && version.TryGetInt32(out var parsed) ? parsed : 0;
            if (number is >= 1 and <= 3)
            {
                return number;
            }

            Problem =
                version.ValueKind is JsonValueKind.Undefined
                    ? "has no lockfileVersion"
                    : "lockfileVersion " + version.GetRawText() + " is not supported (1 to 3 are)";
            return 0;
        }

        private void LoadPackages(JsonElement packages)
        {
            foreach (var entry in packages.EnumerateObject())
            {
                if (entry.Value.ValueKind is not JsonValueKind.Object || entry.Name.Length is 0)
                {
                    continue;
                }

                var installed = Installed(entry.Name);
                _packages[entry.Name] = new(
                    Text(entry.Value, "name") is { Length: > 0 } name ? name : installed,
                    Text(entry.Value, "version"),
                    entry.Value.TryGetProperty("link", out var link) && link.ValueKind is JsonValueKind.True,
                    Text(entry.Value, "resolved")
                );
            }
        }

        private void LoadDependencies(JsonElement dependencies)
        {
            if (dependencies.ValueKind is not JsonValueKind.Object)
            {
                Problem = "dependencies is not an object";
                return;
            }

            foreach (var entry in dependencies.EnumerateObject())
            {
                if (entry.Value.ValueKind is not JsonValueKind.Object)
                {
                    continue;
                }

                var text = Text(entry.Value, "version");
                _dependencies[entry.Name] = Alias(text) is var (name, range)
                    ? new(name, range)
                    : new(entry.Name, text, text.StartsWith("file:", StringComparison.Ordinal));
            }
        }

        public override NpmLocked? Find(string folder, string key, string declared)
        {
            if (_packages.Count > 0)
            {
                var at = folder;
                while (true)
                {
                    var candidate = (at.Length is 0 ? "" : at + "/") + "node_modules/" + key;
                    if (_packages.TryGetValue(candidate, out var found))
                    {
                        return found;
                    }

                    if (at.Length is 0)
                    {
                        return null;
                    }

                    var slash = at.LastIndexOf('/', StringComparison.Ordinal);
                    at = slash < 0 ? "" : at[..slash];
                }
            }

            return _dependencies.GetValueOrDefault(key);
        }

        /// <summary>The package name of an installed folder: what follows its last node_modules/.</summary>
        private static string Installed(string folder)
        {
            var at = folder.LastIndexOf("node_modules/", StringComparison.Ordinal);
            return at < 0 ? "" : folder[(at + "node_modules/".Length)..];
        }

        private static string Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
                ? value.GetString()!
                : "";
    }

    /// <summary>
    /// yarn.lock v1: blocks keyed by the specifiers they satisfy (<c>"@scope/a@^1.0.0", "@scope/a@^1.1.0":</c>), each
    /// with an indented <c>version "1.2.3"</c>. A Yarn 2+ file (<c>__metadata:</c>) is read by
    /// <see cref="YarnBerryLock"/>.
    /// </summary>
    private sealed class YarnLock : NpmLockFile
    {
        private readonly Dictionary<string, string> _versions = new(StringComparer.Ordinal);

        private YarnLock(string path)
            : base(path) { }

        public static NpmLockFile Parse(string path, Stream stream, AnalysisRepository repository)
        {
            var lockFile = new YarnLock(path);
            using var reader = new StreamReader(stream);
            List<string> keys = [];
            var lineNumber = 0;
            var v1 = false;
            while (reader.ReadLine() is { } line)
            {
                lineNumber++;
                if (line.Length is 0)
                {
                    continue;
                }

                if (line[0] is '#')
                {
                    v1 |= line.Contains("yarn lockfile v1", StringComparison.Ordinal);
                    continue;
                }

                if (line[0] is not ' ' and not '\t')
                {
                    if (line.StartsWith("__metadata:", StringComparison.Ordinal))
                    {
                        stream.Position = 0;
                        return YarnBerryLock.Parse(path, stream, repository);
                    }

                    if (!line.EndsWith(':', StringComparison.Ordinal))
                    {
                        return lockFile.Fail($"damaged at line {lineNumber}: a block header must end with ':'");
                    }

                    keys = Specifiers(line[..^1]);
                    continue;
                }

                var text = line.Trim();
                if (keys.Count > 0 && text.StartsWith("version ", StringComparison.Ordinal))
                {
                    var version = text["version ".Length..].Trim().Trim('"');
                    foreach (var key in keys)
                    {
                        _ = lockFile._versions.TryAdd(key, version);
                    }
                    keys = [];
                }
            }

            if (!v1 && lockFile._versions.Count is 0)
            {
                return lockFile.Fail("has no yarn lockfile v1 header and no entries");
            }

            return lockFile;
        }

        private YarnLock Fail(string problem)
        {
            _versions.Clear();
            Problem = problem;
            return this;
        }

        /// <summary>The comma-separated specifiers of a block header, unquoted.</summary>
        private static List<string> Specifiers(string header) =>
            header.Split(',').Select(item => item.Trim().Trim('"')).Where(item => item.Length > 0).ToList();

        public override NpmLocked? Find(string folder, string key, string declared)
        {
            if (!_versions.TryGetValue(key + "@" + declared, out var version))
            {
                return null;
            }

            return Alias(declared) is var (name, _) ? new(name, version) : new(key, version);
        }
    }
}
