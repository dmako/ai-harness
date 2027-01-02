using Harness.Core.Architecture;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// <c>pnpm-lock.yaml</c> with lockfileVersion 5.0 to 5.4 (pnpm 3 to 7), 6.0 and 6.1 (pnpm 8) or 9.0 (pnpm 9 to 12).
/// Only what each project (importer) lists directly is kept; the rest of the file is walked once and not held.
/// <para>
/// A project's dependency is written as <c>name: reference</c> (5.x, its specifiers apart) or
/// <c>name: {specifier, version: reference}</c> (6.0 on). Before 9.0 a single project has these at the top of the file,
/// without <c>importers</c>. A reference is a version with what it was resolved against (<c>1.2.3_peer@1.0.0</c> in
/// 5.x, <c>1.2.3(peer@1.0.0)</c> later), another package for an alias (<c>/name/1.2.3</c>, <c>/name@1.2.3</c>,
/// <c>name@1.2.3</c>), <c>link:</c> or <c>file:</c> with a folder, or where else it came from (git, a tarball).
/// pnpm 11 and 12 may write a first YAML document with their own packages before the project's; that one is passed
/// over. Not read is 13.0, which pnpm 13 writes, and pnpm 12 only with its experimental <c>lockfile.format: v13</c>.
/// </para>
/// </summary>
internal sealed class PnpmLock : NpmLockFile
{
    private const string Supported = "5.0 to 5.4, 6.0, 6.1 and 9.0";

    private readonly Dictionary<string, Dictionary<string, string>> _importers = new(StringComparer.Ordinal);
    private int _major;

    private PnpmLock(string path)
        : base(path) { }

    public static PnpmLock Parse(string path, Stream stream)
    {
        var lockFile = new PnpmLock(path);
        using var reader = new StreamReader(stream);
        lockFile.Problem = BoundedYaml.Read(reader, "pnpm does not write", yaml =>
            new Walk(lockFile, yaml).Documents()
        );
        if (lockFile.Problem is not null)
        {
            lockFile._importers.Clear();
        }

        return lockFile;
    }

    public override NpmLocked? Find(string folder, string key, string declared)
    {
        // jsr: packages are installed under an @jsr/ name that the npm registry does not have
        if (
            declared.StartsWith("jsr:", StringComparison.Ordinal)
            || !_importers.TryGetValue(folder.Length is 0 ? "." : folder, out var dependencies)
            || !dependencies.TryGetValue(key, out var reference)
        )
        {
            return null;
        }

        // link: is relative to the project's folder, file: to the lock file's
        if (reference.StartsWith("link:", StringComparison.Ordinal))
        {
            return Local(folder, reference["link:".Length..]);
        }

        var peers = reference.IndexOf('(', StringComparison.Ordinal);
        var text = peers < 0 ? reference : reference[..peers];
        var file = text.IndexOf("file:", StringComparison.Ordinal);
        if (file is 0 || (file > 0 && text[file - 1] is '@'))
        {
            return Local("", text[(file + "file:".Length)..]);
        }

        if (text.Contains("://", StringComparison.Ordinal))
        {
            return Elsewhere(IsGit(text) ? PackageSources.Git : PackageSources.Url);
        }

        if (text.Length > 0 && char.IsAsciiDigit(text[0]))
        {
            return Registry("", _major is 5 ? Before(text, '_') : text);
        }

        return _major is 9 ? Named(text) : Pathed(text);
    }

    /// <summary>A folder the dependency is taken from: a workspace package when the repository has one there.</summary>
    private NpmLocked Local(string folder, string relative)
    {
        var path = relative.Replace('\\', '/');
        var target = folder.Length is 0 ? path : folder + "/" + path;
        return
            path.StartsWith('/', StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal)
            || Escapes(target)
            ? Elsewhere(PackageSources.File)
            : new("", "", Link: true, Resolved: target);
    }

    /// <summary>Whether <paramref name="relative"/>, taken from the lock file's folder, leaves the repository.</summary>
    private bool Escapes(string relative)
    {
        var depth = Directory.Length is 0 ? 0 : Directory.Split('/').Length;
        foreach (var part in relative.Split('/'))
        {
            if (part is "..")
            {
                if (--depth < 0)
                {
                    return true;
                }
            }
            else if (part is not "" and not ".")
            {
                depth++;
            }
        }
        return false;
    }

    /// <summary>9.0's alias: <c>name@1.2.3</c>.</summary>
    private static NpmLocked? Named(string text)
    {
        var at = text.Length > 1 ? text.IndexOf('@', 1, StringComparison.Ordinal) : -1;
        return at < 0 ? null : Registry(text[..at], text[(at + 1)..]);
    }

    /// <summary>
    /// The dependency paths of 5.x and 6.x: <c>/name/1.2.3_peers</c> and <c>/name@1.2.3</c>, with the registry's host
    /// first when it is not the default one. A git or tarball dependency is a path of another shape.
    /// </summary>
    private NpmLocked? Pathed(string text)
    {
        if (!text.Contains('/', StringComparison.Ordinal))
        {
            return null;
        }

        // only a tarball's path starts with @: a scoped package's starts with / or the registry's host
        if (text.StartsWith('@', StringComparison.Ordinal))
        {
            return Elsewhere(IsGit("https://" + text[1..]) ? PackageSources.Git : PackageSources.Url);
        }

        var path = text[(text.IndexOf('/', StringComparison.Ordinal) + 1)..];
        var from = 0;
        if (path.StartsWith('@', StringComparison.Ordinal))
        {
            from = path.IndexOf('/', StringComparison.Ordinal) + 1;
            if (from is 0)
            {
                return null;
            }
        }

        var end = path.IndexOf(_major is 5 ? "/" : "@", from, StringComparison.Ordinal);
        if (end > 0)
        {
            var version = path[(end + 1)..];
            if (Registry(path[..end], _major is 5 ? Before(version, '_') : version) is { } found)
            {
                return found;
            }
        }

        // a git commit: github.com/owner/repository/<40 hex digits>
        var last = text[(text.LastIndexOf('/', StringComparison.Ordinal) + 1)..];
        return Elsewhere(last.Length is 40 && last.All(char.IsAsciiHexDigit) ? PackageSources.Git : PackageSources.Url);
    }

    /// <summary>A registry version, or null when the name or the version is none.</summary>
    private static NpmLocked? Registry(string name, string version) =>
        NpmVersion.Parse(version) is { } parsed && (name.Length is 0 || IsName(name)) ? new(name, parsed.Text) : null;

    private static bool IsGit(string url) =>
        url.StartsWith("git", StringComparison.Ordinal)
        || url.Contains("://codeload.github.com/", StringComparison.Ordinal)
        || url.Contains("://github.com/", StringComparison.Ordinal)
        || url.Contains("://gitlab.com/", StringComparison.Ordinal)
        || url.Contains("://bitbucket.org/", StringComparison.Ordinal)
        || url.Contains(".git#", StringComparison.Ordinal)
        || url.EndsWith(".git", StringComparison.Ordinal);

    private static NpmLocked Elsewhere(string source) => new("", "", Source: source);

    private static string Before(string text, char separator)
    {
        var at = text.IndexOf(separator, StringComparison.Ordinal);
        return at < 0 ? text : text[..at];
    }

    /// <summary>One pass over the file's events (<see cref="BoundedYaml"/>).</summary>
    private sealed class Walk(PnpmLock lockFile, BoundedYaml yaml)
    {
        private bool _packages;
        private bool _snapshots;
        private bool _own;
        private string? _version;

        /// <summary>Reads the first document that locks a project; answers why nothing is read, or null.</summary>
        public string? Documents()
        {
            _ = yaml.Next(); // the stream's start
            var passedOver = false;
            while (yaml.Next() is DocumentStart)
            {
                (_packages, _snapshots, _own, _version) = (false, false, false, null);
                var root = yaml.Next();
                if (root is MappingStart)
                {
                    if (Root() is { } problem)
                    {
                        return problem;
                    }

                    // pnpm's own packages (configDependencies, packageManagerDependencies): the project's follow
                    if (_own && lockFile._importers.Values.All(dependencies => dependencies.Count is 0))
                    {
                        lockFile._importers.Clear();
                        passedOver = true;
                    }
                    else
                    {
                        return Complete();
                    }
                }
                else if (root is not Scalar { Value: "" })
                {
                    return "is not a pnpm lock file";
                }

                _ = yaml.Next(); // the document's end
            }

            return passedOver ? "locks no project dependencies, only pnpm's own" : "has no lockfileVersion";
        }

        /// <summary>Why the document just read is not taken, or null.</summary>
        private string? Complete()
        {
            if (_version is null)
            {
                return "has no lockfileVersion";
            }

            // pnpm writes what it locks after the projects, so a file cut short has versions and no packages
            var locked = lockFile._importers.Values.Any(dependencies =>
                dependencies.Values.Any(reference => !reference.StartsWith("link:", StringComparison.Ordinal))
            );
            return locked && (!_packages || (lockFile._major is 9 && !_snapshots))
                ? "is cut short or damaged: it names versions but not the packages they are"
                : null;
        }

        private string? Root()
        {
            while (yaml.Next() is var key and not MappingEnd)
            {
                var name = yaml.Text(key);
                var value = yaml.Next();
                switch (name)
                {
                    case "lockfileVersion":
                        _version = yaml.Text(value);
                        if (
                            _version
                            is not ("5" or "5.0" or "5.1" or "5.2" or "5.3" or "5.4" or "6.0" or "6.1" or "9.0")
                        )
                        {
                            var shown = _version.Length > 20 ? _version[..20] + "…" : _version;
                            return $"lockfileVersion {shown} is not supported ({Supported} are)";
                        }

                        lockFile._major = _version[0] - '0';
                        break;
                    case "importers" when value is MappingStart:
                        while (yaml.Next() is var importer and not MappingEnd)
                        {
                            var folder = yaml.Text(importer).Replace('\\', '/');
                            var body = yaml.Next();
                            if (body is not MappingStart)
                            {
                                yaml.Skip(body);
                                continue;
                            }

                            while (yaml.Next() is var section and not MappingEnd)
                            {
                                Section(folder, yaml.Text(section), yaml.Next());
                            }
                        }
                        break;
                    case "packages":
                        _packages = value is MappingStart;
                        yaml.Skip(value);
                        break;
                    case "snapshots":
                        _snapshots = value is MappingStart;
                        yaml.Skip(value);
                        break;
                    default:
                        // a single project before 9.0 has its sections at the top
                        Section(".", name, value);
                        break;
                }
            }
            return null;
        }

        private void Section(string folder, string section, ParsingEvent value)
        {
            _own |= section is "configDependencies" or "packageManagerDependencies";
            if (
                section is not ("dependencies" or "devDependencies" or "optionalDependencies")
                || value is not MappingStart
            )
            {
                yaml.Skip(value);
                return;
            }

            if (!lockFile._importers.TryGetValue(folder, out var dependencies))
            {
                lockFile._importers[folder] = dependencies = new(StringComparer.Ordinal);
            }

            while (yaml.Next() is var key and not MappingEnd)
            {
                var name = yaml.Text(key);
                var entry = yaml.Next();
                var reference = "";
                if (entry is MappingStart)
                {
                    while (yaml.Next() is var field and not MappingEnd)
                    {
                        var label = yaml.Text(field);
                        var content = yaml.Next();
                        if (label is "version")
                        {
                            reference = yaml.Text(content);
                        }
                        else
                        {
                            yaml.Skip(content);
                        }
                    }
                }
                else
                {
                    reference = yaml.Text(entry);
                }

                if (name.Length > 0 && reference.Length > 0)
                {
                    _ = dependencies.TryAdd(name, reference);
                }
            }
        }
    }
}
