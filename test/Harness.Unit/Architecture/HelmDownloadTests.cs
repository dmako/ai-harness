using System.Collections.Concurrent;
using System.Formats.Tar;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// Where a chart's dependencies stand, and downloading the missing ones into the cache on request (TASK-0304). Every
/// request goes to <see cref="FakeHosts"/>, which also stands in for the DNS.
/// </summary>
public sealed class HelmDownloadTests : IDisposable
{
    private const string Charts = "https://charts.example.test";
    private const string Repository = Charts + "/stable";

    private readonly HelmFixture _fixture = new();
    private readonly FakeHosts _hosts = new();
    private readonly HttpClient _http;
    private readonly string _cache;

    public HelmDownloadTests()
    {
        _http = new(_hosts, false);
        _cache = Path.Combine(Directory.CreateTempSubdirectory("harness-charts-").FullName, "helm");
    }

    public void Dispose()
    {
        _http.Dispose();
        _hosts.Dispose();
        _fixture.Dispose();
        Directory.Delete(Path.GetDirectoryName(_cache)!, recursive: true);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HelmDependencyReader Reader => new(new(_cache));

    private HelmChartDownloader Downloader(TimeSpan? wait = null) => new(new(_cache), _http, _hosts.ResolveAsync, wait);

    private string[] Cached =>
        Directory.Exists(_cache)
            ? [.. Directory.EnumerateFiles(_cache, "*", SearchOption.AllDirectories).Select(Path.GetFileName)!]
            : [];

    /// <summary>A chart "app" with these dependencies, each "name|range|repository" and more lines of YAML.</summary>
    private void App(params string[] dependencies)
    {
        var text = new StringBuilder("name: app\nversion: 1.0.0\ndependencies:\n");
        foreach (var dependency in dependencies)
        {
            var parts = dependency.Split('|');
            text.Append(
                CultureInfo.InvariantCulture,
                $"- name: {parts[0]}\n  version: \"{parts[1]}\"\n  repository: \"{parts[2]}\"\n"
            );
            foreach (var more in parts.Skip(3))
            {
                text.Append(CultureInfo.InvariantCulture, $"  {more}\n");
            }
        }

        _fixture.Write("Chart.yaml", text.ToString());
    }

    private static byte[] Chart(string name, string version, string template = "") =>
        HelmFixture.Pack(
            ($"{name}/Chart.yaml", $"name: {name}\nversion: {version}\n"),
            ($"{name}/templates/_helpers.tpl", "{{ define \"" + name + ".at\" }}" + version + template + "{{ end }}")
        );

    /// <summary>Puts an index with these charts at a repository, with relative URLs.</summary>
    private void Serve(string repository, params (string Name, string Version, byte[] Archive)[] charts)
    {
        var index = new StringBuilder("apiVersion: v1\nentries:\n  unrelated:\n  - {version: 9.9.9, urls: [x.tgz]}\n");
        foreach (var chart in charts.GroupBy(one => one.Name))
        {
            index.Append(CultureInfo.InvariantCulture, $"  {chart.Key}:\n");
            foreach (var (name, version, archive) in chart)
            {
                index.Append(
                    CultureInfo.InvariantCulture,
                    $"  - name: {name}\n    version: {version}\n    digest: {HelmChartCache.DigestOf(archive)}\n    urls:\n    - charts/{name}-{version}.tgz\n"
                );
                _hosts.Serve($"{repository}/charts/{name}-{version}.tgz", archive);
            }
        }

        _hosts.Serve(repository + "/index.yaml", index.Append("generated: now\n").ToString());
    }

    private HelmDependencyReport Read(params string[] values) =>
        Reader.Read(_fixture.Repository, new("") { ValueFiles = values }, Token);

    private async Task<HelmDownloadReport> Download(params string[] values)
    {
        var hosts = Read(values).Downloads.Select(one => one.Host).ToArray();
        return await Downloader().DownloadAsync(_fixture.Repository, new("") { ValueFiles = values }, hosts, Token);
    }

    private async Task<HelmDependencyProblem> Problem()
    {
        var result = await Download();
        result.Downloaded.Should().BeEmpty();
        Cached.Should().BeEmpty("a failed download leaves the cache unchanged");
        var one = result.Report.Dependencies.Should().ContainSingle().Which;
        one.State.Should().Be(HelmDependencyStates.Missing);
        one.Problem!.Fix.Should().NotBeEmpty();
        return one.Problem;
    }

    [Fact]
    public async Task EveryStateCanBeToldApartWithItsRangeAndVersion()
    {
        Serve(Repository, ("kept", "2.1.0", Chart("kept", "2.1.0")));
        App($"kept|2.x|{Repository}");
        await Download();
        _hosts.Requests.Clear();
        App(
            $"inside|1.x|{Repository}",
            $"kept|2.x|{Repository}",
            $"away|~3.1.0|{Repository}|alias: remote",
            $"switched|1.x|{Repository}|condition: switched.enabled",
            $"tagged|1.x|oci://registry.example.test:5000/team|tags: [extra]",
            $"older|2.x|{Repository}",
            "beside|1.x|file://../beside",
            "named|1.x|@mine",
            "bare|1.x|",
            $"ranged|not a range|{Repository}"
        );
        _fixture.Write(
            "charts/inside/Chart.yaml",
            "name: inside\nversion: 1.2.3\ndependencies:\n- {name: deep, version: 1.x, repository: 'https://other.example.test'}\n"
        );
        _fixture.Write("charts/older/Chart.yaml", "name: older\nversion: 1.0.0\n");
        _fixture.Write("values.yaml", "switched: {enabled: true}\ntags: {extra: true}\n");
        _fixture.Write("values-test.yaml", "switched: {enabled: false}\n");

        var report = Read("values-test.yaml");

        report
            .Dependencies.Select(one => (one.Name, one.Range, one.Version, one.State, one.Problem?.Kind))
            .Should()
            .Equal(
                ("inside", "1.x", "1.2.3", "vendored", null),
                ("kept", "2.x", "2.1.0", "cached", null),
                ("away", "~3.1.0", null, "missing", null),
                ("switched", "1.x", null, "disabled", null),
                ("tagged", "1.x", null, "missing", null),
                ("older", "2.x", "1.0.0", "wrong-version", "wrong-version"),
                ("beside", "1.x", null, "missing", "repository"),
                ("named", "1.x", null, "missing", "repository"),
                ("bare", "1.x", null, "missing", "repository"),
                ("ranged", "not a range", null, "missing", "version"),
                ("deep", "1.x", null, "missing", "nested")
            );
        report
            .Downloads.Select(one => $"{one.Host}: {string.Join(", ", one.Charts)}")
            .Should()
            .Equal("charts.example.test: away", "registry.example.test:5000: tagged");

        // another environment, another answer
        Read().Downloads[0].Charts.Should().Equal("away", "switched");
        _hosts.Requests.Should().BeEmpty("reading the states asks nobody");
    }

    [Fact]
    public async Task ADownloadFillsTheCacheForTheNextRenderAndForAnotherProject()
    {
        Serve(Repository, ("library", "1.4.0", Chart("library", "1.4.0")));
        App($"library|1.4.x|{Repository}");
        _fixture.Write("templates/a.yaml", "at: {{ include \"library.at\" . }}");
        var before = Tree(_fixture.Root);
        var request = new HelmRenderRequest("");

        var without = await new HelmRenderer().RenderAsync(
            _fixture.Repository,
            Reader.Supply(_fixture.Repository, request, Token),
            Token
        );
        without.Failures.Should().ContainSingle().Which.Kind.Should().Be(HelmFailureKinds.Dependency);
        _hosts.Requests.Should().BeEmpty("a render asks nobody");

        var result = await Download();

        result.Downloaded.Should().Equal("library 1.4.0");
        result.Contacted.Should().Equal("charts.example.test");
        result.Notes.Should().BeEmpty();
        result.Report.Downloads.Should().BeEmpty();
        result.Report.Dependencies.Should().ContainSingle().Which.State.Should().Be("cached");
        _hosts
            .Requests.Select(one => one.Url)
            .Should()
            .Equal(Repository + "/index.yaml", Repository + "/charts/library-1.4.0.tgz");
        _hosts.Requests.Should().OnlyContain(one => one.Authorization == null && !one.Cookies);
        Tree(_fixture.Root).Should().Equal(before, "nothing is written into the repository");

        _hosts.Requests.Clear();
        using var second = new HelmFixture();
        second.Write(
            "deploy/Chart.yaml",
            await File.ReadAllTextAsync(Path.Combine(_fixture.Root, "Chart.yaml"), Token)
        );
        second.Write("deploy/templates/a.yaml", "at: {{ include \"library.at\" . }}");
        foreach (var (repository, chart) in new[] { (_fixture.Repository, ""), (second.Repository, "deploy") })
        {
            var supplied = Reader.Supply(repository, new(chart), Token);
            var rendered = await new HelmRenderer().RenderAsync(repository, supplied, Token);
            rendered.Failures.Should().BeEmpty();
            rendered.Manifests.Should().ContainSingle().Which.Text.Should().Contain("at: 1.4.0");
            rendered.Dependencies.Should().ContainSingle().Which.State.Should().Be("cached");
        }

        // asked again, there is nothing to do
        (await Download())
            .Downloaded.Should()
            .BeEmpty();
        _hosts.Requests.Should().BeEmpty();
    }

    private static string[] Tree(string root) =>
        [
            .. Directory
                .EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .Select(path => $"{path} {File.GetLastWriteTimeUtc(path).Ticks}"),
        ];

    [Theory]
    [InlineData("~0.48.0", null, "0.48.3")]
    [InlineData("~0.48.0", "0.48.1", "0.48.1")]
    [InlineData(">=0.48.0", null, "0.50.0")]
    // a lock file that no longer fits the range is out of date
    [InlineData("~0.48.0", "0.50.0", "0.48.3")]
    [InlineData("0.48.x", "0.47.0", "0.48.3")]
    [InlineData("0.51.0-rc.1", null, "0.51.0-rc.1")]
    public async Task TheLockFileDecidesWhenItFitsElseTheNewestInTheRange(string range, string? locked, string expected)
    {
        Serve(
            Repository,
            [
                .. new[] { "0.48.1", "0.50.0", "0.48.3", "0.51.0-rc.1", "0.47.0", "0.48.0" }.Select(version =>
                    ("stack", version, Chart("stack", version))
                ),
            ]
        );
        App($"stack|{range}|{Repository}");
        if (locked is not null)
        {
            _fixture.Write(
                "Chart.lock",
                $"dependencies:\n- name: other\n  version: 0.48.0\n- name: stack\n  version: {locked}\ndigest: sha256:0\n"
            );
        }

        var chosen = locked == expected ? locked : null;
        Read().Dependencies[0].Should().BeEquivalentTo(new { Version = chosen, Locked = chosen is not null });

        var result = await Download();

        result.Downloaded.Should().Equal("stack " + expected);
        result
            .Report.Dependencies[0]
            .Should()
            .BeEquivalentTo(
                new
                {
                    Version = expected,
                    Locked = chosen is not null,
                    State = "cached",
                }
            );
    }

    [Fact]
    public async Task ACachedVersionOtherThanTheLockedOneDoesNotReplaceIt()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App($"stack|1.x|{Repository}");
        await Download();
        _fixture.Write("Chart.lock", "dependencies:\n- name: stack\n  version: 1.0.0\n");

        Read()
            .Dependencies[0]
            .Should()
            .BeEquivalentTo(
                new
                {
                    State = "missing",
                    Version = "1.0.0",
                    Locked = true,
                }
            );
        var failed = await Download();

        failed.Report.Dependencies[0].Problem!.Kind.Should().Be("version");
        failed
            .Report.Dependencies[0]
            .Problem!.Reason.Should()
            .Contain("does not have stack 1.0.0, which Chart.lock names");
        Cached.Should().ContainSingle();
    }

    [Fact]
    public async Task TheSameChartOfAnotherRepositoryIsAnotherChart()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App($"stack|1.x|{Repository}/");
        await Download();
        App($"stack|1.x|{Repository}");
        Read().Dependencies[0].State.Should().Be("cached", "a slash at the end makes no other repository");

        App($"stack|1.x|{Charts}/other");
        Read().Dependencies[0].State.Should().Be("missing");
        App("stack|1.x|oci://charts.example.test/stable");
        Read().Dependencies[0].State.Should().Be("missing");
    }

    [Fact]
    public async Task ADamagedFileOfTheCacheCountsAsMissingAndIsReplaced()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App($"stack|1.x|{Repository}");
        await Download();
        var file = Directory.EnumerateFiles(_cache, "*.tgz", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(file, "damaged", Token);

        Read().Dependencies[0].State.Should().Be("missing");
        (await Download()).Downloaded.Should().Equal("stack 1.1.0");

        Read().Dependencies[0].State.Should().Be("cached");
        Cached.Should().ContainSingle();
    }

    [Fact]
    public async Task ADigestThatDoesNotMatchIsRefused()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        _hosts.Serve(Repository + "/charts/stack-1.1.0.tgz", Chart("stack", "1.1.0", "changed"));
        App($"stack|1.x|{Repository}");

        var problem = await Problem();

        problem.Kind.Should().Be("digest");
        problem.Reason.Should().Contain("does not have the digest that the repository's index gives");
    }

    [Theory]
    [InlineData("stack/../../evil.yaml", "archive", "a file outside its folder")]
    [InlineData("../evil.yaml", "archive", "a file outside its folder")]
    [InlineData("/etc/evil.yaml", "archive", "a file outside its folder")]
    [InlineData("stack/C:/evil.yaml", "archive", "a file outside its folder")]
    [InlineData("other", "archive", "is not stack 1.1.0")]
    [InlineData("damaged", "archive", "cannot unpack")]
    [InlineData("large file", "size", "a file larger than Helm allows")]
    [InlineData("many files", "size", "more than the 10000 files")]
    public async Task AnUnsafeArchiveIsRefused(string fault, string kind, string reason)
    {
        TarEntry[] valid = [File("stack/Chart.yaml", "name: stack\nversion: 1.1.0\n")];
        var archive = fault switch
        {
            "other" => Chart("another", "1.1.0"),
            "damaged" => Encoding.ASCII.GetBytes("no archive at all"),
            "large file" => HelmFixture.Pack([.. valid, File("stack/a", new string('a', 6 * 1024 * 1024))]),
            "many files" => HelmFixture.Pack([
                .. valid,
                .. Enumerable.Range(0, 10_001).Select(i => File($"stack/{i}", "")),
            ]),
            _ => HelmFixture.Pack([.. valid, File(fault, "evil: true")]),
        };
        Serve(Repository, ("stack", "1.1.0", archive));
        App($"stack|1.x|{Repository}");

        var problem = await Problem();

        problem.Kind.Should().Be(kind);
        problem.Reason.Should().Contain(reason);

        static TarEntry File(string name, string text) =>
            new PaxTarEntry(TarEntryType.RegularFile, name)
            {
                DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)),
            };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TooLargeAnArchiveIsNotRead(bool announced)
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        using var endless = new Endless();
        _hosts.Answers[Repository + "/charts/stack-1.1.0.tgz"] = _ =>
        {
            var content = new StreamContent(endless);
            content.Headers.ContentLength = announced ? 1L << 40 : null;
            return new(HttpStatusCode.OK) { Content = content };
        };
        App($"stack|1.x|{Repository}");

        var problem = await Problem();

        problem.Kind.Should().Be("size");
        problem.Reason.Should().Be("the packed chart is larger than the 20 MiB harness reads");
        endless.Read.Should().BeLessThan(announced ? 1 : 21 * 1024 * 1024);
    }

    [Fact]
    public async Task ANeededLoginAnUnknownHostAndNoRepositoryAreToldApart()
    {
        App($"stack|1.x|{Repository}");
        _hosts.Answers[Repository + "/index.yaml"] = _ => new(HttpStatusCode.Unauthorized);
        var login = await Problem();
        login.Kind.Should().Be("unauthorized");
        login.Reason.Should().StartWith("unauthorized, 401: charts.example.test asks for a login");

        _hosts.Answers[Repository + "/index.yaml"] = _ =>
            throw new HttpRequestException(
                HttpRequestError.NameResolutionError,
                "no such host",
                new SocketException((int)SocketError.HostNotFound)
            );
        var unknown = await Problem();
        unknown.Kind.Should().Be("unreachable");
        unknown.Reason.Should().Be("unreachable, the host name charts.example.test cannot be resolved");

        _hosts.Answers.Remove(Repository + "/index.yaml", out _);
        (await Problem()).Reason.Should().Be($"invalid, {Repository} has no index.yaml");

        _hosts.Serve(Repository + "/index.yaml", "<html><body>Sign in</body></html>");
        (await Problem()).Reason.Should().Contain("index.yaml");

        _hosts.Serve(Repository + "/index.yaml", "entries: {}\n");
        (await Problem()).Reason.Should().Be($"{Repository} has no chart stack");

        _hosts.Serve(Repository + "/index.yaml", "entries: {stack: [{version: 2.0.0, urls: [a.tgz]}]}\n");
        (await Problem()).Reason.Should().Be($"{Repository} has no version of stack in the range 1.x");

        _hosts.Serve(Repository + "/index.yaml", "entries: {stack: " + new string('[', 100_000));
        (await Problem()).Kind.Should().Be("invalid");
    }

    [Fact]
    public async Task ADeadHostIsAskedOnceAndTheOthersAreKept()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App("one|1.x|https://down.example.test", $"stack|1.x|{Repository}", "two|1.x|https://down.example.test/b");
        _hosts.Answers["https://down.example.test/index.yaml"] = _ => new(HttpStatusCode.ServiceUnavailable);

        var result = await Download();

        result.Downloaded.Should().Equal("stack 1.1.0");
        result.Report.Dependencies.Select(one => one.State).Should().Equal("missing", "cached", "missing");
        result.Report.Dependencies[0].Problem!.Reason.Should().Contain("down.example.test:443 answered 503");
        result.Report.Dependencies[2].Problem.Should().Be(result.Report.Dependencies[0].Problem);
        _hosts.Requests.Count(one => one.Url.Contains("down.", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public async Task NothingIsSentToAHostTheUserDidNotAgreeTo()
    {
        App($"stack|1.x|{Repository}", "other|1.x|oci://registry.example.test/team");

        await FluentActions
            .Awaiting(() => Downloader().DownloadAsync(_fixture.Repository, new(""), ["charts.example.test"], Token))
            .Should()
            .ThrowAsync<HelmHostsException>()
            .WithMessage("*registry.example.test*");

        _hosts.Requests.Should().BeEmpty();
        _hosts.Resolved.Should().BeEmpty();
    }

    [Theory]
    [InlineData("file:///c:/secret", "a folder")]
    [InlineData("file://server/share", "a folder")]
    [InlineData("ftp://charts.example.test", "only from http://, https:// and oci://")]
    [InlineData("s3://bucket/charts", "only from http://, https:// and oci://")]
    [InlineData("gopher://127.0.0.1:6379/x", "only from http://, https:// and oci://")]
    [InlineData("https://", "only from http://, https:// and oci://")]
    [InlineData("../charts", "only from http://, https:// and oci://")]
    [InlineData("https://user:hidden@charts.example.test", "carries a login")]
    [InlineData("https://us?er:hidden@charts.example.test", "carries a login")]
    [InlineData("oci://user:hidden@registry.example.test/x", "carries a login")]
    [InlineData("https://charts.example.test/?token=hidden", "carries a login")]
    [InlineData("https://charts.example.test/#hidden", "carries a login")]
    [InlineData("ftp://user:hidden@charts.example.test", "only from http://, https:// and oci://")]
    [InlineData("alias:mine", "helm's own configuration")]
    public async Task WhatIsNoOpenRepositoryIsNotAskedAndShowsNoLogin(string repository, string reason)
    {
        App($"stack|1.x|{repository}");

        var report = Read();

        report.Downloads.Should().BeEmpty();
        var one = report.Dependencies.Should().ContainSingle().Which;
        one.Host.Should().BeNull();
        one.Problem!.Kind.Should().Be("repository");
        one.Problem.Reason.Should().Contain(reason);
        report.ToString().Should().NotContain("hidden");
        (one + one.Repository + one.Problem).Should().NotContain("hidden");
        (await Download()).Contacted.Should().BeEmpty();
        _hosts.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnArchiveAtAnotherPublicHostIsFetchedAndTheHostNamed()
    {
        var archive = Chart("stack", "1.1.0");
        App($"stack|1.x|{Repository}");
        _hosts.Serve(
            Repository + "/index.yaml",
            "entries: {stack: [{version: 1.1.0, urls: ['https://files.example.test/a.tgz?sig=hidden']}]}"
        );
        _hosts.Redirect("https://files.example.test/a.tgz?sig=hidden", "https://store.example.test/b.tgz");
        _hosts.Serve("https://store.example.test/b.tgz", archive);

        var result = await Download();

        result.Contacted.Should().Equal("charts.example.test", "files.example.test", "store.example.test");
        result.Downloaded.Should().Equal("stack 1.1.0");
        result.Notes.Should().ContainSingle().Which.Should().Contain("gives no digest");
    }

    [Theory]
    [InlineData("http://charts.example.test/a.tgz", "from https to http")]
    [InlineData("http://files.example.test/a.tgz", "from https to http")]
    [InlineData("https://user:hidden@files.example.test/a.tgz", "with a login in the URL")]
    [InlineData("file:///c:/secret", "not http or https")]
    [InlineData("ftp://files.example.test/a.tgz", "not http or https")]
    [InlineData("https://127.0.0.1:8443/a.tgz", "own network")]
    [InlineData("https://2130706433/a.tgz", "own network")]
    [InlineData("https://[::1]/a.tgz", "own network")]
    [InlineData("https://[::ffff:10.0.0.1]/a.tgz", "own network")]
    [InlineData("https://169.254.169.254/latest/meta-data", "own network")]
    [InlineData("https://inside.example.test/a.tgz", "own network")]
    public async Task AnIndexOrARedirectCannotLeadHarnessElsewhere(string target, string reason)
    {
        _hosts.Addresses["inside.example.test"] = "192.168.1.20";
        App($"stack|1.x|{Repository}");
        _hosts.Serve(target, Chart("stack", "1.1.0"));
        foreach (var redirected in new[] { false, true })
        {
            _hosts.Requests.Clear();
            var location = redirected ? "a.tgz" : target;
            _hosts.Serve(Repository + "/index.yaml", $"entries: {{stack: [{{version: 1.1.0, urls: ['{location}']}}]}}");
            _hosts.Redirect(Repository + "/a.tgz", target);

            var problem = await Problem();

            problem.Kind.Should().Be("invalid");
            problem.Reason.Should().Contain(reason).And.NotContain("hidden");
            _hosts.Requests.Should().OnlyContain(one => one.Url.StartsWith(Repository, StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task ARepositoryInTheUsersNetworkMayLeadToAnotherHostThere()
    {
        _hosts.Addresses["charts.example.test"] = "10.1.0.5";
        _hosts.Addresses["files.example.test"] = "192.168.1.20";
        App($"stack|1.x|{Repository}");
        _hosts.Serve(
            Repository + "/index.yaml",
            "entries: {stack: [{version: 1.1.0, urls: ['https://files.example.test/a.tgz']}]}"
        );
        _hosts.Serve("https://files.example.test/a.tgz", Chart("stack", "1.1.0"));
        (await Download()).Downloaded.Should().Equal("stack 1.1.0");

        // but not to this computer
        Directory.Delete(_cache, recursive: true);
        _hosts.Addresses["files.example.test"] = "127.0.0.1";
        (await Problem()).Reason.Should().Contain("own network");
    }

    [Fact]
    public async Task ACircleOfRedirectsEnds()
    {
        App($"stack|1.x|{Repository}");
        _hosts.Redirect(Repository + "/index.yaml", Repository + "/index.yaml");

        (await Problem()).Reason.Should().Contain("redirects more than 5 times");
        _hosts.Requests.Should().HaveCount(6);
    }

    [Fact]
    public async Task ACancelledDownloadLeavesTheCacheUnchanged()
    {
        Serve(Repository, ("first", "1.1.0", Chart("first", "1.1.0")), ("second", "1.1.0", Chart("second", "1.1.0")));
        App($"first|1.x|{Repository}", $"second|1.x|{Repository}");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        _hosts.Answers[Repository + "/charts/second-1.1.0.tgz"] = _ =>
        {
            cancel.Cancel();
            throw new OperationCanceledException(cancel.Token);
        };

        await FluentActions
            .Awaiting(() =>
                Downloader().DownloadAsync(_fixture.Repository, new(""), ["charts.example.test"], cancel.Token)
            )
            .Should()
            .ThrowAsync<OperationCanceledException>();

        _hosts.Requests.Should().Contain(one => one.Url.Contains("first-1.1.0", StringComparison.Ordinal));
        Cached.Should().BeEmpty();
    }

    [Fact]
    public async Task ADownloadThatNeverEndsIsStopped()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App($"stack|1.x|{Repository}");
        _hosts.Answers[Repository + "/charts/stack-1.1.0.tgz"] = _ =>
            new(HttpStatusCode.OK) { Content = new StreamContent(new Endless { Silent = true }) };

        var result = await Downloader(TimeSpan.FromSeconds(1))
            .DownloadAsync(_fixture.Repository, new(""), ["charts.example.test"], Token);

        result.Report.Dependencies[0].Problem!.Reason.Should().Contain("did not finish within");
        Cached.Should().BeEmpty();
    }

    [Fact]
    public async Task DownloadsAtOnceLeaveOneWholeFile()
    {
        Serve(Repository, ("stack", "1.1.0", Chart("stack", "1.1.0")));
        App($"stack|1.x|{Repository}");
        var repository = _fixture.Repository;

        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ =>
                    Task.Run(
                        () =>
                            Downloader()
                                .DownloadAsync(
                                    new(repository.Root, repository.Files),
                                    new(""),
                                    ["charts.example.test"],
                                    Token
                                ),
                        Token
                    )
                )
        );

        results.Should().OnlyContain(one => one.Report.Dependencies[0].State == "cached");
        Cached.Should().ContainSingle().Which.Should().EndWith(".tgz");
    }

    [Fact]
    public async Task ARegistryIsAskedWithAnAnonymousTokenThatStaysThere()
    {
        const string Registry = "https://registry.example.test:5000";
        var archive = Chart("kit", "1.4.2+build.7");
        var digest = HelmChartCache.DigestOf(archive);
        App("kit|1.4.x|oci://registry.example.test:5000/team/charts");
        static HttpResponseMessage Guarded(HttpRequestMessage request, Func<HttpResponseMessage> answer)
        {
            if (request.Headers.Authorization?.ToString() == "Bearer given")
            {
                return answer();
            }

            var refusal = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            refusal.Headers.WwwAuthenticate.Add(
                new(
                    "Bearer",
                    "realm=\"https://auth.example.test/token\",service=\"registry.example.test\",scope=\"repository:*:push\""
                )
            );
            return refusal;
        }

        var api = Registry + "/v2/team/charts/kit/";
        _hosts.Answers[api + "tags/list?n=1000"] = request =>
            Guarded(
                request,
                () =>
                {
                    var page = FakeHosts.Text("""{"tags":["latest","1.4.0","1.4.9.1","2.0.0"]}""");
                    page.Headers.Add("Link", "</v2/team/charts/kit/tags/list?last=2.0.0&n=3>; rel=\"next\"");
                    return page;
                }
            );
        _hosts.Answers[api + "tags/list?last=2.0.0&n=3"] = request =>
            Guarded(request, () => FakeHosts.Text("""{"tags":["1.4.2_build.7","1.4","1","1.5.0-rc.1"]}"""));
        _hosts.Serve(
            "https://auth.example.test/token?service=registry.example.test&scope=repository%3Ateam%2Fcharts%2Fkit%3Apull",
            """{"token":"given"}"""
        );
        _hosts.Answers[api + "manifests/1.4.2_build.7"] = request =>
            Guarded(
                request,
                () =>
                    FakeHosts.Text(
                        $$"""
                        {"schemaVersion":2,"config":{"mediaType":"application/vnd.cncf.helm.config.v1+json","digest":"sha256:0"},
                         "layers":[{"mediaType":"application/vnd.cncf.helm.chart.provenance.v1.prov","digest":"sha256:{{new string(
                            '0',
                            64
                        )}}"},
                          {"mediaType":"application/vnd.cncf.helm.chart.content.v1.tar+gzip","digest":"sha256:{{digest}}"}]}
                        """
                    )
            );
        _hosts.Answers[api + "blobs/sha256:" + digest] = request =>
            Guarded(request, () => FakeHosts.Moved("https://store.example.test/blob"));
        _hosts.Serve("https://store.example.test/blob", archive);

        var result = await Download();

        result.Report.Dependencies[0].Problem.Should().BeNull();
        result.Downloaded.Should().ContainSingle().Which.Should().StartWith("kit 1.4.2");
        result.Contacted.Should().Equal("registry.example.test:5000", "auth.example.test", "store.example.test");
        _hosts
            .Requests.Where(one => !one.Url.StartsWith(Registry, StringComparison.Ordinal))
            .Should()
            .HaveCount(2)
            .And.OnlyContain(one => one.Authorization == null);
        Read().Dependencies[0].State.Should().Be("cached");
    }

    [Theory]
    [InlineData("Basic", "realm=\"registry\"")]
    [InlineData("Bearer", "realm=\"https://auth.example.test/token\",service=\"x\"")]
    [InlineData("Bearer", "realm=\"http://auth.example.test/token\"")]
    [InlineData("Bearer", "realm=\"file:///c:/secret\"")]
    [InlineData("Bearer", "")]
    public async Task ARegistryThatWantsALoginSaysSo(string scheme, string parameter)
    {
        App("kit|1.4.x|oci://registry.example.test/team");
        _hosts.Answers["https://registry.example.test/v2/team/kit/tags/list?n=1000"] = _ =>
        {
            var refusal = new HttpResponseMessage(HttpStatusCode.Unauthorized);
            refusal.Headers.WwwAuthenticate.Add(new(scheme, parameter));
            return refusal;
        };
        _hosts.Answers["https://auth.example.test/token?service=x&scope=repository%3Ateam%2Fkit%3Apull"] = _ =>
            new(HttpStatusCode.Forbidden);

        var problem = await Problem();

        problem.Kind.Should().Be("unauthorized");
        problem.Reason.Should().Contain("registry.example.test asks for a login");
        _hosts.Requests.Should().OnlyContain(one => one.Authorization == null);
    }

    [Fact]
    public async Task ARegistrysLockedChartIsCheckedAgainstItsManifestToo()
    {
        const string Api = "https://registry.example.test/v2/team/kit/";
        var digest = HelmChartCache.DigestOf(Chart("kit", "1.4.0"));
        App("kit|1.4.x|oci://registry.example.test/team");
        _fixture.Write("Chart.lock", "dependencies:\n- name: kit\n  version: 1.4.0\n");
        _hosts.Serve(
            Api + "manifests/1.4.0",
            """{"layers":[{"mediaType":"application/vnd.cncf.helm.chart.content.v1.tar+gzip","digest":"sha256:"""
                + digest
                + "\"}]}"
        );
        _hosts.Serve(Api + "blobs/sha256:" + digest, Chart("kit", "1.4.0", "changed"));

        (await Problem()).Kind.Should().Be("digest");
        _hosts.Requests.Select(one => one.Url).Should().Equal(Api + "manifests/1.4.0", Api + "blobs/sha256:" + digest);

        // an image under the tag, or an index of images
        _hosts.Serve(Api + "manifests/1.4.0", """{"manifests":[]}""");
        (await Problem()).Reason.Should().Contain("not a Helm chart");
        _hosts.Serve(Api + "manifests/1.4.0", "<html>");
        (await Problem()).Reason.Should().Contain("not what an OCI registry answers");
    }

    [Fact]
    public async Task AnIndexMayNameARegistry()
    {
        const string Api = "https://registry.example.test/v2/mirror/kit/";
        var archive = Chart("kit", "1.4.0");
        var digest = HelmChartCache.DigestOf(archive);
        App($"kit|1.4.x|{Repository}");
        _hosts.Serve(
            Repository + "/index.yaml",
            $"entries: {{kit: [{{version: 1.4.0, digest: {digest}, urls: ['oci://registry.example.test/mirror/kit:1.4.0']}}]}}"
        );
        _hosts.Serve(
            Api + "manifests/1.4.0",
            """{"layers":[{"mediaType":"application/vnd.cncf.helm.chart.content.v1.tar+gzip","digest":"sha256:"""
                + digest
                + "\"}]}"
        );
        _hosts.Serve(Api + "blobs/sha256:" + digest, archive);

        (await Download()).Downloaded.Should().Equal("kit 1.4.0");
        Read().Dependencies[0].State.Should().Be("cached");

        // the registry an index names is held to the index's repository
        Directory.Delete(_cache, recursive: true);
        _hosts.Addresses["registry.example.test"] = "127.0.0.1";
        (await Problem()).Reason.Should().Contain("own network");
    }

    [Fact]
    public void ALargeIndexIsReadForOneChartAlone()
    {
        var index = new StringBuilder("apiVersion: v1\nentries:\n");
        for (var chart = 0; chart < 300; chart++)
        {
            index.Append(CultureInfo.InvariantCulture, $"  chart{chart}:\n");
            for (var version = 0; version < 100; version++)
            {
                index.Append(
                    CultureInfo.InvariantCulture,
                    $"  - version: 1.{version}.0\n    annotations: {{a: [1, {{b: c}}]}}\n    urls: [a-{version}.tgz, b]\n    digest: d{version}\n"
                );
            }
        }

        var versions = HelmIndex.Versions(Encoding.UTF8.GetBytes(index.ToString()), "chart299", Token);

        versions.Should().HaveCount(100);
        versions[7].Should().Be(new HelmIndexEntry("1.7.0", "d7", "a-7.tgz"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        FluentActions
            .Invoking(() => HelmIndex.Versions(Encoding.UTF8.GetBytes(index.ToString()), "chart299", cancelled.Token))
            .Should()
            .Throw<OperationCanceledException>();
    }

    /// <summary>Zeros without end, or a body that never comes.</summary>
    private sealed class Endless : MemoryStream
    {
        public bool Silent { get; init; }

        public new long Read { get; private set; }

        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            if (Silent)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            Read += buffer.Length;
            return buffer.Length;
        }
    }

    /// <summary>Web servers and a DNS in memory; what is not set up answers 404.</summary>
    private sealed class FakeHosts : HttpMessageHandler
    {
        public sealed record Request(string Url, string? Authorization, bool Cookies);

        public ConcurrentDictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Answers { get; } =
            new(StringComparer.Ordinal);

        public ConcurrentQueue<Request> Requests { get; } = [];

        public ConcurrentQueue<string> Resolved { get; } = [];

        /// <summary>Hosts that are not at a public address.</summary>
        public Dictionary<string, string> Addresses { get; } = new(StringComparer.Ordinal);

        public void Serve(string url, byte[] body) =>
            Answers[url] = _ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        public void Serve(string url, string body) => Serve(url, Encoding.UTF8.GetBytes(body));

        public void Redirect(string url, string target) => Answers[url] = _ => Moved(target);

        public static HttpResponseMessage Text(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body) };

        private static HttpResponseMessage Absent(HttpRequestMessage request) =>
            new(HttpStatusCode.NotFound) { RequestMessage = request };

        public static HttpResponseMessage Moved(string target)
        {
            var response = new HttpResponseMessage(HttpStatusCode.TemporaryRedirect);
            response.Headers.Location = new(target);
            return response;
        }

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Resolved.Enqueue(host);
            return Task.FromResult<IPAddress[]>([IPAddress.Parse(Addresses.GetValueOrDefault(host, "203.0.113.10"))]);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requests.Enqueue(new(url, request.Headers.Authorization?.ToString(), request.Headers.Contains("Cookie")));
            return Task.FromResult(Answers.GetValueOrDefault(url, Absent)(request));
        }
    }
}
