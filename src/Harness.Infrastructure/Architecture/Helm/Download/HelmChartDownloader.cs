using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>
/// Downloads a chart's missing dependencies into the cache. This is the only code of the Helm support that sends a
/// request, and it runs only when the user asks for it: a sync, a render and a page use
/// <see cref="HelmDependencyReader"/>. Nothing is written to the repository.
/// </summary>
public sealed partial class HelmChartDownloader
{
    /// <summary>The largest index read; those of the largest public repositories have some 10 MB.</summary>
    private const int MostIndexBytes = 32 * 1024 * 1024;

    private readonly HelmChartCache _cache;
    private readonly HttpClient _http;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly TimeSpan _wait;

    public HelmChartDownloader(HelmChartCache cache)
        : this(cache, HelmHttp.Default) { }

    /// <param name="wait">How long one request of the user may take in all.</param>
    internal HelmChartDownloader(
        HelmChartCache cache,
        HttpClient http,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        TimeSpan? wait = null
    )
    {
        _cache = cache;
        _http = http;
        _resolve = resolve ?? Dns.GetHostAddressesAsync;
        _wait = wait ?? TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// Downloads what <see cref="HelmDependencyReader.Read"/> says is missing and can be had. One that fails says why
    /// and the others are kept. The cache is written at the end only, so a cancelled download leaves it as it was.
    /// </summary>
    /// <param name="hosts">The hosts the user agreed to, as <see cref="HelmDependencyReport.Downloads"/> named them.</param>
    /// <exception cref="HelmHostsException">A chart would come from a host that is not among them; nothing was sent.</exception>
    /// <exception cref="ArgumentException">There is no such chart.</exception>
    public Task<HelmDownloadReport> DownloadAsync(
        AnalysisRepository repository,
        HelmRenderRequest request,
        IReadOnlyCollection<string> hosts,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(request);
        return DownloadAsync(repository, [request], request.Chart, hosts, token);
    }

    /// <summary>
    /// The same for an application: its charts of registries and what its local charts need. The application is read
    /// from the repository, so whoever asks cannot name another address.
    /// </summary>
    public Task<HelmDownloadReport> DownloadApplicationAsync(
        AnalysisRepository repository,
        string application,
        IReadOnlyCollection<string> hosts,
        CancellationToken token
    ) => DownloadAsync(repository, new Argo.ArgoDeployment(repository, application, token).Charts(), "", hosts, token);

    /// <summary>The same for what several charts need together: the user agrees once, to the hosts of all of them.</summary>
    /// <param name="about">What the report calls them.</param>
    internal async Task<HelmDownloadReport> DownloadAsync(
        AnalysisRepository repository,
        IReadOnlyList<HelmRenderRequest> requests,
        string about,
        IReadOnlyCollection<string> hosts,
        CancellationToken token
    )
    {
        var reader = new HelmDependencyReader(_cache);
        var before = reader.Resolve(repository, requests, about, token);
        var other = before.Report.Downloads.Select(one => one.Host).Except(hosts, StringComparer.OrdinalIgnoreCase);
        if (other.ToArray() is { Length: > 0 } unnamed)
        {
            throw new HelmHostsException(unnamed);
        }

        var run = new Run(repository, new(_http, _resolve));
        Dictionary<int, HelmDependencyProblem> problems = [];
        List<(HelmWanted Wanted, Fetched Chart)> fetched = [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(_wait);
        foreach (var wanted in before.Wanted)
        {
            try
            {
                fetched.Add((wanted, await run.FetchAsync(wanted, limit.Token).ConfigureAwait(false)));
            }
            catch (PackageSourceException error)
            {
                problems[wanted.Index] = Problem(error, wanted);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                problems[wanted.Index] = new(
                    "unreachable",
                    $"unreachable, the download did not finish within {_wait.TotalMinutes:0.##} min",
                    "try again: what was downloaded in that time is kept"
                );
            }
        }

        token.ThrowIfCancellationRequested();
        List<string> downloaded = [];
        foreach (var (wanted, chart) in fetched)
        {
            try
            {
                if (_cache.Save(wanted.Source, wanted.Name, chart.Version, chart.Digest, chart.Archive))
                {
                    downloaded.Add($"{wanted.Name} {chart.Version}");
                }
            }
            catch (PackageSourceException error)
            {
                problems[wanted.Index] = Problem(error, wanted);
            }
        }

        var after = reader.Resolve(repository, requests, about, token).Report;
        // a chart that is there now can bring dependencies of its own along: each problem goes to its own chart
        var places = before.Report.Dependencies.Select((one, index) => (one, index)).ToArray();
        return new(
            after with
            {
                Dependencies =
                [
                    .. after.Dependencies.Select(one =>
                        one is { State: HelmDependencyStates.Missing, Problem: null }
                        && Array.Find(places, place => problems.ContainsKey(place.index) && Same(place.one, one))
                            is { one: not null } failed
                            ? one with
                            {
                                Problem = problems[failed.index],
                            }
                            : one
                    ),
                ],
            }
        )
        {
            Downloaded = downloaded,
            Contacted = run.Contacted,
            Notes = run.Notes,
        };
    }

    private static bool Same(HelmDependency one, HelmDependency other) =>
        (one.Parent, one.Name, one.Alias, one.Range, one.Repository)
        == (other.Parent, other.Name, other.Alias, other.Range, other.Repository);

    private static HelmDependencyProblem Problem(PackageSourceException error, HelmWanted wanted)
    {
        var fix = error.Fix.Length > 0 ? error.Fix : "try again later, and check the network or proxy";
        if (error.Kind is "unauthorized" && wanted.Source.By is not HelmSource.ChartFile)
        {
            // nothing can be put into charts/ of an application
            fix = "use a repository that anybody may read; harness draws the chart only when it can download it";
        }

        return new(
            error.Kind,
            error.Kind is "tls" or "unreachable" or "unauthorized" or "invalid"
                ? PackageSourceProblem.ReasonOf(error.Kind, error.Message)
                : error.Message,
            fix
        );
    }

    /// <summary>What a server says that wants to know who asks.</summary>
    internal static PackageSourceException Login(HelmAnswer answer) =>
        new(
            "unauthorized",
            $"{(int)answer.Status}: {HelmSource.HostOf(answer.Url)} asks for a login, and harness downloads charts "
                + "without one",
            "use a repository that anybody may read, or run helm dependency build and keep charts/ in Git"
        );

    internal static void Verify(byte[] archive, string digest, string by)
    {
        if (
            !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(HelmChartCache.DigestOf(archive)),
                Encoding.ASCII.GetBytes(digest)
            )
        )
        {
            throw new PackageSourceException(
                "digest",
                $"the packed chart does not have the digest that {by} gives, so it was changed or damaged on the way",
                "try again; if it stays so, ask whoever runs the repository"
            );
        }
    }

    [GeneratedRegex(@"^[0-9A-Za-z.+-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionText();

    [GeneratedRegex(@"^(?:sha256:)?([0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Text();

    /// <summary>A chart that passed every check.</summary>
    private sealed record Fetched(string Version, string Digest, byte[] Archive);

    /// <summary>The requests for one chart's dependencies; an index is read once, and a dead host is tried once.</summary>
    private sealed class Run(AnalysisRepository repository, HelmHttp http)
    {
        private readonly Dictionary<string, byte[]> _indexes = new(StringComparer.Ordinal);

        /// <summary>One chart may be declared several times, under aliases.</summary>
        private readonly Dictionary<(string, string, string, string?), Fetched> _fetched = [];
        private readonly Dictionary<string, PackageSourceException> _dead = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Contacted => http.Contacted;

        public List<string> Notes { get; } = [];

        public async Task<Fetched> FetchAsync(HelmWanted wanted, CancellationToken token)
        {
            var key = (wanted.Source.Key, wanted.Name, wanted.Range, wanted.Locked);
            if (_fetched.TryGetValue(key, out var fetched))
            {
                return fetched;
            }

            if (_dead.TryGetValue(wanted.Source.Host!, out var known))
            {
                throw known;
            }

            var (version, archive) = wanted.Source.Registry
                ? await FromRegistryAsync(wanted, token).ConfigureAwait(false)
                : await FromIndexAsync(wanted, token).ConfigureAwait(false);
            return _fetched[key] = await Task.Run(() => Inspect(wanted, version, archive, token), token)
                .ConfigureAwait(false);
        }

        private async Task<(string Version, byte[] Archive)> FromRegistryAsync(
            HelmWanted wanted,
            CancellationToken token
        )
        {
            var url = wanted.Source.Url!;
            var registry = new HelmRegistry(
                http,
                url,
                url,
                $"{url.AbsolutePath.Trim('/')}/{wanted.Name}".TrimStart('/')
            );
            return await OnceDeadAsync(
                    wanted.Source.Host!,
                    async () =>
                    {
                        var version =
                            wanted.Locked
                            ?? Newest(wanted, await registry.VersionsAsync(token).ConfigureAwait(false), one => one);
                        return (
                            version,
                            await registry.ChartAsync(version, token).ConfigureAwait(false) ?? throw Absent(wanted)
                        );
                    }
                )
                .ConfigureAwait(false);
        }

        private async Task<(string Version, byte[] Archive)> FromIndexAsync(HelmWanted wanted, CancellationToken token)
        {
            var root = new Uri($"{wanted.Source.Url!.AbsoluteUri.TrimEnd('/')}/");
            var index = await IndexAsync(wanted.Source, root, token).ConfigureAwait(false);
            var entries = await Task.Run(() => HelmIndex.Versions(index, wanted.Name, token), token)
                .ConfigureAwait(false);
            var entry = Newest(wanted, entries, one => one.Version);
            var digest = "";
            if (entry.Digest.Length > 0)
            {
                digest = Sha256Text().Match(entry.Digest) is { Success: true } match
                    ? Convert.ToHexStringLower(Convert.FromHexString(match.Groups[1].ValueSpan))
                    : throw new PackageSourceException(
                        "digest",
                        "the repository's index gives a digest that is not SHA-256, so the chart cannot be checked",
                        "ask whoever runs the repository to correct its index.yaml"
                    );
            }

            var archive = await ArchiveAsync(wanted, root, entry, token).ConfigureAwait(false);
            if (digest.Length > 0)
            {
                Verify(archive, digest, "the repository's index");
            }
            else
            {
                Notes.Add($"{wanted.Name} {entry.Version}: the repository gives no digest to check the chart with");
            }

            return (entry.Version, archive);
        }

        private async Task<byte[]> IndexAsync(HelmSource source, Uri root, CancellationToken token)
        {
            if (_indexes.TryGetValue(source.Key, out var known))
            {
                return known;
            }

            var answer = await OnceDeadAsync(
                    source.Host!,
                    () =>
                        http.GetAsync(
                            new(root, new Uri(root, "index.yaml"), "the repository's index.yaml", MostIndexBytes),
                            token
                        )
                )
                .ConfigureAwait(false);
            if (answer.Refused)
            {
                throw Login(answer);
            }

            return _indexes[source.Key] = answer.Found
                ? answer.Body
                : throw new PackageSourceException(
                    "invalid",
                    $"{source.Shown} has no index.yaml",
                    $"check the repository's URL in {source.By}; an OCI registry starts with oci://"
                );
        }

        /// <summary>
        /// The archive an index names: relative to the repository, at another host, or in a registry. The index may be
        /// hostile, so its URL passes the checks of <see cref="HelmHttp"/>, as redirects do.
        /// </summary>
        private async Task<byte[]> ArchiveAsync(
            HelmWanted wanted,
            Uri root,
            HelmIndexEntry entry,
            CancellationToken token
        )
        {
            if (entry.Location.StartsWith("oci://", StringComparison.OrdinalIgnoreCase))
            {
                return await FromReferenceAsync(wanted, root, entry, token).ConfigureAwait(false);
            }

            if (entry.Location.Length is 0 || !Uri.TryCreate(root, entry.Location, out var url))
            {
                throw new PackageSourceException(
                    "invalid",
                    "the repository's index gives no usable URL for the packed chart",
                    "ask whoever runs the repository to correct its index.yaml"
                );
            }

            var answer = await http.GetAsync(new(root, url, "the packed chart", HelmChartCache.MostArchiveBytes), token)
                .ConfigureAwait(false);
            if (answer.Refused)
            {
                throw Login(answer);
            }

            return answer.Found
                ? answer.Body
                : throw new PackageSourceException(
                    "version",
                    $"the repository lists {wanted.Name} {entry.Version}, but {HelmSource.HostOf(answer.Url)} does not "
                        + "have the packed chart",
                    "ask whoever runs the repository"
                );
        }

        /// <summary>An index may name a chart in a registry: oci://host/path/chart:version.</summary>
        private async Task<byte[]> FromReferenceAsync(
            HelmWanted wanted,
            Uri root,
            HelmIndexEntry entry,
            CancellationToken token
        )
        {
            var colon = entry.Location.AsSpan().LastIndexOf(':');
            var tagged = colon > entry.Location.AsSpan().LastIndexOf('/');
            var source = HelmSource.Parse(tagged ? entry.Location[..colon] : entry.Location);
            if (source.Url is not { } url || !tagged)
            {
                throw new PackageSourceException(
                    "invalid",
                    "the repository's index names a registry in a way that is not followed",
                    "ask whoever runs the repository to correct its index.yaml"
                );
            }

            var registry = new HelmRegistry(http, root, url, url.AbsolutePath.Trim('/'));
            return await registry.ChartAsync(entry.Location[(colon + 1)..], token).ConfigureAwait(false)
                ?? throw Absent(wanted);
        }

        /// <summary>A host that cannot be reached is not tried again for the next chart: that would only cost its timeout.</summary>
        private async Task<T> OnceDeadAsync<T>(string host, Func<Task<T>> ask)
        {
            try
            {
                return await ask().ConfigureAwait(false);
            }
            catch (PackageSourceException error) when (error.Kind is "tls" or "unreachable")
            {
                _dead[host] = error;
                throw;
            }
        }

        /// <summary>The locked version, else the newest in the range.</summary>
        private static T Newest<T>(HelmWanted wanted, IReadOnlyList<T> offered, Func<T, string> version)
            where T : class
        {
            if (offered.Count is 0)
            {
                throw new PackageSourceException(
                    "version",
                    $"{wanted.Source.Shown} has no chart {wanted.Name}",
                    $"check its name and repository in {wanted.Source.By}"
                );
            }

            var locked = wanted.Locked is null ? null : HelmVersionRange.ReadVersion(wanted.Locked);
            return offered
                    .Select(item => (Item: item, Version: HelmVersionRange.ReadVersion(version(item))))
                    .Where(one =>
                        one.Version is not null
                        && (
                            locked is null
                                ? HelmVersionRange.Fits(wanted.Range, version(one.Item))
                                : one.Version == locked
                        )
                    )
                    .OrderByDescending(one => one.Version)
                    .Select(one => one.Item)
                    .FirstOrDefault()
                ?? throw Absent(wanted);
        }

        private static PackageSourceException Absent(HelmWanted wanted)
        {
            var by = wanted.Source.By;
            if (wanted.Locked is not { } locked)
            {
                return new(
                    "version",
                    $"{wanted.Source.Shown} has no version of {wanted.Name} in the range {wanted.Range}",
                    $"check the range in {by}"
                );
            }

            return new(
                "version",
                $"{wanted.Source.Shown} does not have {wanted.Name} {locked}, which {wanted.LockedBy} names",
                by is HelmSource.ChartFile
                    ? "run helm dependency update to lock a version that is there"
                    : $"name a version that is there in {by}"
            );
        }

        /// <summary>
        /// Unpacks the chart in memory, as a render does, within its limits: what cannot be rendered later, leaves
        /// its folder or is another chart than asked for never reaches the cache.
        /// </summary>
        private Fetched Inspect(HelmWanted wanted, string version, byte[] archive, CancellationToken token)
        {
            HelmChart chart;
            try
            {
                chart = new HelmChartReader(repository, new(new(), token)).Unpack(archive);
            }
            catch (HelmException error)
            {
                throw new PackageSourceException(
                    error.Kind is HelmFailureKinds.Limit ? "size" : "archive",
                    error.Message,
                    "ask whoever runs the repository; harness did not keep it"
                );
            }

            // its version names the file in the cache
            if (
                chart.Name != wanted.Name
                || !VersionText().IsMatch(chart.Version)
                || HelmVersionRange.ReadVersion(chart.Version) != HelmVersionRange.ReadVersion(version)
            )
            {
                throw new PackageSourceException(
                    "archive",
                    $"the packed chart is not {wanted.Name} {version}: its Chart.yaml gives another name or version",
                    "ask whoever runs the repository"
                );
            }

            return new(chart.Version, HelmChartCache.DigestOf(archive), archive);
        }
    }
}

/// <summary>A download would ask hosts that the request does not name.</summary>
public sealed class HelmHostsException : Exception
{
    public HelmHostsException() { }

    public HelmHostsException(string message)
        : base(message) { }

    public HelmHostsException(string message, Exception innerException)
        : base(message, innerException) { }

    public HelmHostsException(IReadOnlyList<string> hosts)
        : this("the download would ask " + string.Join(", ", hosts) + ", which the request does not name in hosts") { }
}
