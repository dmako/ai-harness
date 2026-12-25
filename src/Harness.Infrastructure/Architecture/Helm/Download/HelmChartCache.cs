using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>A packed chart of the cache.</summary>
/// <param name="Digest">The SHA-256 of the archive, in lower-case hex.</param>
internal sealed record HelmCachedChart(string Version, string Digest, byte[] Archive);

/// <summary>
/// Downloaded charts beside the machine's harness configuration (cache/helm), shared by the user's projects: a folder
/// per repository (its host and a hash of its URL), in it one per chart, and in that
/// <c>version_digest.tgz</c>. A file is written whole or not at all, and one that no longer has its digest counts as
/// missing. Deleting the folder, or any part of it, only means that the charts are downloaded again.
/// </summary>
public sealed class HelmChartCache(string directory)
{
    /// <summary>The largest packed chart that is downloaded or read; the largest public ones have about 1 MB.</summary>
    internal const int MostArchiveBytes = 20 * 1024 * 1024;

    private const string Extension = ".tgz";

    public string Directory => directory;

    public static HelmChartCache For(string globalConfigurationPath) =>
        new(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "cache", "helm"));

    /// <summary>The locked version, or without one the newest that fits the range; null when there is none.</summary>
    internal HelmCachedChart? Find(HelmSource source, string name, string range, string? locked)
    {
        try
        {
            var folder = new DirectoryInfo(Folder(source, name));
            if (!folder.Exists)
            {
                return null;
            }

            var wanted = locked is null ? null : HelmVersionRange.ReadVersion(locked);
            var candidates = folder
                .EnumerateFiles("*" + Extension)
                .Select(file => (File: file, Parts: Path.GetFileNameWithoutExtension(file.Name).Split('_')))
                .Where(item => item.Parts.Length is 2 && item.File.Length <= MostArchiveBytes)
                .Select(item => (item.File, Text: item.Parts[0], Digest: item.Parts[1]))
                .Select(item => (item.File, item.Text, item.Digest, Version: HelmVersionRange.ReadVersion(item.Text)))
                .Where(item =>
                    item.Version is not null
                    && (wanted is null ? HelmVersionRange.Fits(range, item.Text) : item.Version == wanted)
                )
                .OrderByDescending(item => item.Version)
                .ThenByDescending(item => item.File.LastWriteTimeUtc);
            foreach (var item in candidates)
            {
                if (Read(item.File.FullName, item.Digest) is { } archive)
                {
                    return new(item.Text, item.Digest, archive);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // a cache that cannot be read has nothing
        }

        return null;
    }

    /// <summary>
    /// Changes whenever a chart is added, removed or written again; a render that used the cache is good while it stays.
    /// </summary>
    public string State()
    {
        try
        {
            var folder = new DirectoryInfo(directory);
            return folder.Exists
                ? DigestOf(
                    Encoding.UTF8.GetBytes(
                        string.Join(
                            '\n',
                            folder
                                .EnumerateFiles("*" + Extension, SearchOption.AllDirectories)
                                .Select(file =>
                                    string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"{file.FullName}|{file.Length}|{file.LastWriteTimeUtc.Ticks}"
                                    )
                                )
                                .Order(StringComparer.Ordinal)
                        )
                    )
                )
                : "none";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "unreadable:" + Guid.NewGuid().ToString("N");
        }
    }

    /// <summary>
    /// Adds a chart, checked by whoever downloaded it; false when it was there already. Two that add the same one at
    /// once both succeed: the file's name says what is in it.
    /// </summary>
    internal bool Save(HelmSource source, string name, string version, string digest, byte[] archive)
    {
        var folder = Folder(source, name);
        var path = Path.Combine(folder, $"{version}_{digest}{Extension}");
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (Read(path, digest) is not null)
            {
                return false;
            }

            StorageFiles.CreateDirectory(folder);
            File.WriteAllBytes(temporary, archive);
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Remove(temporary);
            return Read(path, digest) is not null
                ? false
                : throw new PackageSourceException(
                    "cache",
                    "the chart was downloaded but could not be written to harness's cache",
                    "check the free space and the permissions of " + directory
                );
        }
    }

    internal static string DigestOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static void Remove(string temporary)
    {
        try
        {
            File.Delete(temporary);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // a leftover temporary file is never read
        }
    }

    private static byte[]? Read(string path, string digest)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MostArchiveBytes)
            {
                return null;
            }

            var content = new byte[stream.Length];
            stream.ReadExactly(content);
            return DigestOf(content) == digest ? content : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Hashes make the folders' names safe and distinct whatever the chart wrote; the rest is for people.</summary>
    private string Folder(HelmSource source, string name) =>
        Path.Combine(directory, Named(source.Host ?? "", source.Key), Named(name, name));

    private static string Named(string shown, string key) =>
        new string([
            .. shown.Take(60).Select(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' ? letter : '_'),
        ])
        + "-"
        + DigestOf(Encoding.UTF8.GetBytes(key))[..16];
}
