using System.Formats.Tar;
using System.IO.Compression;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>Unpacks a packed chart (<c>.tgz</c>) in memory, within the budget of the chart it belongs to.</summary>
internal static class HelmArchive
{
    /// <summary>The files by their path in the chart; the archive's top folder is dropped, links are left out.</summary>
    public static Dictionary<string, byte[]> Unpack(byte[] archive, HelmBudget budget)
    {
        Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        try
        {
            using var gzip = new GZipStream(new MemoryStream(archive, writable: false), CompressionMode.Decompress);
            using var counted = new CountedStream(gzip, budget);
            using var tar = new TarReader(counted);
            while (tar.GetNextEntry() is { } entry)
            {
                budget.File();
                if (
                    entry.EntryType
                    is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile)
                )
                {
                    continue;
                }

                var path = Inside(entry.Name);
                if (entry.Length > budget.Limits.FileBytes)
                {
                    throw HelmException.Limit("a packed chart has a file larger than Helm allows");
                }

                using var content = new MemoryStream();
                entry.DataStream?.CopyTo(content);
                files[path] = content.ToArray();
            }
        }
        catch (Exception error)
            when (error is InvalidDataException or IOException or FormatException or ArgumentException)
        {
            throw HelmException.Unknown("harness cannot unpack the chart: " + error.Message.Split('\n')[0]);
        }

        return files.Count > 0 ? files : throw HelmException.Chart("the packed chart is empty");
    }

    private static string Inside(string name)
    {
        var parts = name.Replace('\\', '/').Split('/');
        // an absolute name, or one that starts above the target, is refused too, though its first part is dropped
        var path = parts
            .Skip(parts[0] is "" or ".." ? parts.Length : 1)
            .Where(part => part is not ("" or "."))
            .ToArray();
        return path.Length > 0 && !path.Contains("..") && !path[0].Contains(':', StringComparison.Ordinal)
            ? string.Join('/', path)
            : throw HelmException.Chart("the packed chart has a file outside its folder");
    }

    /// <summary>Counts what the archive unpacks to while it is read, headers and skipped files included.</summary>
    private sealed class CountedStream(Stream inner, HelmBudget budget) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var count = inner.Read(buffer);
            budget.Bytes(count);
            return count;
        }

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
