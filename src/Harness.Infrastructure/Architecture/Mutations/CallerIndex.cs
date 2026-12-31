using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Harness.Core.Architecture;
using Harness.Core.Projects;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>A type whose callers are counted, as the source names it.</summary>
/// <param name="File">A file declaring it.</param>
/// <param name="Name">Its short name.</param>
/// <param name="Members">Its members that change state, by name.</param>
/// <param name="Parts">The files its members are declared in.</param>
internal sealed record CalledType(
    string File,
    string Name,
    IReadOnlyCollection<string> Members,
    IReadOnlyCollection<string> Parts
)
{
    public static CalledType Of(string file, string type, IReadOnlyList<MutatingMember> members) =>
        new(
            file,
            ShortName(type),
            members.Select(member => LastPart(member.Name)).ToHashSet(StringComparer.Ordinal),
            members.Select(member => member.Path).ToHashSet(PathIdentity.Comparer)
        );

    /// <summary>Ns.Outer&lt;T&gt;.Inner&lt;T&gt; is Inner in source.</summary>
    public static string ShortName(string type)
    {
        var name = new StringBuilder();
        var depth = 0;
        foreach (var character in type)
        {
            depth += character is '<' ? 1 : 0;
            if (depth is 0)
            {
                name.Append(character);
            }

            depth -= character is '>' ? 1 : 0;
        }

        return LastPart(name.ToString());
    }

    /// <summary>An explicitly implemented member (IStore.Save) is called by its own name.</summary>
    private static string LastPart(string name) => name[(name.LastIndexOf('.', StringComparison.Ordinal) + 1)..];
}

/// <summary>
/// Which source files may call a type's members (TASK-0338), read from their text. The provider counts a place only
/// where the member is accessed through an instance of the type (<c>store.Save()</c>, <c>store.Name = ""</c>), so a
/// calling file has the member's name after a dot, and its project is the type's or references it. A file that names
/// the type may decide which type another file's receiver is (<c>Store Create()</c>, <c>class Files : Store</c>).
/// <see cref="State"/> is a digest of all that: while it is the same, so are the counts, but for what the text does not
/// show (doc/architecture/side-effects.md).
/// </summary>
internal sealed class CallerIndex
{
    private readonly string _root;
    private readonly ProjectReach _reach;
    private readonly HashSet<string> _typeNames;
    private readonly Dictionary<string, CallingFile> _files;
    private readonly Dictionary<string, List<CallingFile>> _accessing = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<CallingFile>> _naming = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileStamp> _stamps;
    private readonly Dictionary<string, FolderStamp> _folders;
    private readonly List<CallingFile> _moved = [];

    /// <summary>The folders something came into or left since the look before, and no source file says what.</summary>
    private readonly List<string> _passed = [];

    private CallerIndex(string root, ProjectReach reach, HashSet<string> typeNames, IEnumerable<CallingFile> files)
    {
        (_root, _reach, _typeNames) = (root, reach, typeNames);
        _files = files.ToDictionary(file => file.Path, PathIdentity.Comparer);
        _stamps = _files.Values.ToDictionary(file => file.Path, file => file.Stamp, PathIdentity.Comparer);
        foreach (var file in _files.Values)
        {
            foreach (var member in file.Accesses)
            {
                Add(_accessing, member, file);
            }

            foreach (var type in file.Names.Keys)
            {
                Add(_naming, type, file);
            }
        }

        HashSet<string> folders = [""];
        foreach (var file in _files.Keys)
        {
            for (var folder = ProjectReach.Folder(file); folders.Add(folder); )
            {
                folder = ProjectReach.Folder(folder);
            }
        }

        _folders = folders.ToDictionary(folder => folder, Stamp, PathIdentity.Comparer);

        static void Add(Dictionary<string, List<CallingFile>> index, string name, CallingFile file)
        {
            if (!index.TryGetValue(name, out var list))
            {
                index[name] = list = [];
            }

            list.Add(file);
        }
    }

    /// <summary>The files whose types are asked about, those without a type left out, in the repository's order.</summary>
    public required IReadOnlyList<CallingFile> Asked { get; init; }

    public CallingFile? File(string path) => _files.GetValueOrDefault(path);

    /// <summary>
    /// Reads every file of the repository that can call C# code: tests too, and Razor files, which are compiled to it.
    /// </summary>
    public static CallerIndex Read(string root, AnalysisRepository repository)
    {
        var paths = repository.Files.Where(Calls).Distinct(PathIdentity.Comparer).ToArray();
        var texts = new (FileStamp Stamp, byte[] Content, IReadOnlyList<MutationTarget> Targets)?[paths.Length];
        Parallel.For(0, paths.Length, index =>
        {
            var path = paths[index];
            if (Content(root, path) is not { } read)
            {
                // A file that cannot be read now is neither asked nor counted.
                return;
            }

            var targets = MutationTargets.Reads(path) ? MutationTargets.Read(path, Text(read.Content)) : [];
            texts[index] = (read.Stamp, read.Content, targets);
        });
        var names = texts
            .SelectMany(text => text?.Targets ?? [])
            .Select(target => target.Name)
            .ToHashSet(StringComparer.Ordinal);
        var files = new CallingFile?[paths.Length];
        Parallel.For(0, paths.Length, index =>
        {
            if (texts[index] is { } text)
            {
                files[index] = CallingFile.Read(paths[index], text.Stamp, text.Content, text.Targets, names);
            }
        });
        var read = files.OfType<CallingFile>().ToArray();
        return new(root, ProjectReach.Read(repository), names, read)
        {
            Asked = [.. read.Where(file => file.Targets.Count > 0)],
        };
    }

    /// <summary>The state of the code a type's callers are counted in.</summary>
    public string State(CalledType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        SortedDictionary<string, string> parts = new(StringComparer.Ordinal);
        foreach (var part in type.Parts.Where(part => !PathIdentity.Comparer.Equals(part, type.File)))
        {
            // a partial type's other files: their answer says where a member is declared
            parts["part " + part] = File(part)?.Hash ?? "-";
        }

        foreach (var file in _naming.GetValueOrDefault(type.Name) ?? [])
        {
            parts["file " + file.Path] = file.Names[type.Name].ToString("x", CultureInfo.InvariantCulture);
        }

        foreach (var file in type.Members.SelectMany(member => _accessing.GetValueOrDefault(member) ?? []))
        {
            parts["file " + file.Path] = file.Hash;
        }

        var text = new StringBuilder();
        foreach (var (what, state) in parts)
        {
            if (what.StartsWith("part ", StringComparison.Ordinal) || _reach.Reaches(what["file ".Length..], type.File))
            {
                text.Append(what).Append(' ').Append(state).Append('\n');
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 8));
    }

    /// <summary>
    /// Looks which files were written, added or removed since they were read, or since the last look: an answer that
    /// came meanwhile may be about them (<see cref="Moved(CalledType)"/>). It asks the disk for times only.
    /// </summary>
    public void Look()
    {
        _passed.Clear();
        foreach (var (path, stamp) in _stamps.ToArray())
        {
            var now = FileStamp.Of(_root, path);
            if (now != stamp)
            {
                _stamps[path] = now;
                Note(path);
            }
        }

        foreach (var (folder, before) in _folders.ToArray())
        {
            if (Changed(folder) != before.Changed)
            {
                var now = _folders[folder] = Stamp(folder);
                var known = _moved.Count;
                LookInto(folder);
                if (
                    _moved.Count == known
                    && now.Others.SetEquals(before.Others)
                    && !_moved.Exists(file => ProjectReach.Folder(file.Path) == folder)
                )
                {
                    // perhaps a source file that is gone again, as after switching to a branch and back
                    _passed.Add(folder);
                }
            }
        }
    }

    /// <summary>Whether a file was written, added or removed since it was read.</summary>
    public bool Moved(string path) => _moved.Exists(file => PathIdentity.Comparer.Equals(file.Path, path));

    /// <summary>
    /// Whether such a file, as it was or as it is, may call the type; or one that came and went since the last look.
    /// </summary>
    public bool Moved(CalledType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return _moved.Exists(file =>
                type.Parts.Contains(file.Path, PathIdentity.Comparer)
                || (file.Names.ContainsKey(type.Name) || type.Members.Any(file.Accesses.Contains))
                    && _reach.Reaches(file.Path, type.File)
            ) || _passed.Exists(folder => _reach.Reaches($"{folder}/any", type.File));
    }

    private void Note(string path)
    {
        if (File(path) is { } before)
        {
            _moved.Add(before);
        }

        if (Content(_root, path) is { } read)
        {
            _moved.Add(CallingFile.Read(path, read.Stamp, read.Content, [], _typeNames));
        }
    }

    /// <summary>Finds the new source files of a folder in which something was added, removed or renamed.</summary>
    private void LookInto(string folder)
    {
        try
        {
            foreach (var entry in new DirectoryInfo(Path.Combine(_root, folder)).EnumerateFileSystemInfos())
            {
                var path = Path.GetRelativePath(_root, entry.FullName).Replace('\\', '/');
                if (entry is DirectoryInfo)
                {
                    if (!_folders.ContainsKey(path) && !Skipped(entry.Name))
                    {
                        _folders[path] = Stamp(path);
                        LookInto(path);
                    }
                }
                else if (Calls(path) && !_stamps.ContainsKey(path))
                {
                    _stamps[path] = FileStamp.Of(_root, path);
                    Note(path);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Gone again: its files are found missing.
        }
    }

    /// <summary>Folders that hold no source of the repository: build output, packages, and tools' own.</summary>
    private static bool Skipped(string name) =>
        name.StartsWith('.', StringComparison.Ordinal)
        || name.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || name.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || name is "node_modules";

    private DateTime Changed(string folder) => Directory.GetLastWriteTimeUtc(Path.Combine(_root, folder));

    private FolderStamp Stamp(string folder)
    {
        var changed = Changed(folder);
        try
        {
            return new(
                changed,
                new DirectoryInfo(Path.Combine(_root, folder))
                    .EnumerateFileSystemInfos()
                    .Where(entry => entry is DirectoryInfo ? Skipped(entry.Name) : !Calls(entry.Name))
                    .Select(entry => entry.Name)
                    .ToHashSet(PathIdentity.Comparer)
            );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(changed, []);
        }
    }

    private static bool Calls(string path) =>
        Path.GetExtension(path).ToUpperInvariant() is ".CS" or ".RAZOR" or ".CSHTML";

    private static string Text(byte[] content) => Encoding.UTF8.GetString(content);

    private static (FileStamp Stamp, byte[] Content)? Content(string root, string path)
    {
        try
        {
            // the time first: written while it is read, it counts as changed
            return (FileStamp.Of(root, path), System.IO.File.ReadAllBytes(Path.Combine(root, path)));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A folder's time, and what is in it that is no source: a bin folder a build made there explains it.</summary>
internal sealed record FolderStamp(DateTime Changed, HashSet<string> Others);

/// <summary>A file's size and time, to see that it was written; both zero when it is not there.</summary>
internal readonly record struct FileStamp(long Length, DateTime Written)
{
    public static FileStamp Of(string root, string path)
    {
        var file = new FileInfo(Path.Combine(root, path));
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc) : default;
    }
}

/// <summary>What one source file says of others' members and types.</summary>
/// <param name="Path">The file, relative to the repository.</param>
/// <param name="Stamp">Its size and time when it was read.</param>
/// <param name="Hash">The SHA-256 of its content.</param>
/// <param name="Targets">The types it declares that are asked about.</param>
/// <param name="Accesses">Every name after a dot, in comments and strings too: none is missed.</param>
/// <param name="Names">The types it names, each with a digest of the lines that do.</param>
internal sealed record CallingFile(
    string Path,
    FileStamp Stamp,
    string Hash,
    IReadOnlyList<MutationTarget> Targets,
    IReadOnlySet<string> Accesses,
    IReadOnlyDictionary<string, ulong> Names
)
{
    public static CallingFile Read(
        string path,
        FileStamp stamp,
        byte[] content,
        IReadOnlyList<MutationTarget> targets,
        HashSet<string> types
    )
    {
        var text = Encoding.UTF8.GetString(content);
        HashSet<string> accesses = new(StringComparer.Ordinal);
        Dictionary<string, ulong> names = new(StringComparer.Ordinal);
        Scan(text, accesses, names, types);
        return new(path, stamp, Convert.ToHexStringLower(SHA256.HashData(content)), targets, accesses, names);
    }

    private static void Scan(
        string text,
        HashSet<string> accesses,
        Dictionary<string, ulong> names,
        HashSet<string> types
    )
    {
        var known = types.GetAlternateLookup<ReadOnlySpan<char>>();
        var seen = accesses.GetAlternateLookup<ReadOnlySpan<char>>();
        HashSet<string> onLine = new(StringComparer.Ordinal);
        var line = 0;
        var before = '\0';
        for (var index = 0; index < text.Length; )
        {
            var character = text[index];
            if (!Word(character))
            {
                if (character is '\n')
                {
                    line = index + 1;
                    onLine.Clear();
                }

                // store.@Save and a dot at the end of the line above
                before = char.IsWhiteSpace(character) || character is '@' ? before : character;
                index++;
                continue;
            }

            var start = index;
            while (index < text.Length && Word(text[index]))
            {
                index++;
            }

            var word = text.AsSpan(start, index - start);
            if (before is '.')
            {
                seen.Add(word);
            }

            before = ' ';
            if (known.TryGetValue(word, out var type) && onLine.Add(type))
            {
                names[type] = Digest(names.GetValueOrDefault(type, 14695981039346656037), Line(text, line));
            }
        }
    }

    private static ReadOnlySpan<char> Line(string text, int start)
    {
        var rest = text.AsSpan(start);
        var end = rest.IndexOf('\n');
        return (end < 0 ? rest : rest[..end]).Trim();
    }

    /// <summary>FNV-1a over the line, going on from the lines before.</summary>
    private static ulong Digest(ulong digest, ReadOnlySpan<char> line)
    {
        foreach (var character in line)
        {
            digest = unchecked((digest ^ character) * 1099511628211);
        }

        return unchecked((digest ^ '\n') * 1099511628211);
    }

    private static bool Word(char character) => char.IsLetterOrDigit(character) || character is '_';
}
