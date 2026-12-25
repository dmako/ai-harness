using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>Downloading charts over real connections (TASK-0304): certificates, a registry's login, and what is sent.</summary>
public sealed class HelmDownloadServerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("harness-chart-server-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HelmChartCache Cache => new(Path.Combine(_root, "cache"));

    private AnalysisRepository Chart(string repository)
    {
        Directory.CreateDirectory(Path.Combine(_root, "repository", "templates"));
        File.WriteAllText(
            Path.Combine(_root, "repository", "Chart.yaml"),
            $"name: app\nversion: 1.0.0\ndependencies:\n- name: library\n  version: 1.4.x\n  repository: {repository}\n"
        );
        File.WriteAllText(
            Path.Combine(_root, "repository", "templates", "a.yaml"),
            "at: {{ include \"library.at\" . }}"
        );
        return new(Path.Combine(_root, "repository"), ["Chart.yaml", "templates/a.yaml"]);
    }

    [Fact]
    public async Task ACertificateThatIsNotTrustedIsRefusedInTheWordsOfThePackageSources()
    {
        using var authority = new TestAuthority();
        await using var server = new ChartServer(authority);
        ChartFiles.Repository(server, "/charts", "library", "1.4.0");
        var repository = Chart(server.Url + "/charts");

        // the client the product uses, with its own certificate checks
        var result = await new HelmChartDownloader(Cache).DownloadAsync(repository, new(""), [server.Host], Token);

        var problem = result.Report.Dependencies.Should().ContainSingle().Which.Problem!;
        problem.Kind.Should().Be("tls");
        problem.Reason.Should().StartWith("TLS failed, the certificate's issuer is not trusted: 127.0.0.1");
        problem.Fix.Should().Contain("trust store");
        server.Requests.Should().BeEmpty("no request goes over a connection that is not trusted");
        Directory.Exists(Cache.Directory).Should().BeFalse();
    }

    [Fact]
    public async Task ARegistrysChartFillsTheCacheAndTheNextRenderUsesIt()
    {
        using var authority = new TestAuthority();
        await using var server = new ChartServer(authority);
        await using var store = new ChartServer(authority);
        var archive = ChartFiles.Pack("library", "1.4.0");
        var digest = HelmChartCache.DigestOf(archive);
        const string Api = "/v2/team/charts/library/";
        server.Serve(Api + "tags/list?n=1000", """{"tags":["1.3.0","1.4.0","1.5.0"]}""");
        server.Serve(
            Api + "manifests/1.4.0",
            """{"layers":[{"mediaType":"application/vnd.cncf.helm.chart.content.v1.tar+gzip","digest":"sha256:"""
                + digest
                + "\"}]}"
        );
        server.Serve(Api + "blobs/sha256:" + digest, "", $"307 Temporary Redirect\r\nLocation: {store.Url}/blob");
        store.Serve("/blob", archive);
        var repository = Chart($"oci://{server.Host}/team/charts");
        using var http = Trusting(authority);

        var result = await new HelmChartDownloader(Cache, http).DownloadAsync(
            repository,
            new(""),
            [server.Host],
            Token
        );

        result.Report.Dependencies[0].Problem.Should().BeNull();
        result.Downloaded.Should().Equal("library 1.4.0");
        var asked = server.Requests.Count;
        var request = new HelmDependencyReader(Cache).Supply(repository, new(""), Token);
        var rendered = await new HelmRenderer().RenderAsync(repository, request, Token);
        rendered.Manifests.Should().ContainSingle().Which.Text.Should().Contain("at: 1.4.0");
        server.Requests.Should().HaveCount(asked);
    }

    [Fact]
    public async Task AnArchiveIsCheckedAsItWasSentAndNothingOfTheUserIsSent()
    {
        await using var server = new ChartServer();
        ChartFiles.Repository(server, "/charts", "library", "1.4.0");

        // web servers often call a .tgz an encoding of a .tar
        server.Answers["/charts/library-1.4.0.tgz"] = server.Answers["/charts/library-1.4.0.tgz"] with
        {
            Head = "200 OK\r\nContent-Encoding: gzip\r\nSet-Cookie: seen=1",
        };
        var repository = Chart(server.Url + "/charts");

        var result = await new HelmChartDownloader(Cache).DownloadAsync(repository, new(""), [server.Host], Token);

        result.Downloaded.Should().Equal("library 1.4.0");
        server.Requests.Should().HaveCount(2);
        foreach (var request in server.Requests)
        {
            request
                .Split('\n')
                .Skip(1)
                .Select(line => line.Split(':')[0])
                .Should()
                .BeSubsetOf(["Host", "User-Agent", "Connection", "traceparent", "Request-Id"]);
            request.Should().Contain("User-Agent: harness");
        }
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The client owns it."
    )]
    private static HttpClient Trusting(TestAuthority authority) =>
        NpmRegistry.Create(
            new SocketsHttpHandler
            {
                UseProxy = false,
                SslOptions = new()
                {
                    CertificateChainPolicy = new()
                    {
                        TrustMode = X509ChainTrustMode.CustomRootTrust,
                        CustomTrustStore = { authority.Certificate },
                        RevocationMode = X509RevocationMode.NoCheck,
                    },
                },
            }
        );
}
