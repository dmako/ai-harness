using System.Collections.Concurrent;
using System.Text;
using System.Xml.Linq;
using Harness.Core.Projects;
using Harness.Infrastructure.Git;

namespace Harness.Infrastructure.Architecture;

/// <summary>One analysis request owns its file list, successful reads and failed reads.</summary>
public sealed class AnalysisRepository(string root, IReadOnlyList<string> files, CancellationToken token = default)
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, string> _text = new(StringComparer.Ordinal);
    public string Root { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    public IReadOnlyList<string> Files { get; } = files;
    public List<string> Notes { get; } = [];
    public int PhysicalReads => _physicalReads;

    // What the analysis learned of the disk, kept while it lasts (TASK-0095): whether a path exists, where each
    // path segment leads once its links are followed, and each parsed MSBuild file. Project evaluation asks the
    // same questions thousands of times (every Directory.Build.props search walks up the same folders), and on
    // Windows each disk check costs about 0.1 ms.
    private readonly ConcurrentDictionary<string, bool> _exists = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _segments = new(StringComparer.Ordinal);
    private int _physicalReads;
    private int _diskProbes;
    private int _xmlParses;

    /// <summary>
    /// Path segments checked on disk (a link test each); each distinct segment once, unless <see cref="ReadAll"/>
    /// meets it on two threads at the same moment. What a folder's listing told is not counted.
    /// </summary>
    public int DiskProbes => _diskProbes;

    /// <summary>MSBuild files parsed; each file once, whichever reader asks.</summary>
    public int XmlParses => _xmlParses;

    internal ConcurrentDictionary<string, XElement?> Xml { get; } = new(StringComparer.Ordinal);

    internal void CountXmlParse() => Interlocked.Increment(ref _xmlParses);

    internal Dictionary<string, Harness.Core.Architecture.EvaluatedProject> Evaluations { get; } =
        new(StringComparer.Ordinal);

    public static Task<AnalysisRepository> OpenAsync(string root, CancellationToken token) =>
        OpenAsync(root, detached: false, token);

    /// <summary>
    /// Lists the repository's files. A detached analysis outlives the request that opened it (harness ui shares
    /// it between requests), so its reads never stop on that request's token.
    /// </summary>
    public static async Task<AnalysisRepository> OpenAsync(string root, bool detached, CancellationToken token)
    {
        var repository = await GitRepository.DiscoverAsync(root, token).ConfigureAwait(false);
        var files = await repository.ListFilesAsync(token).ConfigureAwait(false);
        return new(repository.Root, files, detached ? CancellationToken.None : token);
    }

    public string Read(string relative)
    {
        token.ThrowIfCancellationRequested();
        if (_text.TryGetValue(relative, out var cached))
        {
            return cached;
        }

        var (text, failure) = Load(relative);
        Keep(relative, text, failure);
        return text;
    }

    /// <summary>
    /// Reads the files not read yet side by side, so that <see cref="Read"/> finds them: opening tens of thousands one
    /// after another is most of an analysis (ARCH-0136). Texts and notes are kept in the order asked.
    /// </summary>
    internal void ReadAll(IEnumerable<string> relatives)
    {
        var wanted = relatives.Distinct(StringComparer.Ordinal).Where(file => !_text.ContainsKey(file)).ToArray();
        var read = new (string Text, string? Failure)[wanted.Length];
        // more than eight at once wait for each other in the file system and take longer
        ParallelOptions options = new() { CancellationToken = token, MaxDegreeOfParallelism = 8 };
        var folders = wanted.Select(file => Path.GetDirectoryName(file) ?? "").Distinct(StringComparer.Ordinal);
        Parallel.ForEach(folders, options, FindPlain);
        Parallel.For(0, wanted.Length, options, at => read[at] = Load(wanted[at]));
        for (var at = 0; at < wanted.Length; at++)
        {
            Keep(wanted[at], read[at].Text, read[at].Failure);
        }
    }

    /// <summary>
    /// Keeps which of a folder's entries are no links: one listing tells it of them all, for less than asking about each.
    /// </summary>
    private void FindPlain(string folder)
    {
        try
        {
            var plain = new DirectoryInfo(folder.Length is 0 ? Root : Resolve(folder))
                .EnumerateFileSystemInfos()
                .Where(entry => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(entry => entry.FullName);
            foreach (var path in plain)
            {
                _segments.TryAdd(path, path);
            }
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { /* Reading its files tells why. */
        }
    }

    private void Keep(string relative, string text, string? failure)
    {
        if (failure is not null)
        {
            Notes.Add(relative + ": " + failure);
        }

        _text.Add(relative, text);
    }

    /// <summary>The file's text, or "" and why it cannot be read; touches nothing another thread may be using.</summary>
    private (string Text, string? Failure) Load(string relative)
    {
        try
        {
            var path = Resolve(relative);
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            if (stream.Length > 4 * 1024 * 1024)
            {
                throw new InvalidDataException("analysis file exceeds the 4 MiB read limit");
            }

            using var output = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = stream.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Length + count > 4 * 1024 * 1024)
                {
                    throw new InvalidDataException("analysis file exceeds the 4 MiB read limit");
                }

                output.Write(buffer.AsSpan(0, count));
            }
            Interlocked.Increment(ref _physicalReads);
            return (Utf8.GetString(output.GetBuffer(), 0, checked((int)output.Length)), null);
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return ("", error.Message.Split('\n')[0]);
        }
    }

    /// <summary>
    /// The bytes of a listed file under a folder ("" for the repository). A link is followed only to another listed
    /// file under that folder. Unlike <see cref="Read"/> it throws, and keeps nothing.
    /// </summary>
    internal byte[] ReadBytes(string relative, string folder, int limit)
    {
        token.ThrowIfCancellationRequested();
        var actual = Relative(Resolve(relative));
        _listed ??= new(Files, IgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        if (
            !_listed.Contains(actual)
            || (
                folder.Length > 0
                && !actual.StartsWith(
                    folder + "/",
                    IgnoresCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
                )
            )
        )
        {
            throw new InvalidDataException("the link leads to a file that may not be read");
        }

        using var stream = new FileStream(
            Path.Combine(Root, actual),
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete
        );
        if (stream.Length > limit)
        {
            throw new InvalidDataException("the file is larger than its limit");
        }

        var bytes = new byte[stream.Length];
        return bytes[..stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
    }

    private HashSet<string>? _listed;

    private Kubernetes.ManifestIndex? _manifests;

    /// <summary>Which files hold manifests and applications outside charts; looked for once, when first asked.</summary>
    internal Kubernetes.ManifestIndex Manifests =>
        LazyInitializer.EnsureInitialized(ref _manifests, () => Kubernetes.ManifestIndex.Read(this));

    internal string Resolve(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Length is 0)
        {
            throw new InvalidDataException("analysis path must be relative to the repository");
        }

        var full = Path.GetFullPath(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!Within(full))
        {
            throw new InvalidDataException("analysis path leaves the repository");
        }

        var actual = Root;
        foreach (var segment in Path.GetRelativePath(Root, full).Split(Path.DirectorySeparatorChar))
        {
            actual = _segments.GetOrAdd(Path.Combine(actual, segment), Follow);
            if (!Within(actual))
            {
                throw new InvalidDataException("analysis path link leaves the repository");
            }
        }
        return actual;
    }

    /// <summary>Where a path segment leads: itself, or its link's final target.</summary>
    private string Follow(string path)
    {
        Interlocked.Increment(ref _diskProbes);
        // one question to the disk is enough for what is no link; a missing path has every attribute, this one too
        if (!new FileInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return path;
        }

        FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        return entry.LinkTarget is null
            ? path
            : entry.ResolveLinkTarget(true)?.FullName ?? throw new IOException("cannot resolve analysis path link");
    }

    internal bool Within(string full) =>
        full.Equals(Root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        || full.StartsWith(
            Root + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal
        );

    internal bool Exists(string relative) => _exists.GetOrAdd(relative, path =>
        {
            try
            {
                return Path.Exists(Resolve(path));
            }
            catch (Exception error)
                when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        });

    internal string Relative(string absolute) => Path.GetRelativePath(Root, absolute).Replace('\\', '/');

    private Dictionary<string, string>? _spellings;

    private bool? _ignoresCase;

    /// <summary>
    /// Whether the repository's file system ignores case: Windows, and macOS on its default volumes, but not a
    /// case-sensitive volume. Asked of the disk (a listed file under its name in the other case), so a solution entry
    /// that names a file in another casing is counted exactly where the disk would open it; with no file to ask,
    /// <see cref="PathIdentity"/> decides.
    /// </summary>
    public bool IgnoresCase => _ignoresCase ??= ProbeIgnoresCase();

    private bool ProbeIgnoresCase()
    {
        foreach (var file in Files)
        {
            var other = string.Create(file.Length, file, static (span, name) =>
            {
                for (var at = 0; at < name.Length; at++)
                {
                    span[at] = char.IsUpper(name[at])
                        ? char.ToLowerInvariant(name[at])
                        : char.ToUpperInvariant(name[at]);
                }
            });
            if (other.Equals(file, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (File.Exists(Path.Combine(Root, file)))
                {
                    return File.Exists(Path.Combine(Root, other));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // ask the next file
            }
        }

        return PathIdentity.Comparer.Equals("A", "a");
    }

    /// <summary>
    /// The repository's own spelling of <paramref name="relative"/>: where the file system ignores case
    /// (<see cref="IgnoresCase"/>), a solution or a ProjectReference may name src/foo/foo.csproj for
    /// src/Foo/Foo.csproj, and every path key (solution membership, references, findings) must be the file's one
    /// spelling. A path the repository does not list, or any path where case matters, is returned as it is.
    /// </summary>
    internal string Spelled(string relative)
    {
        var spellings = Volatile.Read(ref _spellings);
        if (spellings is null)
        {
            spellings = new(IgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var file in Files)
            {
                spellings.TryAdd(file, file);
            }

            Volatile.Write(ref _spellings, spellings);
        }

        return spellings.GetValueOrDefault(relative, relative);
    }

    internal static string[] Lines(string text) => text.Split('\n').Select(line => line.TrimEnd('\r')).ToArray();
}
