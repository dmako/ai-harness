using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Xunit;

namespace Harness.Integration.Registries;

/// <summary>
/// Why a package source cannot be read (TASK-0292), for NuGet and npm against real sockets on the loopback address: a
/// refused certificate with the reason the platform gave, and each way a connection fails with its own message and
/// fix, the same from a lookup, harness doctor's checks and package_api. Certificates are made in memory and no trust
/// store is changed; names are never asked of a DNS server.
/// </summary>
public sealed class PackageSourceProblemTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "harness-src-" + Guid.NewGuid().ToString("N"));

    public PackageSourceProblemTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Global => Path.Combine(_root, "global", "config.toml");

    private static string TrustStore
    {
        get
        {
            if (OperatingSystem.IsWindows())
            {
                return "Windows trust store";
            }

            return OperatingSystem.IsMacOS() ? "macOS trust store" : "system trust store";
        }
    }

    private static HttpClient Client(bool npm, SocketsHttpHandler handler) =>
        npm ? NpmRegistry.Create(handler) : NuGetFeed.Create(handler);

    private NuGetSettings NuGet(string url)
    {
        File.WriteAllText(
            Path.Combine(_root, "nuget.config"),
            $"""
            <configuration>
              <packageSources><clear /><add key="feed" value="{url}index.json" /></packageSources>
              <packageSourceMapping><clear /></packageSourceMapping>
            </configuration>
            """
        );
        return NuGetSettings.Load(_root, "");
    }

    private static NpmSettings Npm(string url) =>
        NpmSettings.Parse("registry=" + url, new Dictionary<string, string>());

    /// <summary>
    /// The one problem reading the source gives, asserted equal from a lookup and from harness doctor's check. A null
    /// handler reads through the process's own client, as harness does.
    /// </summary>
    private async Task<PackageSourceProblem> ProblemAsync(
        bool npm,
        string url,
        SocketsHttpHandler? handler = null,
        TimeSpan? timeout = null
    )
    {
        using var http = handler is null ? null : Client(npm, handler);
        if (http is not null && timeout is { } wait)
        {
            http.Timeout = wait;
        }

        PackageLookup lookup;
        IReadOnlyList<PackageSourceProblem> check;
        Infrastructure.Projects.HealthCheck health;
        if (npm)
        {
            var metadata = NpmMetadata.For(Global, http);
            lookup = await metadata.LookupAsync(Npm(url), [("left-pad", "1.0.0")], PackageLookupMode.Network, Token);
            var states = await metadata.CheckRegistriesAsync(Npm(url), Token);
            check = [.. states.Select(state => state.Problem).OfType<PackageSourceProblem>()];
            health = NpmRegistriesCheck.Health(states, []);
        }
        else
        {
            var metadata = PackageMetadata.For(Global, http);
            lookup = await metadata.LookupAsync(NuGet(url), [("Acme", "1.0.0")], PackageLookupMode.Network, Token);
            check = await metadata.CheckSourcesAsync(NuGet(url), Token);
            health = PackageSourcesCheck.Health(["feed"], check);
        }

        var problem = lookup.Problems.Should().ContainSingle().Subject;
        check.Should().Equal(problem);
        health.Level.Should().Be("warn");
        health.Detail.Should().Contain(problem.Text);
        health.Fix.Should().Be(problem.Fix);
        lookup.Packages.Should().BeEmpty();
        problem.Label.Should().Be(npm ? $"{url} (registry)" : $"feed ({url}index.json)");
        problem.Explanation.Should().NotContain("inner exception");
        return problem;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateFromAnUntrustedRootSaysSoAndNamesTheTrustStore(bool npm)
    {
        await using var server = new TlsPackageServer();

        // the process's own client, with the trust stores of this computer
        var problem = await ProblemAsync(npm, server.Url);

        problem.Kind.Should().Be("tls");
        problem
            .Reason.Should()
            .Be(
                "TLS failed, the certificate's issuer is not trusted: 127.0.0.1 presents a certificate issued by "
                    + $"\"{TlsPackageServer.Issuer}\", which is not in this computer's trust store"
            );
        problem.Fix.Should().Contain(TrustStore).And.NotContain("proxy");
        server.Requests.Should().Be(0, "nothing is sent over a connection whose certificate was refused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PackageApiGivesTheReasonAndTheFixOfAnUntrustedRoot(bool npm)
    {
        await using var server = new TlsPackageServer();
        var problem = await ProblemAsync(npm, server.Url);
        await File.WriteAllTextAsync(Path.Combine(_root, ".npmrc"), "registry=" + server.Url, Token);
        await File.WriteAllTextAsync(Path.Combine(_root, "package.json"), "{}", Token);
        await using IProvider provider = npm
            ? new NpmPackageProvider(
                "npm",
                _root,
                new(Global, UserFile: "", GlobalFile: "", Environment: new Dictionary<string, string>())
            )
            : new NuGetPackageProvider("nuget", _root, new(Global, UserNuGetFile: ""));

        var info = await provider.ExecuteAsync(new(Capabilities.PackageInfo, Package: "left-pad"), Token);
        var search = await provider.ExecuteAsync(new(Capabilities.PackageSearch, "left-pad"), Token);

        info.Error!.Message.Should().Contain(problem.Explanation);
        (search.Error?.Message ?? search.Text).Should().Contain(problem.Explanation);
        server.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateForAnotherHostNamesBoth(bool npm)
    {
        await using var server = new TlsPackageServer(name: "packages.other.test");

        using var handler = server.Trusting();
        var problem = await ProblemAsync(npm, $"https://localhost:{server.Port}/", handler);

        problem.Kind.Should().Be("tls");
        problem.Reason.Should().Be("TLS failed, the certificate is for packages.other.test, not for localhost");
        problem.Fix.Should().Contain("use the host name the certificate is for");
        server.Requests.Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExpiredCertificateSaysWhen(bool npm)
    {
        await using var server = new TlsPackageServer(expired: true);

        using var handler = server.Trusting();
        var problem = await ProblemAsync(npm, server.Url, handler);

        problem.Kind.Should().Be("tls");
        problem
            .Reason.Should()
            .Be($"TLS failed, the certificate of 127.0.0.1 expired on {server.Expires.UtcDateTime:yyyy-MM-dd}");
        problem.Fix.Should().Contain("renew the certificate").And.Contain("clock");
        server.Requests.Should().Be(0);
    }

    [Fact]
    public async Task ACertificateWithSeveralFaultsGivesEachWithItsFix()
    {
        await using var server = new TlsPackageServer(name: "packages.other.test", expired: true);

        var problem = await ProblemAsync(true, server.Url);

        problem
            .Reason.Should()
            .Contain("issuer is not trusted")
            .And.Contain("expired on")
            .And.Contain("not for 127.0.0.1");
        problem.Fix.Should().Contain(TrustStore).And.Contain("renew").And.Contain("use the host name");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACertificateThePlatformAcceptsIsRead(bool npm)
    {
        await using var server = new TlsPackageServer();
        using var handler = server.Trusting();
        using var http = Client(npm, handler);

        var lookup = npm
            ? await NpmMetadata
                .For(Global, http)
                .LookupAsync(Npm(server.Url), [("left-pad", "1.0.0")], PackageLookupMode.Network, Token)
            : await PackageMetadata
                .For(Global, http)
                .LookupAsync(NuGet(server.Url), [("Acme", "1.0.0")], PackageLookupMode.Network, Token);

        lookup.Problems.Should().BeEmpty();
        lookup.Packages.Values.Should().ContainSingle().Which.Latest.Should().Be("1.3.0");
    }

    /// <summary>The validation callback only ever repeats the platform's decision.</summary>
    [Fact]
    public void TheValidationCallbackAcceptsOnlyWhatThePlatformAccepted()
    {
        using var handler = new SocketsHttpHandler();
        var defaults = PackageConnection.Configure(handler);
        var validate = defaults.SslOptions.RemoteCertificateValidationCallback!;

        validate(this, null, null, SslPolicyErrors.None).Should().BeTrue();
        for (var errors = 1; errors <= 7; errors++)
        {
            FluentActions
                .Invoking(() => validate(this, null, null, (SslPolicyErrors)errors))
                .Should()
                .Throw<CertificateRefusedException>($"{(SslPolicyErrors)errors} was refused");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ANameThatCannotBeResolvedSaysSo(bool npm)
    {
        // the resolver's answer for an unknown name, without asking one
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = (_, _) => throw new SocketException((int)SocketError.HostNotFound),
        };

        var problem = await ProblemAsync(npm, "https://packages.absent.test/", handler);

        problem.Reason.Should().Be("unreachable, the host name packages.absent.test cannot be resolved");
        problem.Fix.Should().Contain("DNS").And.Contain(npm ? "registry is set in" : "'feed' is set in");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedConnectionNamesThePort(bool npm)
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        using var handler = new SocketsHttpHandler { UseProxy = false };
        var problem = await ProblemAsync(npm, $"https://127.0.0.1:{port}/", handler);

        problem.Reason.Should().Be($"unreachable, 127.0.0.1:{port} refused the connection");
        problem.Fix.Should().Contain("check the port");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AServerThatDoesNotAnswerIsATimeout(bool npm)
    {
        await using var server = new TlsPackageServer(silent: true);

        using var handler = server.Trusting();
        var problem = await ProblemAsync(npm, server.Url, handler, TimeSpan.FromSeconds(1.5));

        problem.Reason.Should().Be($"unreachable, 127.0.0.1:{server.Port} did not answer within 1.5 s");
        problem.Fix.Should().Contain("try again");
        server.Requests.Should().BePositive();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionThatNeverOpensIsToldApartFromASlowAnswer(bool npm)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(200),
            ConnectCallback = async (_, token) =>
            {
                await Task.Delay(Timeout.Infinite, token);
                return Stream.Null;
            },
        };

        var problem = await ProblemAsync(npm, "https://packages.silent.test/", handler);

        problem.Reason.Should().Be("unreachable, no connection to packages.silent.test:443 in time");
        problem.Fix.Should().Contain("firewall");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AProxyThatRefusesIsNamedWithoutItsPassword(bool npm)
    {
        await using var proxy = new RefusingProxy();
        using var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"http://build:pr0xy-secret@127.0.0.1:{proxy.Port}"),
            UseProxy = true,
        };

        var problem = await ProblemAsync(npm, "https://packages.behind.test/", handler);

        problem.Kind.Should().Be("unreachable");
        problem.Reason.Should().Contain("the proxy").And.Contain("packages.behind.test:443");
        problem.Fix.Should().Contain("HTTPS_PROXY").And.Contain("NO_PROXY");
        problem.Explanation.Should().NotContain("pr0xy-secret");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoMessageHoldsACredentialOfTheUrlOrTheConfiguration(bool npm)
    {
        await using var server = new TlsPackageServer();
        var address = $"127.0.0.1:{server.Port}";
        const string Path = "F/acme/auth/path-t0ken/api/";
        List<PackageSourceProblem> problems = [];
        if (npm)
        {
            var settings = NpmSettings.Parse(
                $"registry=https://{address}/{Path}?key=query-t0ken\n//{address}/:_authToken=npm-t0ken\n",
                new Dictionary<string, string>()
            );
            var states = await NpmMetadata.For(Global).CheckRegistriesAsync(settings, Token);
            problems.AddRange(states.Select(state => state.Problem!));
        }
        else
        {
            var settings = NuGet($"https://user:pass-t0ken@{address}/{Path}index.json?key=query-t0ken&amp;x=");
            problems.AddRange(await PackageMetadata.For(Global).CheckSourcesAsync(settings, Token));
        }

        var problem = problems.Should().ContainSingle().Subject;
        problem.Kind.Should().Be("tls");
        problem.Location.Should().StartWith($"https://{address}/F/acme/auth/…/api/");
        (problem.Explanation + problem.Location).Should().NotContain("t0ken").And.NotContain("user:");
    }

    /// <summary>A proxy on a loopback port that answers every CONNECT with 403.</summary>
    private sealed class RefusingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _serving;

        public RefusingProxy()
        {
            _listener.Start();
            _serving = RefuseAsync(_listener, _stop.Token);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _serving;
            _listener.Dispose();
            _stop.Dispose();
        }

        private static async Task RefuseAsync(TcpListener listener, CancellationToken token)
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(token);
                    using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, leaveOpen: true);
                    while (await reader.ReadLineAsync(token) is { Length: > 0 })
                    {
                        // CONNECT and its headers
                    }

                    await client
                        .GetStream()
                        .WriteAsync(
                            "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(),
                            token
                        );
                }
            }
            catch (OperationCanceledException)
            {
                // the test is over
            }
        }
    }
}
