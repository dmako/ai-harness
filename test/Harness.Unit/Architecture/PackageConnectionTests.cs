using System.Net.Sockets;
using AwesomeAssertions;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Xunit;

namespace Harness.Unit.Architecture;

/// <summary>
/// What a failed connection to a package source is called (TASK-0292), where a real one cannot be made in a test: the
/// fix for each system, a proxy taken from the environment, and texts of .NET that must not be repeated.
/// </summary>
public sealed class PackageConnectionTests
{
    private static readonly Uri Source = new("https://packages.test/v3/index.json");
    private static readonly Uri Proxy = new("http://build:pr0xy-secret@proxy.test:8080/");
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [Theory]
    [InlineData("Windows", "Windows trust store", "certutil -addstore Root")]
    [InlineData("Linux", "system trust store", "update-ca-certificates")]
    [InlineData("Linux", "system trust store", "update-ca-trust")]
    [InlineData("MacOS", "macOS trust store", "security add-trusted-cert")]
    public void TheFixOfAnUntrustedRootFitsTheSystem(string system, string store, string command)
    {
        var systems = Enum.GetValues<TrustStoreSystem>();
        var refusal = new CertificateRefusal(CertificateFault.Untrusted, "packages.test") { Name = "Acme Root" };

        var fix = refusal.Fix("packages.test", Enum.Parse<TrustStoreSystem>(system));

        fix.Should().Contain(store).And.Contain(command);
        systems.Select(other => refusal.Fix("packages.test", other)).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void TheFixOfAnUntrustedRootNamesCafileForAnNpmRegistryAlone()
    {
        var refusal = new CertificateRefusal(CertificateFault.Untrusted, "packages.test") { Name = "Acme Root" };

        refusal.Fix("packages.test").Should().Contain("trust store").And.NotContain("cafile");
        foreach (var system in Enum.GetValues<TrustStoreSystem>())
        {
            refusal
                .Fix("packages.test", system, "packages.test:8443")
                .Should()
                .StartWith(refusal.Fix("packages.test", system))
                .And.Contain("cafile=<ca.pem>")
                .And.Contain("//packages.test:8443/:cafile=<ca.pem>");
        }

        (refusal with { BesideAuthorities = true })
            .Fix("packages.test", TrustStoreSystem.Linux, "packages.test")
            .Should()
            .Contain("trust store")
            .And.Contain("add it to the PEM file that cafile names");
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, SocketError.HostNotFound, "the host name proxy.test cannot be")]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionRefused, "the proxy proxy.test:8080 refused")]
    [InlineData(HttpRequestError.ConnectionError, SocketError.TimedOut, "no connection to the proxy proxy.test:8080")]
    [InlineData(HttpRequestError.ConnectionError, SocketError.NetworkUnreachable, "no network route to the proxy")]
    [InlineData(HttpRequestError.ProxyTunnelError, SocketError.Success, "the proxy proxy.test:8080 did not let")]
    public void AFailureOfTheProxyNamesTheProxyAndNotItsPassword(
        HttpRequestError kind,
        SocketError socket,
        string expected
    )
    {
        var error = new HttpRequestException(
            kind,
            $"The proxy tunnel request to proxy '{Proxy.OriginalString}' failed",
            new SocketException((int)socket)
        );

        var failure = PackageConnection.Explain(error, Source, Wait, Proxy);

        failure.Kind.Should().Be("unreachable");
        failure.Message.Should().Contain(expected);
        failure.Fix.Should().Contain("HTTPS_PROXY");
        (failure.Message + failure.Fix).Should().NotContain("pr0xy-secret").And.NotContain("build:");
    }

    [Theory]
    [InlineData(HttpRequestError.SecureConnectionError, "tls", "the TLS handshake with packages.test:443 failed")]
    [InlineData(HttpRequestError.ResponseEnded, "unreachable", "closed the connection before its answer was complete")]
    [InlineData(HttpRequestError.Unknown, "unreachable", "the connection to packages.test:443 failed")]
    public void NoTextOfTheExceptionIsRepeated(HttpRequestError error, string kind, string expected)
    {
        var failure = PackageConnection.Explain(
            new HttpRequestException(error, "The SSL connection could not be established, see inner exception."),
            Source,
            Wait,
            null
        );

        failure.Kind.Should().Be(kind);
        failure.Message.Should().Contain(expected).And.NotContain("inner exception");
        failure.Fix.Should().NotBeEmpty().And.NotContain("inner exception");
    }

    [Theory]
    [InlineData(HttpRequestError.ConnectionError, SocketError.HostUnreachable, "no network route to packages.test:443")]
    [InlineData(HttpRequestError.ConnectionError, SocketError.NetworkDown, "no network route to packages.test:443")]
    [InlineData(
        HttpRequestError.ResponseEnded,
        SocketError.ConnectionRefused,
        "packages.test:443 refused the connection"
    )]
    [InlineData(HttpRequestError.ConnectionError, SocketError.ConnectionReset, "failed (ConnectionReset)")]
    [InlineData(HttpRequestError.ConnectionError, null, "failed (ConnectionError)")]
    [InlineData(HttpRequestError.Unknown, null, "the connection to packages.test:443 failed")]
    public void ADirectFailureNamesTheServerAndItsCause(HttpRequestError kind, SocketError? socket, string expected)
    {
        var error = new HttpRequestException(
            kind,
            "failed",
            socket is { } code ? new SocketException((int)code) : null
        );

        var failure = PackageConnection.Explain(error, Source, Wait, null);

        failure.Kind.Should().Be("unreachable");
        failure.Message.Should().EndWith(expected);
        failure.Fix.Should().NotContain("HTTPS_PROXY");
    }

    [Theory]
    [InlineData("https://user:secret@h.test/v3/index.json?token=secret#secret", "https://h.test/v3/index.json")]
    [InlineData(
        "https://h.test/F/feed/auth/secret/api/v3/index.json",
        "https://h.test/F/feed/auth/…/api/v3/index.json"
    )]
    [InlineData("https://h.test:8443/npm/", "https://h.test:8443/npm/")]
    [InlineData("My Feed", "My Feed")]
    public void AUrlIsShownWithoutItsSecrets(string location, string shown) =>
        PackageSourceProblem.Shown(location).Should().Be(shown);
}
