using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Core.Telemetry;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Telemetry;
using Xunit;

namespace Harness.Integration.Telemetry;

/// <summary>
/// The requests harness's own package lookups make (TASK-0321): what counts as a call and how it turned out, that
/// recording them never fails a lookup, stores no credential, is bounded and leaves the providers' own numbers alone.
/// </summary>
public sealed class RegistryCallsTests : IDisposable
{
    private const string Versions = "harness:registry.versions";
    private const string Vulnerabilities = "harness:registry.vulnerabilities";
    private const string Secret = "s3cr3t-feed-token";

    private readonly string _root = Directory.CreateTempSubdirectory("harness-registry-calls-").FullName;
    private readonly Registry _registry = new();
    private readonly HttpClient _http;
    private readonly RegistryCalls _calls = new();

    public RegistryCallsTests() => _http = new(_registry, false);

    public void Dispose()
    {
        _http.Dispose();
        _registry.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Global => Path.Combine(_root, "global", "config.toml");
    private string DatabasePath => Path.Combine(_root, "state.db");

    private IEnumerable<(string, string, string, string)> Made =>
        _calls.Made.Select(call => (call.Provider, call.Capability, call.Query, call.Result));

    private Task<PackageLookup> PubAsync(PackageLookupMode mode, CancellationToken token, params string[] names) =>
        PubMetadata.For(Global, _http, _calls).LookupAsync(names.Select(name => (name, "1.0.0")), mode, token);

    [Fact]
    public async Task EveryRequestIsACallWithItsOutcomeAndAnAnswerFromTheCacheIsNone()
    {
        _registry.Answers["https://pub.dev/api/packages/kit"] =
            """{"name":"kit","advisoriesUpdated":"2026-11-01T00:00:00Z","versions":[{"version":"1.0.0"},{"version":"1.1.0"}]}""";
        _registry.Answers["https://pub.dev/api/packages/kit/advisories"] =
            """{"advisoriesUpdated":"2026-11-01T00:00:00Z","advisories":[]}""";

        await PubAsync(PackageLookupMode.CacheOnly, Token, "kit");
        Made.Should().BeEmpty("a cache-only lookup asks nobody");
        await PubAsync(PackageLookupMode.Network, Token, "kit", "absent");
        Made.Should()
            .BeEquivalentTo([
                ("pub", Versions, "kit", "items"),
                ("pub", Vulnerabilities, "kit", "ok"),
                ("pub", Versions, "absent", "empty"),
            ]);
        _calls.Made.Should().OnlyContain(call => call.DurationMs >= 0 && call.Error.Length == 0);

        await PubAsync(PackageLookupMode.Network, Token, "kit", "absent");
        Made.Should().HaveCount(3, "the cache answered both");
    }

    [Fact]
    public async Task NpmAsksForVersionsPerPackageAndForVulnerabilitiesOfManyAtOnce()
    {
        const string Npm = "https://npm.test/";
        _registry.Answers[Npm + "left-pad"] =
            """{"name":"left-pad","dist-tags":{"latest":"1.3.0"},"versions":{"1.0.0":{},"1.3.0":{}}}""";
        _registry.Answers[Npm + "-/npm/v1/security/advisories/bulk"] =
            """{"left-pad":[{"severity":"high","url":"https://advisories.test/1","title":"t","vulnerable_versions":"<1.1.0"}]}""";
        var settings = NpmSettings.Parse(
            $"registry={Npm}\n//npm.test/:_authToken={Secret}",
            new Dictionary<string, string>()
        );

        await NpmMetadata
            .For(Global, _http, _calls)
            .LookupAsync(settings, [("left-pad", "1.0.0"), ("gone", "1.0.0")], PackageLookupMode.Network, Token);

        Made.Should()
            .BeEquivalentTo([
                ("npm", Versions, "left-pad", "items"),
                ("npm", Versions, "gone", "empty"),
                ("npm", Vulnerabilities, "left-pad and 1 more", "items"),
            ]);
        _registry.Authorizations.Should().Contain("Bearer " + Secret, "the token was sent");
        _calls.Made.Should().NotContain(call => (call.Query + call.Error).Contains(Secret));
    }

    [Fact]
    public async Task AFailedLookupIsRecordedWithItsReasonAndNoCredentialOfTheSource()
    {
        HarnessDatabase.Open(DatabasePath, cancellationToken: Token).Dispose();
        var location = $"https://user:{Secret}@feed.test/F/acme/auth/{Secret}/api/v3/index.json?key={Secret}";
        await File.WriteAllTextAsync(
            Path.Combine(_root, "nuget.config"),
            $"""
            <configuration><packageSources><clear /><add key="{location}" value="{location}" /></packageSources>
            <packageSourceMapping><clear /></packageSourceMapping></configuration>
            """,
            Token
        );
        var settings = NuGetSettings.Load(_root, "");
        _registry.Status = HttpStatusCode.ServiceUnavailable;

        var lookup = await PackageMetadata
            .For(Global, _http, _calls)
            .LookupAsync(settings, [("Acme", "1.0.0")], PackageLookupMode.Network, Token);
        lookup.Problems.Should().ContainSingle();
        await _calls.SaveAsync(DatabasePath, gaveUp: false);

        using var database = HarnessDatabase.OpenReadOnly(DatabasePath);
        var stats = new TelemetryStore(database).ProviderStats("nuget", DateTimeOffset.UtcNow.AddDays(-1));
        var call = stats.Recent.Should().ContainSingle().Subject;
        (call.Kind, call.Result).Should().Be(("harness:registry.source", "error"));
        call.Error.Should().Contain("answered 503");
        (call.Query + call.Error).Should().NotContain(Secret).And.NotContain("user");
        stats.Kinds.Should().ContainSingle().Which.Internal.Should().BeTrue();
        Rows(database, "nuget").Should().Be(1);
    }

    [Fact]
    public async Task ASourceThatDoesNotAnswerInTimeIsATimeout()
    {
        _registry.Failure = () => new TaskCanceledException("timed out", new TimeoutException());

        var lookup = await PubAsync(PackageLookupMode.Network, Token, "kit");

        lookup.Problems.Should().ContainSingle();
        Made.Should().Equal(("pub", Versions, "kit", "timeout"));
        _calls.Made.Single().Error.Should().EndWith("in time");
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task ARequestCutOffIsATimeoutWhenHarnessGaveUpAndNoCallWhenItsAskerLeft(bool gaveUp, int recorded)
    {
        HarnessDatabase.Open(DatabasePath, cancellationToken: Token).Dispose();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _registry.Asked = limit.Cancel;

        await FluentActions
            .Awaiting(() => PubAsync(PackageLookupMode.Network, limit.Token, "kit"))
            .Should()
            .ThrowAsync<OperationCanceledException>();
        await _calls.SaveAsync(DatabasePath, gaveUp);

        using var database = HarnessDatabase.OpenReadOnly(DatabasePath);
        var stats = new TelemetryStore(database).ProviderStats("pub", DateTimeOffset.UtcNow.AddDays(-1));
        stats.Recent.Should().HaveCount(recorded).And.OnlyContain(call => call.Result == "timeout");
    }

    [Fact]
    public async Task ADatabaseThatCannotBeWrittenLosesTheCallsAndNothingElse()
    {
        await PubAsync(PackageLookupMode.Network, Token, "kit");
        await File.WriteAllTextAsync(DatabasePath, "no database", Token);
        await _calls.SaveAsync(DatabasePath, gaveUp: false);
        (await File.ReadAllTextAsync(DatabasePath, Token)).Should().Be("no database");

        await PubAsync(PackageLookupMode.Network, Token, "other");
        var missing = Path.Combine(_root, "missing.db");
        await _calls.SaveAsync(missing, gaveUp: false);
        File.Exists(missing).Should().BeFalse("recording creates no database");
    }

    [Fact]
    public void ManyLookupsAreCountedButKeptBoundedAndPushOutNoneOfTheAgentsCalls()
    {
        using var database = HarnessDatabase.Open(DatabasePath, cancellationToken: Token);
        var store = new TelemetryStore(database);
        var now = DateTimeOffset.UtcNow;
        static ProviderObservation Call(DateTimeOffset at, string kind, string query, long ms, string error = "") =>
            new(at, "nuget", kind, query, 1, 0, ms, false, error);
        for (var i = 0; i < 5; i++)
        {
            store.RecordProvider(Call(now.AddHours(-3), "package.info", "Agent.Asked" + i, 20), Token);
        }

        const int Refresh = TelemetryStore.RegistryCallsKept + 100;
        for (var round = 0; round < 5; round++)
        {
            store.RecordProviders(
                [
                    .. Enumerable
                        .Range(0, Refresh)
                        .Select(i => Call(now, Versions, "Package" + i, 40, i % 2 is 0 ? "" : "unreachable, down")),
                ],
                Token
            );
        }

        var stats = store.ProviderStats("nuget", now.AddDays(-7));
        stats
            .Kinds.Select(kind => (kind.Kind, kind.Calls))
            .Should()
            .Equal(("package.info", 5), (Versions, 5 * Refresh));
        stats.Kinds[1].Sampled.Should().Be(TelemetryStore.RegistryCallsKept);
        stats.Kinds[1].Results.Should().Contain("error", 5 * Refresh / 2).And.Contain("items", 5 * Refresh / 2);
        stats.Recent.Count(call => call.Kind == "package.info").Should().Be(5, "lookups have their own recent calls");
        stats.Recent.Should().HaveCount(45);
        Rows(database, "nuget").Should().Be(TelemetryStore.RegistryCallsKept + 5);

        // harness's lookups say nothing of the provider: its state, metrics and trends are of its own calls
        store.Degraded(now).Should().BeEmpty();
        ProjectLifecycle.DegradedProviders(database).Should().BeEmpty();
        var metrics = store.Metrics(now.AddDays(-7)).Providers.Should().ContainSingle().Which;
        (metrics.Capability, metrics.Calls, metrics.Errors).Should().Be(("package.info", 5, 0));
        store.Trends(now.AddDays(-7), now).Should().ContainSingle().Which.Capability.Should().Be("package.info");

        // and a provider of the user's own in the built-in one's place did not make them
        var own = store.ProviderStats("nuget", now.AddDays(-7), registry: false);
        own.Kinds.Should().ContainSingle().Which.Kind.Should().Be("package.info");
        own.Days.Should().OnlyContain(day => day.Kind == "package.info");
        own.Recent.Should().HaveCount(5);
    }

    private static long Rows(HarnessDatabase database, string provider)
    {
        using var connection = database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM provider_calls WHERE provider=$provider";
        command.Parameters.AddWithValue("$provider", provider);
        return (long)command.ExecuteScalar()!;
    }

    private sealed class Registry : HttpMessageHandler
    {
        public Dictionary<string, string> Answers { get; } = new(StringComparer.Ordinal);
        public System.Collections.Concurrent.ConcurrentBag<string> Authorizations { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.NotFound;
        public Func<Exception>? Failure { get; set; }
        public Action? Asked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (request.Headers.Authorization is AuthenticationHeaderValue authorization)
            {
                Authorizations.Add(authorization.ToString());
            }

            Asked?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is { } failure)
            {
                throw failure();
            }

            return Task.FromResult(
                Answers.TryGetValue(request.RequestUri!.AbsoluteUri, out var body)
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(body, Encoding.UTF8, "application/json"),
                    }
                    : new HttpResponseMessage(Status) { Content = new StringContent("") }
            );
        }
    }
}
