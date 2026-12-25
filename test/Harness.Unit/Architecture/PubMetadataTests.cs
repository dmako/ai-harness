using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// pub.dev's versions, retractions, discontinued packages and advisories (TASK-0314): what is asked, what is kept in
/// the cache, and what the built-in pub provider answers from them. Every request goes to a fake handler.
/// </summary>
public sealed class PubMetadataTests : IDisposable
{
    private const string Api = PubRegistry.Location + "api/packages/";

    private readonly string _root = Directory.CreateTempSubdirectory("harness-pub-").FullName;
    private readonly FakePubDev _pub = new();
    private readonly HttpClient _http;
    private DateTimeOffset _now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public PubMetadataTests()
    {
        _http = new(_pub, false);
        _pub.Answers[Api + "kit"] = """
            {"name":"kit","advisoriesUpdated":"2026-11-01T00:00:00Z","latest":{"version":"2.1.0"},"versions":[
              {"version":"1.0.0","published":"2025-01-01T00:00:00Z","pubspec":{"name":"kit","description":"Old kit"}},
              {"version":"1.1.0","retracted":true,"published":"2025-02-01T00:00:00Z","pubspec":{"name":"kit"}},
              {"version":"1.2.0","retracted":true,"pubspec":{"name":"kit"}},
              {"version":"2.0.0","pubspec":{"name":"kit"}},
              {"version":"2.1.0","published":"2026-10-05T00:00:00Z","pubspec":{"name":"kit","description":"A kit",
                "repository":"https://code.example.test/kit","environment":{"sdk":"^3.5.0"},
                "dependencies":{"meta":"^1.0.0","flutter":{"sdk":"flutter"},"other":{"hosted":"x","version":">=1.0.0 <2.0.0"}}}},
              {"version":"2.2.0","retracted":true,"pubspec":{"name":"kit"}},
              {"version":"3.0.0-dev.1","pubspec":{"name":"kit"}}]}
            """;
        _pub.Answers[Api + "kit/advisories"] = """
            {"advisoriesUpdated":"2026-11-01T00:00:00Z","advisories":[
              {"id":"GHSA-1","affected":[{"package":{"ecosystem":"Pub","name":"kit"},
                "ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"},{"fixed":"1.2.0"}]}],"versions":["1.0.0","1.1.0"]}],
               "database_specific":{"severity":"HIGH","pub_display_url":"https://github.com/advisories/GHSA-1"}},
              {"id":"GHSA-2","withdrawn":"2026-01-01T00:00:00Z","affected":[{"package":{"ecosystem":"Pub","name":"kit"},
                "ranges":[{"type":"ECOSYSTEM","events":[{"introduced":"0"}]}]}]}]}
            """;
        _pub.Answers[Api + "gone"] = """
            {"name":"gone","isDiscontinued":true,"replacedBy":"kit","versions":[{"version":"1.0.0"}]}
            """;
        _pub.Answers[Api + "ended"] = """
            {"name":"ended","isDiscontinued":true,"versions":[{"version":"1.0.0"}]}
            """;
    }

    public void Dispose()
    {
        _http.Dispose();
        _pub.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Global => Path.Combine(_root, "global", "config.toml");

    private Task<PackageLookup> Lookup(PackageLookupMode mode, params (string, string)[] packages) =>
        new PubMetadata(PubMetadata.CacheFor(Global), _http, () => _now).LookupAsync(packages, mode, Token);

    [Fact]
    public async Task NewerVersionsRetractionsDiscontinuedPackagesAndAdvisoriesAreFound()
    {
        var lookup = await Lookup(
            PackageLookupMode.Network,
            ("kit", "1.0.0"),
            ("kit", "1.1.0"),
            ("kit", "2.1.0"),
            ("gone", "1.0.0"),
            ("ended", "1.0.0"),
            ("absent", "1.0.0")
        );

        lookup.Problems.Should().BeEmpty();
        lookup
            .Packages.Select(p => (p.Key, p.Value.Latest, p.Value.Retracted, p.Value.Deprecation))
            .Should()
            .Equal(
                ("pub:kit@1.0.0", "2.1.0", false, null),
                ("pub:kit@1.1.0", "2.1.0", true, null),
                ("pub:kit@2.1.0", null, false, null),
                ("pub:gone@1.0.0", null, false, "discontinued, replaced by kit"),
                ("pub:ended@1.0.0", null, false, "discontinued, no replacement named")
            );
        // the version that fixes it, 1.2.0, is retracted: the next one is named
        lookup
            .Packages["pub:kit@1.0.0"]
            .Vulnerabilities.Should()
            .Equal(new PackageVulnerability("high", "https://github.com/advisories/GHSA-1", "<1.2.0", "2.0.0"));
        lookup.Packages["pub:kit@2.1.0"].Vulnerabilities.Should().BeEmpty("the other advisory is withdrawn");

        // advisories are asked for only where the listing announces them; nothing but names is sent
        _pub.Urls.Should()
            .BeEquivalentTo(Api + "kit", Api + "kit/advisories", Api + "gone", Api + "ended", Api + "absent");
        _pub.Requests.Should()
            .OnlyContain(request =>
                request.Method == HttpMethod.Get
                && request.Headers.Authorization == null
                && !request.Headers.Contains("Cookie")
                && request.Headers.Accept.ToString() == "application/vnd.pub.v2+json"
            );
    }

    [Fact]
    public async Task AnswersAreKeptADayAndForACacheOnlyLookupAWeek()
    {
        (string, string)[] packages = [("kit", "1.0.0"), ("absent", "1.0.0")];
        (await Lookup(PackageLookupMode.CacheOnly, packages)).Packages.Should().BeEmpty();
        _pub.Requests.Should().BeEmpty();

        var first = await Lookup(PackageLookupMode.Network, packages);
        _pub.Requests.Clear();
        _now += TimeSpan.FromHours(23);
        var again = await Lookup(PackageLookupMode.Network, packages);
        again.Packages.Should().BeEquivalentTo(first.Packages);
        _pub.Requests.Should().BeEmpty("a missing package is remembered too");

        _now += TimeSpan.FromDays(5);
        (await Lookup(PackageLookupMode.CacheOnly, packages)).Packages.Should().BeEquivalentTo(first.Packages);
        _pub.Requests.Should().BeEmpty();

        // read again, the advisories stay while the listing gives the same time of their last change
        (await Lookup(PackageLookupMode.Network, packages))
            .Packages.Should()
            .BeEquivalentTo(first.Packages);
        _pub.Urls.Should().BeEquivalentTo(Api + "kit", Api + "absent");

        _now += TimeSpan.FromDays(8);
        (await Lookup(PackageLookupMode.CacheOnly, packages)).Packages.Should().BeEmpty();
    }

    [Fact]
    public async Task ADamagedCacheFileIsReadAgain()
    {
        await Lookup(PackageLookupMode.Network, ("kit", "1.0.0"));
        PubMetadata.CacheFor(Global).SaveDocument(PubRegistry.Location, "packages", "kit", "{\"versions\":", _now);

        (await Lookup(PackageLookupMode.CacheOnly, ("kit", "1.0.0"))).Packages.Should().BeEmpty();
        (await Lookup(PackageLookupMode.Network, ("kit", "1.0.0"))).Packages.Should().HaveCount(1);
    }

    [Fact]
    public async Task AnUnreachableServerIsOneProblemAndTheCacheAnswersTheRest()
    {
        await Lookup(PackageLookupMode.Network, ("kit", "1.0.0"));
        _now += TimeSpan.FromDays(2);
        _pub.Fails = true;
        _pub.Requests.Clear();
        (string, string)[] packages =
        [
            .. Enumerable.Range(0, 30).Select(at => ("package_" + at, "1.0.0")),
            ("kit", "1.0.0"),
        ];

        var lookup = await Lookup(PackageLookupMode.Network, packages);

        lookup.Packages.Keys.Should().Equal("pub:kit@1.0.0");
        var problem = lookup.Problems.Should().ContainSingle().Subject;
        (problem.Label, problem.Fix.Length > 0).Should().Be(("https://pub.dev/ (pub)", true));
        problem.Explanation.Should().NotContain(".npmrc");
        _pub.Requests.Count.Should().BeLessThanOrEqualTo(6, "the packages already being read, then none");
    }

    [Fact]
    public async Task ARedirectIsFollowedOnPubDevAlone()
    {
        _pub.Redirects[Api + "moved"] = "/api/packages/gone";
        _pub.Redirects[Api + "leaving"] = "https://elsewhere.test/api/packages/leaving";
        _pub.Redirects[Api + "looping"] = "/api/packages/looping";

        var lookup = await Lookup(PackageLookupMode.Network, ("moved", "1.0.0"));
        lookup.Packages.Should().ContainKey("pub:moved@1.0.0");

        (await Lookup(PackageLookupMode.Network, ("leaving", "1.0.0")))
            .Problems.Should()
            .ContainSingle()
            .Which.Explanation.Should()
            .Contain("redirects to elsewhere.test, which is not followed");
        (await Lookup(PackageLookupMode.Network, ("looping", "1.0.0"))).Problems.Should().ContainSingle();
        _pub.Urls.Should().OnlyContain(url => url.StartsWith(PubRegistry.Location, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAnswerLargerThanTheLimitIsNotRead()
    {
        _pub.Large = Api + "huge";

        var lookup = await Lookup(PackageLookupMode.Network, ("huge", "1.0.0"), ("kit", "1.0.0"));

        lookup.Problems.Should().ContainSingle().Which.Explanation.Should().Contain("larger than 32 MiB");
        lookup.Packages.Should().ContainKey("pub:kit@1.0.0", "one bad answer says nothing of another package");
    }

    [Fact]
    public async Task ANameThatIsNoPubPackageNameIsNeverAsked()
    {
        await Lookup(PackageLookupMode.Network, ("../secrets", "1.0.0"), ("a/b", "1.0.0"), ("Acme.Json", "1.0.0"));
        var info = await Provider().ExecuteAsync(new(Capabilities.PackageInfo, Package: "@acme/kit"), Token);

        info.Error!.Message.Should().Contain("no pub package name");
        _pub.Requests.Should().BeEmpty();
    }

    private PubPackageProvider Provider(bool offline = false, bool enabled = true) =>
        new(PackageTools.PubProviderName, _root, new(Global, enabled, offline, _http));

    private Task<ProviderResult> Info(string package, string version = "", bool offline = false) =>
        Provider(offline).ExecuteAsync(new(Capabilities.PackageInfo, Package: package, Version: version), Token);

    [Fact]
    public async Task InfoDescribesTheNewestStableVersionOneAskedForOrTheNewestAConstraintAllows()
    {
        (await Info("kit"))
            .Text.Should()
            .StartWith("kit 2.1.0 (https://pub.dev/)\n")
            .And.Contain("Version: the newest stable")
            .And.Contain("Description: A kit")
            .And.Contain("Repository: https://code.example.test/kit")
            .And.Contain("Published: 2026-10-05")
            .And.Contain("Dart SDK: ^3.5.0")
            .And.Contain("Dependencies: flutter (flutter SDK), meta ^1.0.0, other >=1.0.0 <2.0.0")
            .And.Contain("Retracted versions: 1.1.0, 1.2.0, 2.2.0")
            .And.NotContain("Retracted: ");

        (await Info("kit", "1.1.0"))
            .Text.Should()
            .StartWith("kit 1.1.0 (https://pub.dev/; newer: 2.1.0)\n")
            .And.Contain("Retracted: this version was retracted by its publisher")
            .And.Contain("GHSA-1");
        (await Info("kit", "^1.0.0")).Text.Should().StartWith("kit 1.0.0 ", "1.1.0 and 1.2.0 are retracted");
        (await Info("gone")).Text.Should().Contain("Deprecated: discontinued, replaced by kit");
        (await Info("kit", "9.9.9")).Error!.Message.Should().Contain("kit has no version 9.9.9");
        (await Info("absent")).Error!.Message.Should().EndWith("absent not found in https://pub.dev/");
    }

    [Fact]
    public async Task OfflineAnswersFromTheCacheAloneAndLookupsTurnedOffAnswerNothing()
    {
        (await Info("kit", offline: true)).Error!.Message.Should().Contain("HARNESS_PUB_OFFLINE");
        _pub.Requests.Should().BeEmpty();
        var online = (await Info("kit")).Text;
        _pub.Requests.Clear();
        (await Info("kit", offline: true)).Text.Should().Be(online);
        _pub.Requests.Should().BeEmpty();

        var off = await Provider(enabled: false).ExecuteAsync(new(Capabilities.PackageInfo, Package: "kit"), Token);
        off.Error!.Message.Should().Contain("package lookups are off");
        (await Provider().HealthAsync(false, Token)).State.Should().Be("ready");
        (await Provider(enabled: false).HealthAsync(false, Token)).State.Should().Be("unavailable");
        await FluentActions
            .Awaiting(() => Provider().ExecuteAsync(new(Capabilities.PackageTypes, Package: "kit"), Token))
            .Should()
            .ThrowAsync<UnsupportedCapabilityException>();
    }

    [Fact]
    public async Task SearchGivesNamesOverSeveralPages()
    {
        const string Search = PubRegistry.Location + "api/search?q=a%20kit%26more";
        _pub.Answers[Search] = """
            {"packages":[{"package":"kit"},{"package":"kit_two"}],"next":"https://elsewhere.test/api/search?q=x&page=2"}
            """;
        _pub.Answers[Search + "&page=2"] = """{"packages":[{"package":"kit_two"},{"package":"kit_three"}]}""";
        Task<ProviderResult> Find(int limit) =>
            Provider().ExecuteAsync(new(Capabilities.PackageSearch, "a kit&more", Limit: limit), Token);

        var two = await Find(2);
        (two.Truncated, string.Join(' ', two.Items.Select(item => item.Name))).Should().Be((true, "kit kit_two"));
        var all = await Find(10);
        (all.Truncated, string.Join(' ', all.Items.Select(item => item.Name)))
            .Should()
            .Be((false, "kit kit_two kit_three"));
        _pub.Urls.Distinct().Should().BeEquivalentTo(Search, Search + "&page=2");
    }

    /// <summary>pub.dev's answers by URL (404 otherwise); records every request.</summary>
    private sealed class FakePubDev : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Redirects { get; } = new(StringComparer.Ordinal);
        public List<HttpRequestMessage> Requests { get; } = [];
        public bool Fails { get; set; }
        public string Large { get; set; } = "";
        public IEnumerable<string> Urls => Requests.Select(request => request.RequestUri!.AbsoluteUri);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            if (Fails)
            {
                throw new HttpRequestException("No such host is known.");
            }

            var url = request.RequestUri!.AbsoluteUri;
            var response = new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<Error/>") };
            if (Redirects.TryGetValue(url, out var target))
            {
                response.StatusCode = HttpStatusCode.Found;
                response.Headers.Location = new(target, UriKind.RelativeOrAbsolute);
            }
            else if (url == Large)
            {
                response.StatusCode = HttpStatusCode.OK;
                response.Content = new ByteArrayContent(new byte[PubRegistry.MostBytes + 1]);
            }
            else if (Answers.TryGetValue(url, out var body))
            {
                response.StatusCode = HttpStatusCode.OK;
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            return Task.FromResult(response);
        }
    }
}
