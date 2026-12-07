using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Harness.Infrastructure.Updates;

/// <summary>An update that could not be made; nothing was replaced (or what was has been restored).</summary>
public sealed class UpdateException : Exception
{
    public UpdateException() { }

    public UpdateException(string message)
        : base(message) { }

    public UpdateException(string message, Exception? inner)
        : base(message, inner) { }
}

/// <summary>What an update replaced, and the moved-aside files it could not delete yet (running executables).</summary>
public sealed record UpdateResult(
    string Version,
    string Directory,
    IReadOnlyList<string> Archives,
    IReadOnlyList<string> Replaced,
    IReadOnlyList<string> Kept,
    IReadOnlyList<string> Notes
);

/// <summary>
/// Updates the harness executables in place from a GitHub release. The archive for this runtime (and the desktop
/// app's, when harness-ui-app is installed beside harness) is downloaded into a staging folder beside the
/// executables and checked against the release's SHA256SUMS before anything is extracted; a mismatch stops the update
/// with nothing replaced. Then each file the archive holds is moved in: harness's executables and native libraries,
/// and its other files (README, licences) only where they are already installed. Each file it replaces is first moved
/// aside to NAME.old (a running executable can be renamed, even on Windows); a failure moves them back. The .old files
/// are deleted at once where possible, else at the next update or start. Nothing else in the folder is touched.
/// </summary>
public sealed class UpdateInstaller(UpdateOptions? options = null)
{
    public const string AsideSuffix = ".old";
    private const string StagingPrefix = ".harness-update-";
    private const long MaxArchiveBytes = 1L << 30;
    private const int MaxEntries = 10_000;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);
    private readonly UpdateOptions _options = options ?? new UpdateOptions();

    /// <summary>
    /// The folder of the running harness executable, or null when this process is not one (dotnet running a build,
    /// a test host): only a harness started from its own executable can update itself.
    /// </summary>
    public static string? RunningInstall(string? processPath = null)
    {
        processPath ??= Environment.ProcessPath;
        return
            processPath is { Length: > 0 }
            && string.Equals(
                Path.GetFileNameWithoutExtension(processPath),
                "harness",
                StringComparison.OrdinalIgnoreCase
            )
            ? Path.GetDirectoryName(Path.GetFullPath(processPath))
            : null;
    }

    /// <summary>Installs <paramref name="release"/> into the install folder; progress gets one line per step.</summary>
    public async Task<UpdateResult> InstallAsync(
        GithubRelease release,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(release);
        var directory =
            _options.InstallDirectory
            ?? RunningInstall()
            ?? throw new UpdateException(
                "this harness was not started from its release executable; download the release instead"
            );
        var target =
            _options.Target
            ?? UpdateTarget.Current
            ?? throw new UpdateException("harness has no release for this runtime");
        directory = Path.GetFullPath(directory);
        // one update at a time per install, across processes (the CLI and harness ui)
        await using var running = Lock(directory);
        return await InstallAsync(release, target, directory, progress, cancellationToken).ConfigureAwait(false);
    }

    private static FileStream Lock(string directory)
    {
        try
        {
            return new FileStream(
                Path.Combine(directory, StagingPrefix + "lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            );
        }
        catch (UnauthorizedAccessException exception)
        {
            throw CannotWrite(directory, exception);
        }
        catch (DirectoryNotFoundException exception)
        {
            throw new UpdateException(directory + " does not exist", exception);
        }
        catch (IOException exception)
        {
            throw new UpdateException("an update is already running", exception);
        }
    }

    private static UpdateException CannotWrite(string directory, Exception exception) =>
        new(
            $"cannot write to {directory} ({exception.Message}); update as a user who can, or replace the files by hand",
            exception
        );

    private async Task<UpdateResult> InstallAsync(
        GithubRelease release,
        UpdateTarget target,
        string directory,
        IProgress<string>? progress,
        CancellationToken cancellationToken
    )
    {
        var version = release.Version?.Text ?? release.TagName;
        var main =
            target.MainArchive(release)
            ?? throw new UpdateException($"release {release.TagName} has no archive for {target}");
        var sums =
            UpdateTarget.Sums(release)
            ?? throw new UpdateException($"release {release.TagName} has no {UpdateTarget.SumsName} to verify it with");
        List<GithubAsset> archives = [main];
        List<string> notes = [];
        if (File.Exists(Path.Combine(directory, target.Executable("harness-ui-app"))))
        {
            if (target.AppArchive(release) is { } app)
            {
                archives.Add(app);
            }
            else
            {
                notes.Add($"release {release.TagName} has no desktop app archive for {target}; harness-ui-app stays");
            }
        }
        CleanStale(directory);
        var staging = Path.Combine(directory, StagingPrefix + Guid.NewGuid().ToString("N")[..12]);
        try
        {
            Directory.CreateDirectory(staging);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw CannotWrite(directory, exception);
        }
        try
        {
            using var client = UpdateOptions.Client(_options.Handler, DownloadTimeout);
            var checksums = ParseSums(await DownloadTextAsync(client, sums, cancellationToken).ConfigureAwait(false));
            List<string> extracted = [];
            foreach (var archive in archives)
            {
                progress?.Report($"Downloading {archive.Name}");
                var file = Path.Combine(staging, archive.Name);
                await DownloadAsync(client, archive, file, cancellationToken).ConfigureAwait(false);
                Verify(file, archive.Name, checksums);
                progress?.Report($"Verified {archive.Name} against {UpdateTarget.SumsName}");
                var into = Path.Combine(
                    staging,
                    "files-" + extracted.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)
                );
                Extract(file, into);
                extracted.Add(into);
            }
            var plan = Plan(directory, extracted, target);
            if (!plan.Any(step => Path.GetFileName(step.Target) == target.Executable("harness")))
            {
                throw new UpdateException($"{main.Name} holds no {target.Executable("harness")}; nothing was replaced");
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report($"Replacing {plan.Count} files in {directory}");
            var kept = Replace(plan);
            RemoveRetired(directory, target, kept, notes);
            return new UpdateResult(
                version,
                directory,
                [.. archives.Select(a => a.Name)],
                [.. plan.Select(step => Path.GetRelativePath(directory, step.Target))],
                kept,
                notes
            );
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>Executables an earlier release installed that harness no longer ships; updates remove them.</summary>
    internal static readonly IReadOnlyList<string> Retired = ["harness-graphify"];

    /// <summary>
    /// Moves each retired executable in <paramref name="directory"/> aside and deletes it; one still running stays
    /// moved aside (in <paramref name="kept"/>) for the next update to delete. Each removal is a note.
    /// </summary>
    private static void RemoveRetired(string directory, UpdateTarget target, List<string> kept, List<string> notes)
    {
        foreach (var name in Retired.Select(target.Executable))
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                var aside = Aside(path);
                File.Move(path, aside);
                if (!TryDelete(aside))
                {
                    kept.Add(aside);
                }
                notes.Add($"removed {name}: harness no longer ships it");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                notes.Add($"could not remove {name} ({exception.Message}): delete it by hand");
            }
        }
    }

    /// <summary>
    /// Deletes what an earlier update left in <paramref name="directory"/>: moved-aside harness files (NAME.old or
    /// NAME.N.old beside a NAME it installed, or of a retired executable) whose process has ended, and staging folders.
    /// Never anything else.
    /// </summary>
    public static void CleanStale(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*" + AsideSuffix))
            {
                if (
                    Original(file) is { } original
                    && Installed(Path.GetFileName(original))
                    && (File.Exists(original) || IsRetired(Path.GetFileName(original)))
                )
                {
                    TryDelete(file);
                }
            }
            foreach (var staging in Directory.EnumerateDirectories(directory, StagingPrefix + "*"))
            {
                TryDeleteDirectory(staging);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { /* the next update tries again */
        }
    }

    /// <summary>At start: cleans up after an update when the running executable's moved-aside copy is still there.</summary>
    public static void CleanAfterUpdate(string? processPath = null)
    {
        if (
            RunningInstall(processPath) is { } directory
            && File.Exists((processPath ?? Environment.ProcessPath) + AsideSuffix)
        )
        {
            CleanStale(directory);
        }
    }

    /// <summary>SHA256SUMS as sha256sum writes it ("HASH  name" or "HASH *name"), by file name.</summary>
    public static Dictionary<string, string> ParseSums(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var space = line.IndexOfAny([' ', '\t']);
            if (space != 64 || !line[..64].All(char.IsAsciiHexDigit))
            {
                continue;
            }
            var name = line[space..].Trim().TrimStart('*').Replace('\\', '/');
            sums[name[(name.LastIndexOf('/', StringComparison.Ordinal) + 1)..]] = line[..64].ToUpperInvariant();
        }
        return sums;
    }

    /// <summary>Throws unless the file's SHA-256 is the one SHA256SUMS lists for it.</summary>
    public static void Verify(string file, string name, IReadOnlyDictionary<string, string> sums)
    {
        ArgumentNullException.ThrowIfNull(sums);
        if (!sums.TryGetValue(name, out var expected))
        {
            throw new UpdateException($"{UpdateTarget.SumsName} does not list {name}; nothing was replaced");
        }
        using var stream = File.OpenRead(file);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            throw new UpdateException(
                $"{name}: SHA-256 {actual} does not match {UpdateTarget.SumsName} ({expected}); nothing was replaced"
            );
        }
    }

    /// <summary>
    /// Extracts a .zip or .tar.gz into <paramref name="into"/>: regular files and folders only, none outside it, and
    /// no more than a release holds (the archive was verified against SHA256SUMS first).
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "S5042",
        Justification = "The archive's hash is verified first; entries are bounded in count and size and kept inside the folder."
    )]
    public static void Extract(string archive, string into)
    {
        ArgumentNullException.ThrowIfNull(archive);
        var root = Path.GetFullPath(into);
        Directory.CreateDirectory(root);
        if (archive.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            using var zip = ZipFile.OpenRead(archive);
            Bound(zip.Entries.Count, zip.Entries.Sum(e => e.Length));
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/', StringComparison.Ordinal))
                {
                    continue;
                }
                var destination = Inside(root, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }
            return;
        }
        using var file = File.OpenRead(archive);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var tar = new TarReader(gzip);
        var count = 0;
        var size = 0L;
        while (tar.GetNextEntry() is { } entry)
        {
            count++;
            size += entry.Length;
            Bound(count, size);
            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(Inside(root, entry.Name));
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                var destination = Inside(root, entry.Name);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: false);
            }
        }
    }

    private static void Bound(int entries, long bytes)
    {
        if (entries > MaxEntries || bytes > MaxArchiveBytes * 4)
        {
            throw new UpdateException("the archive holds more than any harness release");
        }
    }

    /// <summary>
    /// The files to move in, staged file to installed file: every executable and native library at an archive's top
    /// level, and its other files only where the install already has them (or their folder, as LICENSES). The first
    /// archive wins when two hold the same file.
    /// </summary>
    internal static List<(string Source, string Target)> Plan(
        string directory,
        IReadOnlyList<string> extracted,
        UpdateTarget target
    )
    {
        var plan = new List<(string Source, string Target)>();
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in extracted)
        {
            foreach (
                var source in Directory
                    .EnumerateFiles(root, "*", SearchOption.AllDirectories)
                    .Order(StringComparer.Ordinal)
            )
            {
                var relative = Path.GetRelativePath(root, source);
                var destination = Path.Combine(directory, relative);
                var topLevel = Path.GetDirectoryName(relative) is null or "";
                var wanted =
                    topLevel && Installed(relative)
                    || File.Exists(destination)
                    || !topLevel && Directory.Exists(Path.GetDirectoryName(destination));
                if (wanted && !Directory.Exists(destination) && taken.Add(relative))
                {
                    if (
                        !target.Windows
                        && topLevel
                        && Path.GetExtension(relative).Length is 0
                        && !OperatingSystem.IsWindows()
                    )
                    {
                        File.SetUnixFileMode(source, File.GetUnixFileMode(source) | Executable);
                    }
                    plan.Add((source, destination));
                }
            }
        }
        return plan;
    }

    /// <summary>
    /// Moves each staged file in, the installed one moved aside first; on a failure every step taken is undone (the
    /// new file removed, the old one moved back) and the failure thrown. Answers the moved-aside files it could not
    /// delete (on Windows, the running executables).
    /// </summary>
    internal static List<string> Replace(IReadOnlyList<(string Source, string Target)> plan)
    {
        var steps = new List<Step>();
        try
        {
            foreach (var (source, target) in plan)
            {
                var step = new Step(target);
                steps.Add(step);
                if (File.Exists(target))
                {
                    var aside = Aside(target);
                    File.Move(target, aside);
                    step.MovedAside = aside;
                }
                File.Move(source, target);
                step.MovedIn = true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var failures = Rollback(steps);
            throw new UpdateException(
                "replacing "
                    + Path.GetFileName(steps[^1].Target)
                    + " failed ("
                    + exception.Message
                    + "); "
                    + (
                        failures.Count is 0
                            ? "every file was restored"
                            : "could not restore " + string.Join(", ", failures) + ": rename each NAME.old back by hand"
                    ),
                exception
            );
        }
        var kept = new List<string>();
        kept.AddRange(steps.Select(s => s.MovedAside).OfType<string>().Where(aside => !TryDelete(aside)));
        return kept;
    }

    private static List<string> Rollback(List<Step> steps)
    {
        var failures = new List<string>();
        for (var index = steps.Count - 1; index >= 0; index--)
        {
            var step = steps[index];
            try
            {
                if (step.MovedIn)
                {
                    File.Delete(step.Target);
                }
                if (step.MovedAside is not null)
                {
                    File.Move(step.MovedAside, step.Target);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(step.Target));
            }
        }
        return failures;
    }

    /// <summary>NAME.old, or NAME.N.old while an older NAME.old cannot be deleted (it is still running).</summary>
    private static string Aside(string target)
    {
        var aside = target + AsideSuffix;
        var n = 0;
        while (File.Exists(aside) && !TryDelete(aside))
        {
            n++;
            aside = target + "." + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + AsideSuffix;
        }
        return aside;
    }

    /// <summary>The file a moved-aside one was: NAME for NAME.old and NAME.N.old.</summary>
    private static string? Original(string aside)
    {
        if (!aside.EndsWith(AsideSuffix, StringComparison.Ordinal))
        {
            return null;
        }
        var original = aside[..^AsideSuffix.Length];
        var dot = original.LastIndexOf('.', StringComparison.Ordinal);
        return dot > 0 && original[(dot + 1)..] is { Length: > 0 } n && n.All(char.IsAsciiDigit)
            ? original[..dot]
            : original;
    }

    private static bool IsRetired(string name) =>
        Retired.Contains(
            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^".exe".Length] : name,
            StringComparer.OrdinalIgnoreCase
        );

    /// <summary>A file every update installs: harness's executables (harness*) and native libraries.</summary>
    private static bool Installed(string name) =>
        name.StartsWith("harness", StringComparison.OrdinalIgnoreCase)
            && (Path.GetExtension(name) is "" || name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        || Path.GetExtension(name).ToUpperInvariant() is ".DLL" or ".SO" or ".DYLIB";

    private const UnixFileMode Executable =
        UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private static string Inside(string root, string name)
    {
        var destination = Path.GetFullPath(Path.Combine(root, name));
        return destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? destination
            : throw new UpdateException("the archive has an entry outside its folder: " + name);
    }

    private static async Task<string> DownloadTextAsync(HttpClient client, GithubAsset asset, CancellationToken token)
    {
        using var response = await client.GetAsync(Address(asset), token).ConfigureAwait(false);
        Ensure(response, asset);
        return Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
    }

    private static async Task DownloadAsync(HttpClient client, GithubAsset asset, string file, CancellationToken token)
    {
        using var response = await client
            .GetAsync(Address(asset), HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        Ensure(response, asset);
        await using var source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var destination = File.Create(file);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaxArchiveBytes)
            {
                throw new UpdateException(asset.Name + " is larger than any harness release");
            }
            await destination.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        if (asset.Size > 0 && total != asset.Size)
        {
            throw new UpdateException($"{asset.Name}: downloaded {total} of {asset.Size} bytes; nothing was replaced");
        }
    }

    private static Uri Address(GithubAsset asset) =>
        asset.BrowserDownloadUrl is { IsAbsoluteUri: true, Scheme: "https" or "http" } uri
            ? uri
            : throw new UpdateException("the release lists no download address for " + asset.Name);

    private static void Ensure(HttpResponseMessage response, GithubAsset asset)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new UpdateException(
                $"downloading {asset.Name}: GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}"
            );
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return !File.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        { /* a later update deletes it */
        }
    }

    private sealed class Step(string target)
    {
        public string Target { get; } = target;
        public string? MovedAside { get; set; }
        public bool MovedIn { get; set; }
    }
}
