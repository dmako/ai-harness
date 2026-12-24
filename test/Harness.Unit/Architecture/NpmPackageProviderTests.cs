using System.Net;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// The built-in npm provider (TASK-0289): search and info for unscoped and scoped packages from the registry the
/// package's npm configuration names, info at a version, a dist-tag, a range or dist-tags.latest, its failures, the
/// cache alone with HARNESS_NPM_OFFLINE, and that no credential reaches an answer. Every request goes to a fake
/// handler; the folder is no git repository, so no manifest references a package.
/// </summary>
public sealed class NpmPackageProviderTests : IDisposable
{
    private const string Registry = "https://registry.test/";
    private const string Corp = "https://corp.test/npm/";
    private const string Secret = "corp-s3cr3t-token";

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "harness-npm-provider-" + Guid.NewGuid().ToString("N")
    );
    private readonly FakeRegistry _registry = new();
    private readonly HttpClient _http;

    public NpmPackageProviderTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(
            Path.Combine(_root, ".npmrc"),
            $"registry={Registry}\n@corp:registry={Corp}\n//corp.test/npm/:_authToken=${{CORP_TOKEN}}\n"
        );
        File.WriteAllText(Path.Combine(_root, "package.json"), "{}");
        _http = new(_registry, false);
    }

    public void Dispose()
    {
        _http.Dispose();
        _registry.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private NpmPackageProvider Provider(bool offline = false, bool enabled = true) =>
        new(
            PackageTools.NpmProviderName,
            _root,
            new(
                Path.Combine(_root, "global", "config.toml"),
                enabled,
                offline,
                _http,
                "",
                "",
                new Dictionary<string, string> { ["CORP_TOKEN"] = Secret }
            )
        );

    private static string Packument(
        string name,
        string latest,
        params (string Version, string? Deprecated)[] versions
    ) =>
        "{\"name\":\""
        + name
        + "\",\"dist-tags\":{\"latest\":\""
        + latest
        + "\",\"next\":\"2.0.0-rc.1\"},\"versions\":{"
        + string.Join(
            ",",
            versions.Select(version =>
                "\""
                + version.Version
                + "\":{\"name\":\""
                + name
                + "\",\"version\":\""
                + version.Version
                + "\""
                + (version.Deprecated is null ? "" : ",\"deprecated\":\"" + version.Deprecated + "\"")
                + "}"
            )
        )
        + "}}";

    private static string Manifest(string name, string version, string deprecated = "") =>
        "{\"name\":\""
        + name
        + "\",\"version\":\""
        + version
        + "\",\"description\":\"Pads a string\\non the left\",\"license\":{\"type\":\"WTFPL\"},"
        + (deprecated.Length > 0 ? "\"deprecated\":\"" + deprecated + "\"," : "")
        + "\"dependencies\":{\"b\":\"^2.0.0\",\"a\":\"~1.0.0\"}}";

    private static string Search(params (string Name, string Version, string Date)[] hits) =>
        "{\"objects\":["
        + string.Join(
            ",",
            hits.Select(hit =>
                "{\"package\":{\"name\":\""
                + hit.Name
                + "\",\"version\":\""
                + hit.Version
                + "\",\"description\":\"about "
                + hit.Name
                + "\",\"date\":\""
                + hit.Date
                + "\"}}"
            )
        )
        + "]}";

    private void LeftPad()
    {
        _registry.Answer(
            Registry + "left-pad",
            Packument(
                "left-pad",
                "1.3.0",
                ("1.0.0", "use String.prototype.padStart()"),
                ("1.1.0", null),
                ("1.3.0", null),
                ("2.0.0-rc.1", null)
            )
        );
        _registry.Answer(Registry + "left-pad/1.3.0", Manifest("left-pad", "1.3.0"));
        _registry.Answer(Registry + "left-pad/1.1.0", Manifest("left-pad", "1.1.0"));
        _registry.Answer(Registry + "left-pad/1.0.0", Manifest("left-pad", "1.0.0", "use String.prototype.padStart()"));
        _registry.Answer(Registry + "left-pad/2.0.0-rc.1", Manifest("left-pad", "2.0.0-rc.1"));
        _registry.Answer(
            Registry + "-/npm/v1/security/advisories/bulk",
            """{"left-pad":[{"severity":"high","url":"https://github.com/advisories/GHSA-1","title":"bad","vulnerable_versions":"<1.3.0"}]}"""
        );
        _registry.Answer(
            Registry + "-/v1/search?text=left-pad&size=5",
            Search(("left-pad", "1.3.0", "2026-11-02T10:00:00.000Z"))
        );
    }

    private Task<ProviderResult> Info(string package, string version = "", bool offline = false) =>
        Provider(offline).ExecuteAsync(new(Capabilities.PackageInfo, Package: package, Version: version), Token);

    [Fact]
    public async Task SearchAsksTheDefaultRegistryOrTheScopesOwnAndNoCredentialReachesTheAnswer()
    {
        _registry.Answer(
            Registry + "-/v1/search?text=pad&size=3",
            Search(("left-pad", "1.3.0", "2026-11-02T10:00:00Z"), ("right-pad", "2.0.0", ""), ("pad", "0.1.0", ""))
        );
        _registry.Answer(
            Corp + "-/v1/search?text=%40corp%2Fwidget&size=11",
            Search(("@corp/widget", "2.1.0", "2026-10-01T00:00:00Z"))
        );

        var plain = await Provider().ExecuteAsync(new(Capabilities.PackageSearch, "pad", Limit: 2), Token);
        var scoped = await Provider().ExecuteAsync(new(Capabilities.PackageSearch, "@corp/widget", Limit: 10), Token);

        plain.Error.Should().BeNull();
        plain
            .Items.Select(item => (item.Name, item.Label))
            .Should()
            .Equal(("left-pad", "1.3.0"), ("right-pad", "2.0.0"));
        plain.Items[0].Snippet.Should().Be("about left-pad (published 2026-11-02)");
        plain.Items[0].Path.Should().Be(Registry);
        plain.Truncated.Should().BeTrue();
        plain.Bytes.Should().BeGreaterThan(0, "the provider statistics count a built-in provider's answer size");
        scoped.Items.Should().ContainSingle().Which.Name.Should().Be("@corp/widget");
        scoped.Items[0].Path.Should().Be(Corp);
        _registry.AuthorizationOf(Corp + "-/v1/search?text=%40corp%2Fwidget&size=11").Should().Be("Bearer " + Secret);
        _registry.AuthorizationOf(Registry + "-/v1/search?text=pad&size=3").Should().BeEmpty();
        string.Join("\n", scoped.Items.Select(item => item.Snippet + item.Path + item.Label))
            .Should()
            .NotContain(Secret);
    }

    [Fact]
    public async Task InfoWithoutAVersionDescribesTheLatestWithEverythingTheRegistryKnows()
    {
        LeftPad();

        var result = await Info("left-pad");

        result.Error.Should().BeNull();
        result.Bytes.Should().Be(Encoding.UTF8.GetByteCount(result.Text));
        result
            .Text.Should()
            .StartWith($"left-pad 1.3.0 (registry: {Registry} (registry))\n")
            .And.Contain("Version: dist-tags.latest\n")
            .And.Contain("Description: Pads a string on the left\n")
            .And.Contain("License: WTFPL\n")
            .And.Contain("Published: 2026-11-02\n")
            .And.Contain("Vulnerabilities: none known\n")
            .And.Contain("Dependencies: a ~1.0.0, b ^2.0.0\n")
            .And.Contain("Dist-tags: latest 1.3.0, next 2.0.0-rc.1\n")
            .And.Contain("Versions (4): 1.0.0, 1.1.0, 1.3.0, 2.0.0-rc.1\n")
            .And.NotContain("newer");
    }

    [Fact]
    public async Task InfoAtAnOldVersionShowsItsDeprecationNewerVersionAndAdvisories()
    {
        LeftPad();

        var result = await Info("left-pad", "1.0.0");

        result
            .Text.Should()
            .StartWith($"left-pad 1.0.0 (registry: {Registry} (registry); newer: 1.3.0)\n")
            .And.Contain("Deprecated: use String.prototype.padStart()\n")
            .And.Contain(
                "Vulnerabilities:\n  - high https://github.com/advisories/GHSA-1 (affects <1.3.0; fixed in 1.3.0)\n"
            )
            .And.NotContain("Published", "only the latest version's date is known from the search");
        _registry.Requests.Should().NotContain(request => request.Url.Contains("search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InfoSaysWhatTheRegistryDoesNotOffer()
    {
        _registry.Answer(Registry + "bare", Packument("bare", "1.0.0", ("1.0.0", "old")));

        var result = await Info("bare");

        result
            .Text.Should()
            .Contain("Version: dist-tags.latest\nDeprecated: old\nVulnerabilities: unknown (")
            .And.Contain("\n(the registry offers no manifest for this version)\nDist-tags: ")
            .And.EndWith("Versions (1): 1.0.0\n");
    }

    [Theory]
    [InlineData("next", "2.0.0-rc.1", "Version: dist-tag next")]
    [InlineData("^1.0.0", "1.3.0", "Version: the newest matching ^1.0.0")]
    [InlineData("1.1.0", "1.1.0", "Dependencies:")]
    public async Task InfoTakesAVersionADistTagOrARange(string asked, string version, string line)
    {
        LeftPad();

        var result = await Info("left-pad", asked);

        result.Text.Should().StartWith("left-pad " + version + " ").And.Contain(line);
    }

    [Fact]
    public async Task AScopedPackageIsReadFromItsScopesRegistryWithItsCredential()
    {
        _registry.Answer(Corp + "@corp%2Fwidget", Packument("@corp/widget", "2.1.0", ("2.0.0", null), ("2.1.0", null)));
        _registry.Answer(Corp + "@corp%2Fwidget/2.1.0", Manifest("@corp/widget", "2.1.0"));
        _registry.Answer(Corp + "-/npm/v1/security/advisories/bulk", "{}");

        var result = await Info("@corp/widget");

        result
            .Text.Should()
            .StartWith($"@corp/widget 2.1.0 (registry: {Corp} (@corp:registry))\n")
            .And.NotContain(Secret);
        _registry.AuthorizationOf(Corp + "@corp%2Fwidget").Should().Be("Bearer " + Secret);
        _registry.Requests.Should().NotContain(request => request.Url.StartsWith(Registry, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMissingPackageOrVersionAndAnUnreachableRegistryAreErrorsNamingTheRegistry()
    {
        LeftPad();
        _registry.Fail(Registry + "broken");

        var missing = await Info("absent");
        var version = await Info("left-pad", "9.9.9");
        var unreachable = await Info("broken");

        missing.Error!.Message.Should().Contain($"absent not found in {Registry} (registry)");
        version
            .Error!.Message.Should()
            .Contain("left-pad has no version 9.9.9")
            .And.Contain("newest: 1.0.0, 1.1.0, 1.3.0");
        unreachable.Error!.Message.Should().Contain("unreachable, ");
        missing.Provider.Should().Be("npm");
    }

    [Fact]
    public async Task OfflineAnswersFromTheCacheAloneAndSaysSoWhenItHasNothing()
    {
        LeftPad();

        var empty = await Info("left-pad", offline: true);
        _registry.Requests.Should().BeEmpty();
        empty.Error!.Message.Should().Contain("not in the cache").And.Contain("HARNESS_NPM_OFFLINE");
        var search = await Provider(offline: true).ExecuteAsync(new(Capabilities.PackageSearch, "pad"), Token);
        search.Error!.Message.Should().Contain("HARNESS_NPM_OFFLINE");

        (await Info("left-pad")).Error.Should().BeNull();
        var asked = _registry.Requests.Count;
        var cached = await Info("left-pad", offline: true);
        cached.Text.Should().StartWith("left-pad 1.3.0 ");
        _registry.Requests.Should().HaveCount(asked);
    }

    [Fact]
    public async Task ItOffersSearchAndInfoOnlyAndPackageLookupsOffTurnItOff()
    {
        Provider()
            .Capabilities()
            .Select(capability => capability.Capability)
            .Should()
            .Equal(Capabilities.PackageSearch, Capabilities.PackageInfo);
        await FluentActions
            .Awaiting(() => Provider().ExecuteAsync(new(Capabilities.PackageTypes, Package: "left-pad"), Token))
            .Should()
            .ThrowAsync<UnsupportedCapabilityException>();

        var off = Provider(enabled: false);
        (await off.HealthAsync(false, Token)).State.Should().Be("unavailable");
        (await off.ExecuteAsync(new(Capabilities.PackageInfo, Package: "left-pad"), Token))
            .Error!.Message.Should()
            .Contain("[architecture.packages] enabled = false");
        var health = await Provider().HealthAsync(false, Token);
        health.State.Should().Be("ready");
        health.Detail.Should().Contain(Registry).And.Contain(Corp).And.NotContain(Secret);
        _registry.Requests.Should().BeEmpty();
    }

    private sealed record Seen(string Method, string Url, string Authorization);

    /// <summary>Answers bodies by URL (404 otherwise) and failures; records every request.</summary>
    private sealed class FakeRegistry : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _failing = new(StringComparer.Ordinal);

        public List<Seen> Requests { get; } = [];

        public void Answer(string url, string body) => _answers[url] = body;

        public void Fail(string url) => _failing.Add(url);

        public string AuthorizationOf(string url)
        {
            lock (Requests)
            {
                return Requests.First(request => request.Url == url).Authorization;
            }
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.OriginalString;
            lock (Requests)
            {
                Requests.Add(new(request.Method.Method, url, request.Headers.Authorization?.ToString() ?? ""));
            }

            if (_failing.Contains(url))
            {
                throw new HttpRequestException("No such host is known.");
            }

            return Task.FromResult(
                _answers.TryGetValue(url, out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    }
                    : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
            );
        }
    }
}
