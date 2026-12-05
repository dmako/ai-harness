using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Harness.Infrastructure.Updates;

namespace Harness.Unit.Updates;

/// <summary>
/// GitHub as the updater sees it, in memory: the releases API and release downloads answered by URL, every request
/// recorded with its User-Agent; a URL without an answer is a 404, and Offline makes every request fail.
/// </summary>
internal sealed class FakeReleases : HttpMessageHandler
{
    public const string Api = "https://api.github.test/repos/dmako/ai-harness/releases";
    public const string Downloads = "https://github.test/dmako/ai-harness/releases/download/";

    private readonly Dictionary<string, (HttpStatusCode Status, byte[] Body)> _answers = new(StringComparer.Ordinal);

    public List<(string Url, string UserAgent)> Requests { get; } = [];

    public bool Offline { get; set; }

    public UpdateOptions Options(string? install = null, UpdateTarget? target = null, TimeProvider? time = null) =>
        new()
        {
            Handler = this,
            Releases = new Uri(Api),
            InstallDirectory = install,
            Target = target,
            Time = time ?? TimeProvider.System,
            Offline = false,
        };

    public void Answer(string url, string body, HttpStatusCode status = HttpStatusCode.OK) =>
        _answers[url] = (status, Encoding.UTF8.GetBytes(body));

    public void Answer(string url, byte[] body) => _answers[url] = (HttpStatusCode.OK, body);

    /// <summary>A release of the given archives (name → bytes) with their SHA256SUMS, as the API lists it.</summary>
    public GithubRelease Release(string tag, IReadOnlyDictionary<string, byte[]> archives, string? sums = null)
    {
        sums ??= string.Concat(
            archives.Select(a => Convert.ToHexStringLower(SHA256.HashData(a.Value)) + "  " + a.Key + "\n")
        );
        List<GithubAsset> assets = [];
        foreach (var (name, bytes) in archives.Append(new("SHA256SUMS", Encoding.UTF8.GetBytes(sums))))
        {
            var url = Downloads + tag + "/" + name;
            Answer(url, bytes);
            assets.Add(
                new GithubAsset
                {
                    Name = name,
                    BrowserDownloadUrl = new Uri(url),
                    Size = bytes.Length,
                }
            );
        }
        return new GithubRelease
        {
            TagName = tag,
            HtmlUrl = new Uri("https://github.test/dmako/ai-harness/releases/tag/" + tag),
            Assets = assets,
        };
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken
    )
    {
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        Requests.Add((url, request.Headers.UserAgent.ToString()));
        if (Offline)
        {
            throw new HttpRequestException("No such host is known.");
        }
        return Task.FromResult(
            _answers.TryGetValue(url, out var answer)
                ? new HttpResponseMessage(answer.Status) { Content = new ByteArrayContent(answer.Body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") }
        );
    }

    /// <summary>A .zip of the files (relative path → text).</summary>
    public static byte[] Zip(IReadOnlyDictionary<string, string> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return buffer.ToArray();
    }

    /// <summary>A .tar.gz of the files (relative path → text), executables marked so as the release marks them.</summary>
    public static byte[] TarGz(IReadOnlyDictionary<string, string> files)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            foreach (var (name, text) in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
                    Mode = Path.GetExtension(name).Length is 0
                        ? (UnixFileMode)0b111_101_101
                        : (UnixFileMode)0b110_100_100,
                };
                tar.WriteEntry(entry);
            }
        }
        return buffer.ToArray();
    }
}

/// <summary>A clock a test moves.</summary>
internal sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>A folder under the temp folder, deleted at the end.</summary>
internal sealed class TempFolder : IDisposable
{
    public TempFolder() => Directory.CreateDirectory(Path);

    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(), "harness-update-" + Guid.NewGuid().ToString("N"));

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    public string Write(string name, string text)
    {
        var file = Combine(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    /// <summary>Every file below the folder, relative path → text.</summary>
    public Dictionary<string, string> Files() =>
        Directory
            .EnumerateFiles(Path, "*", SearchOption.AllDirectories)
            .ToDictionary(
                f => System.IO.Path.GetRelativePath(Path, f).Replace('\\', '/'),
                File.ReadAllText,
                StringComparer.Ordinal
            );

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        { /* a test's leftovers in temp */
        }
    }
}
