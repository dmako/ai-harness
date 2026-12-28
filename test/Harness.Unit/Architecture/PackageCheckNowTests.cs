using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// Check now of Architecture › Packages (TASK-0327) over a repository with NuGet, npm and pub packages: the sources are
/// asked again whatever the age of the cached answers, the time given is that of the oldest answer used, and what
/// fails leaves the cached answers in use. Every request goes to a fake handler, the time is the test's.
/// </summary>
public sealed class PackageCheckNowTests : IDisposable
{
    private const string Feed = "https://feed.test/v3/index.json";
    private const string FeedVersions = "https://feed.test/flat/acme.json/index.json";
    private const string FeedIndex = "https://feed.test/vulnerabilities/index.json";
    private const string BasePage = "https://feed.test/vulnerabilities/base.json";
    private const string UpdatePage = "https://feed.test/vulnerabilities/update.json";
    private const string Registry = "https://npm.test/left-pad";
    private const string Bulk = "https://npm.test/-/npm/v1/security/advisories/bulk";
    private const string Pub = PubRegistry.Location + "api/packages/kit";
    private const string PubAdvisories = Pub + "/advisories";

    private const string NuGetKey = "acme.json@1.0.0";
    private const string NpmKey = "npm:left-pad@1.0.0";
    private const string PubKey = "pub:kit@1.0.0";

    private static readonly DateTimeOffset Start = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateTempSubdirectory("harness-check-").FullName;
    private readonly FakeSources _sources = new();
    private readonly HttpClient _http;
    private DateTimeOffset _now = Start;

    public PackageCheckNowTests()
    {
        _http = new(_sources, false);
        File.WriteAllText(
            Path.Combine(_root, "nuget.config"),
            $"""
            <configuration><packageSources><clear /><add key="feed" value="{Feed}" /></packageSources></configuration>
            """
        );
        foreach (var folder in new[] { "web", "tools" })
        {
            Directory.CreateDirectory(Path.Combine(_root, folder));
            File.WriteAllText(Path.Combine(_root, folder, "package.json"), "{}");
            File.WriteAllText(Path.Combine(_root, folder, ".npmrc"), "registry=https://npm.test/\n");
        }

        _sources.Answers[Feed] = """
            {"version":"3.0.0","resources":[
              {"@id":"https://feed.test/flat/","@type":"PackageBaseAddress/3.0.0"},
              {"@id":"https://feed.test/vulnerabilities/index.json","@type":"VulnerabilityInfo/6.7.0"}]}
            """;
        _sources.Answers[FeedIndex] = Index("1", "1");
        _sources.Answers[BasePage] = """
            {"acme.json":[{"url":"https://advisories.test/base","severity":2,"versions":"(, 1.1.0)"}]}
            """;
        _sources.Answers[UpdatePage] = "{}";
        Publish("1.1.0");
    }

    public void Dispose()
    {
        _http.Dispose();
        _sources.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Index(string baseUpdated, string updateUpdated) => $$"""
        [{"@name":"base","@id":"{{BasePage}}","@updated":"{{baseUpdated}}"},
         {"@name":"update","@id":"{{UpdatePage}}","@updated":"{{updateUpdated}}"}]
        """;

    /// <summary>Every source now has this newest version, with an advisory of the first one named after it.</summary>
    private void Publish(string version)
    {
        _sources.Answers[FeedVersions] = $$"""{"versions":["1.0.0","{{version}}"]}""";
        _sources.Answers[Registry] =
            $$$"""{"name":"left-pad","dist-tags":{"latest":"{{{version}}}"},"versions":{"1.0.0":{},"1.0.5":{},"{{{version}}}":{} } }""";
        _sources.Answers[Bulk] =
            $$$"""{"left-pad":[{"url":"https://advisories.test/npm-{{{version}}}","title":"t","severity":"high","vulnerable_versions":"<{{{version}}}"}]}""";
        _sources.Answers[Pub] =
            $$$"""{"name":"kit","advisoriesUpdated":"{{{version}}}","versions":[{"version":"1.0.0"},{"version":"{{{version}}}"}]}""";
        _sources.Answers[PubAdvisories] = $$$"""
            {"advisoriesUpdated":"{{{version}}}","advisories":[{"id":"pub-{{{version}}}","affected":[
              {"package":{"ecosystem":"Pub","name":"kit"},"versions":["1.0.0"]}],
              "database_specific":{"severity":"HIGH","pub_display_url":"https://advisories.test/pub-{{{version}}}"}}]}
            """;
    }

    private static PackageManifest Manifest(string path, string ecosystem, string name, string version) =>
        new(path, path, ecosystem, [new InventoryPackage(name, version, version)]);

    private static PackageInventory Inventory(params PackageManifest[] more) =>
        new([
            Manifest("app.csproj", "nuget", "Acme.Json", "1.0.0"),
            Manifest("web/package.json", "npm", "left-pad", "1.0.0"),
            Manifest("pubspec.yaml", "pub", "kit", "1.0.0"),
            .. more,
        ]);

    private Task<PackageLookup> LookupAsync(PackageLookupMode mode, PackageInventory? inventory = null) =>
        LimitedAsync(mode, inventory ?? Inventory(), Token);

    private Task<PackageLookup> LimitedAsync(
        PackageLookupMode mode,
        PackageInventory inventory,
        CancellationToken token
    ) =>
        InventoryLookup.LookupAsync(
            _root,
            inventory,
            null,
            Path.Combine(_root, "global", "config.toml"),
            "",
            mode,
            mode,
            mode,
            token,
            _http,
            clock: () => _now
        );

    private static (string Key, string? Latest)[] Latest(PackageLookup lookup) =>
        [.. lookup.Packages.Select(p => (p.Key, p.Value.Latest)).OrderBy(p => p.Key, StringComparer.Ordinal)];

    private static (string, string?)[] All(string latest) => [(NuGetKey, latest), (NpmKey, latest), (PubKey, latest)];

    /// <summary>The cache's files with their content: what a failed check must leave alone.</summary>
    private Dictionary<string, string> Cached(string ecosystem) =>
        Directory
            .EnumerateFiles(Path.Combine(_root, "global", "cache", ecosystem), "*", SearchOption.AllDirectories)
            .ToDictionary(file => file, file => File.GetLastWriteTimeUtc(file).Ticks + File.ReadAllText(file));

    [Fact]
    public async Task ACheckAsksEverySourceAgainAlthoughItsAnswersAreFresh()
    {
        Latest(await LookupAsync(PackageLookupMode.Network)).Should().Equal(All("1.1.0"));
        Publish("2.0.0");
        _now += TimeSpan.FromHours(1);

        // opening the page uses the answers of the last 24 h, and a sync only ever the cache
        _sources.Urls.Clear();
        foreach (var mode in new[] { PackageLookupMode.Network, PackageLookupMode.CacheOnly })
        {
            var kept = await LookupAsync(mode);
            Latest(kept).Should().Equal(All("1.1.0"));
            kept.Checked.Should().Be(Start);
        }
        _sources.Urls.Should().BeEmpty();

        var check = await LookupAsync(PackageLookupMode.Refresh);

        Latest(check).Should().Equal(All("2.0.0"));
        check.Checked.Should().Be(_now);
        check.Problems.Should().BeEmpty();
        check.Packages[NpmKey].Vulnerabilities.Single().Link.Should().Be("https://advisories.test/npm-2.0.0");
        check.Packages[PubKey].Vulnerabilities.Single().Link.Should().Be("https://advisories.test/pub-2.0.0");
        _sources
            .Urls.Should()
            .BeEquivalentTo(
                [Feed, FeedVersions, FeedIndex, Registry, Bulk, Pub, PubAdvisories],
                "everything the marks rest on is asked, but no vulnerability page that has not changed"
            );

        // the shared cache has it: the next page load asks nothing and says the same
        _sources.Urls.Clear();
        var after = await LookupAsync(PackageLookupMode.Network);
        Latest(after).Should().Equal(All("2.0.0"));
        after.Checked.Should().Be(_now);
        _sources.Urls.Should().BeEmpty();
    }

    [Fact]
    public async Task ACheckDownloadsOnlyTheVulnerabilityPagesThatChanged()
    {
        await LookupAsync(PackageLookupMode.Network);
        _now += TimeSpan.FromHours(1);
        _sources.Urls.Clear();
        _sources.Answers[FeedIndex] = Index("1", "2");
        _sources.Answers[UpdatePage] = """
            {"acme.json":[{"url":"https://advisories.test/update","severity":3,"versions":"(, 1.1.0)"}]}
            """;

        var check = await LookupAsync(PackageLookupMode.Refresh);

        check.Packages[NuGetKey].Vulnerabilities.Should().HaveCount(2);
        _sources.Urls.Should().Contain(UpdatePage).And.NotContain(BasePage);
    }

    [Theory]
    [InlineData("nuget", NuGetKey, Feed)]
    [InlineData("nuget", NuGetKey, FeedVersions)]
    [InlineData("nuget", NuGetKey, FeedIndex)]
    [InlineData("npm", NpmKey, Registry)]
    [InlineData("pub", PubKey, Pub)]
    [InlineData("pub", PubKey, PubAdvisories)]
    public async Task ASourceThatFailsKeepsItsMarksAndTheirTimeWhileTheOthersAreChecked(
        string ecosystem,
        string key,
        string failing
    )
    {
        await LookupAsync(PackageLookupMode.Network);
        Publish("2.0.0");
        _now += TimeSpan.FromDays(2);
        _sources.Failing.Add(failing);

        var check = await LookupAsync(PackageLookupMode.Refresh);

        Latest(check)
            .Should()
            .Equal(All("2.0.0").Select(p => p.Item1 == key ? (key, "1.1.0") : p), $"only {ecosystem} failed");
        check.Packages[key].Vulnerabilities.Should().ContainSingle("the advisories known before still count");
        check.Checked.Should().Be(Start, "the oldest answer shown is the one kept");
        check.Problems.Should().ContainSingle().Which.Kind.Should().Be("unreachable");
    }

    [Fact]
    public async Task AdvisoriesThatCannotBeReadStayBesideTheNewVersions()
    {
        await LookupAsync(PackageLookupMode.Network);
        Publish("2.0.0");
        _now += TimeSpan.FromHours(3);
        _sources.Failing.Add(Bulk);

        var check = await LookupAsync(PackageLookupMode.Refresh);

        check.Packages[NpmKey].Latest.Should().Be("2.0.0");
        check.Packages[NpmKey].Vulnerabilities.Single().Link.Should().Be("https://advisories.test/npm-1.1.0");
        check.Checked.Should().Be(Start);
        check.Problems.Should().ContainSingle();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AVulnerabilityPageThatCannotBeReadReplacesNothing(bool unreachable)
    {
        await LookupAsync(PackageLookupMode.Network);
        var before = Cached("nuget").Where(file => file.Key.Contains("vulnerabilities", StringComparison.Ordinal));
        _now += TimeSpan.FromHours(1);
        _sources.Answers[FeedIndex] = Index("2", "2");
        _sources.Answers[BasePage] = "{}";
        if (unreachable)
        {
            _sources.Failing.Add(UpdatePage);
        }
        else
        {
            _sources.Answers[UpdatePage] = "<html>Sign in to this network</html>";
        }

        var check = await LookupAsync(PackageLookupMode.Refresh);

        check.Packages[NuGetKey].Vulnerabilities.Should().ContainSingle();
        check.Problems.Should().ContainSingle();
        check.Checked.Should().Be(Start);
        Cached("nuget")
            .Where(file => file.Key.Contains("vulnerabilities", StringComparison.Ordinal))
            .Should()
            .BeEquivalentTo(before);
    }

    [Fact]
    public async Task ACheckThatEveryoneFailsLeavesTheCacheAsItWas()
    {
        var before = await LookupAsync(PackageLookupMode.Network);
        var files = new[] { "nuget", "npm", "pub" }.SelectMany(Cached).ToArray();
        Publish("2.0.0");
        _now += TimeSpan.FromHours(5);
        _sources.FailAll = true;

        var check = await LookupAsync(PackageLookupMode.Refresh);

        check.Packages.Should().BeEquivalentTo(before.Packages);
        check.Checked.Should().Be(Start);
        check.Problems.Should().HaveCount(3);
        new[] { "nuget", "npm", "pub" }.SelectMany(Cached).Should().BeEquivalentTo(files);
    }

    [Fact]
    public async Task WithoutAnAnswerThereIsNoTimeOfACheck()
    {
        _sources.FailAll = true;
        (await LookupAsync(PackageLookupMode.Network)).Checked.Should().BeNull();
        (await LookupAsync(PackageLookupMode.Refresh)).Checked.Should().BeNull();
        (await LookupAsync(PackageLookupMode.CacheOnly)).Checked.Should().BeNull();

        // a source whose index is there but whose packages cannot be read has not been checked either
        _sources.FailAll = false;
        _sources.Failing.UnionWith([FeedVersions, Registry, Bulk, Pub]);
        _sources.Answers[BasePage] = "{}";
        var lookup = await LookupAsync(PackageLookupMode.Network);
        lookup.Checked.Should().BeNull();
        lookup.Problems.Should().HaveCount(3);
    }

    /// <summary>The time limit passes while a source holds its answer: nothing is given or changed.</summary>
    [Fact]
    public async Task ACheckThatRunsOutOfTimeGivesNothingAndLeavesTheCache()
    {
        await LookupAsync(PackageLookupMode.Network);
        var files = new[] { "nuget", "npm", "pub" }.SelectMany(Cached).ToArray();
        _now += TimeSpan.FromHours(1);
        _sources.Hold = new TaskCompletionSource();

        // the answer never comes, so how short the limit is changes nothing
        var check = await InventoryLookup.WithinAsync(
            TimeSpan.FromMilliseconds(1),
            limited => LimitedAsync(PackageLookupMode.Refresh, Inventory(), limited),
            Token
        );

        check.Should().BeNull();
        new[] { "nuget", "npm", "pub" }.SelectMany(Cached).Should().BeEquivalentTo(files);
        var kept = await LookupAsync(PackageLookupMode.CacheOnly);
        Latest(kept).Should().Equal(All("1.1.0"));
        kept.Checked.Should().Be(Start);
    }

    /// <summary>
    /// Two package folders use different versions of one package: a check asks the registry once for both, and the
    /// answer for one folder does not replace the other's, so each keeps its advisories when a later check fails.
    /// </summary>
    [Fact]
    public async Task PackageFoldersWithDifferentVersionsKeepEachOthersAdvisories()
    {
        var inventory = Inventory(Manifest("tools/package.json", "npm", "left-pad", "1.0.5"));
        string[] keys = [NpmKey, "npm:left-pad@1.0.5"];
        await LookupAsync(PackageLookupMode.Network, inventory);

        _sources.Urls.Clear();
        await LookupAsync(PackageLookupMode.Network, inventory);
        _sources.Urls.Should().BeEmpty("the cached advisories cover both versions");

        _now += TimeSpan.FromHours(1);
        var check = await LookupAsync(PackageLookupMode.Refresh, inventory);
        keys.Should().OnlyContain(key => check.Packages[key].Vulnerabilities.Count == 1);
        _sources.Urls.Where(url => url is Registry or Bulk).Should().BeEquivalentTo(Registry, Bulk);

        _now += TimeSpan.FromHours(1);
        _sources.FailAll = true;
        check = await LookupAsync(PackageLookupMode.Refresh, inventory);
        keys.Should().OnlyContain(key => check.Packages[key].Vulnerabilities.Count == 1);
        check.Checked.Should().Be(Start.AddHours(1));
    }

    /// <summary>A check joins a request on its way and takes that answer, not the cached one.</summary>
    [Fact]
    public async Task ACheckJoinsTheRequestsInFlight()
    {
        await LookupAsync(PackageLookupMode.Network);
        Publish("2.0.0");
        _now += TimeSpan.FromHours(1);
        _sources.Urls.Clear();
        var hold = _sources.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = LookupAsync(PackageLookupMode.Refresh);
        var second = LookupAsync(PackageLookupMode.Refresh);
        _sources.Urls.Should().Equal(Feed);
        _sources.Hold = null;
        hold.SetResult();

        foreach (var check in new[] { await first, await second })
        {
            Latest(check).Should().Equal(All("2.0.0"));
            check.Checked.Should().Be(_now);
        }
    }

    /// <summary>The sources' answers by URL (404 otherwise); records every request.</summary>
    private sealed class FakeSources : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Failing { get; } = new(StringComparer.Ordinal);
        public bool FailAll { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public List<string> Urls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Urls)
            {
                Urls.Add(url);
            }

            if (Hold is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            if (FailAll || Failing.Contains(url))
            {
                throw new HttpRequestException("No such host is known.");
            }

            return Answers.TryGetValue(url, out var body)
                ? new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new(HttpStatusCode.NotFound) { Content = new StringContent("") };
        }
    }
}
