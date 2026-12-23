using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Harness.Integration.Registries;

/// <summary>
/// An HTTPS package source on a loopback port (TASK-0292), answering as a NuGet V3 feed and an npm registry at once.
/// Its certificate comes from a CA made in memory for the test, which no trust store holds: a client trusts it only
/// through <see cref="Trusting"/>.
/// </summary>
internal sealed class TlsPackageServer : IAsyncDisposable
{
    public const string Issuer = "Harness Test Root CA";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly TestAuthority? _own;
    private readonly X509Certificate2 _root;
    private readonly X509Certificate2 _certificate;
    private readonly SslStreamCertificateContext _context;
    private readonly bool _silent;
    private readonly bool _clientCertificate;
    private readonly string? _redirect;
    private readonly Task _serving;
    private int _requests;

    /// <param name="name">The host name the certificate is for: null for the loopback address the server is at.</param>
    /// <param name="expired">The certificate's last day was yesterday.</param>
    /// <param name="silent">Never answers a request.</param>
    /// <param name="authority">The CA issuing the certificate: null for one of the server's own.</param>
    /// <param name="certificate">The certificate to serve with instead of an issued one; the server disposes of it.</param>
    /// <param name="intermediate">The certificate of an intermediate CA to send along.</param>
    /// <param name="clientCertificate">Only answers a client that presents a certificate.</param>
    /// <param name="redirect">Answers every request with a redirect to the same path below this URL.</param>
    public TlsPackageServer(
        string? name = null,
        bool expired = false,
        bool silent = false,
        TestAuthority? authority = null,
        X509Certificate2? certificate = null,
        X509Certificate2? intermediate = null,
        bool clientCertificate = false,
        string? redirect = null
    )
    {
        _silent = silent;
        _clientCertificate = clientCertificate;
        _redirect = redirect;
        _own = authority is null ? new() : null;
        var issuer = authority ?? _own!;
        _root = issuer.Certificate;
        Expires = DateTimeOffset.UtcNow.AddDays(expired ? -1 : 10);
        _certificate = certificate ?? issuer.Issue(name, Expires);
        _context = SslStreamCertificateContext.Create(
            _certificate,
            intermediate is null ? null : [intermediate],
            offline: true
        );
        _listener.Start();
        _serving = ServeAsync();
    }

    public DateTimeOffset Expires { get; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>By address: Windows takes seconds to try localhost's IPv6 address first.</summary>
    public string Url => $"https://127.0.0.1:{Port}/";

    /// <summary>Requests received inside an accepted TLS connection.</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>A handler whose platform validation trusts this server's CA beside checking everything else.</summary>
    public SocketsHttpHandler Trusting() =>
        new()
        {
            UseProxy = false,
            SslOptions = new()
            {
                CertificateChainPolicy = new()
                {
                    TrustMode = X509ChainTrustMode.CustomRootTrust,
                    CustomTrustStore = { _root },
                    RevocationMode = X509RevocationMode.NoCheck,
                },
            },
        };

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();

        // the loop ends first: accepting on a stopped listener is an InvalidOperationException
        await _serving;
        _listener.Dispose();
        _stop.Dispose();
        _certificate.Dispose();
        _own?.Dispose();
    }

    private async Task ServeAsync()
    {
        List<Task> clients = [];
        try
        {
            while (true)
            {
                clients.Add(ClientAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // the test is over
        }

        await Task.WhenAll(clients);
    }

    private async Task ClientAsync(TcpClient client)
    {
        using var connection = client;
        await using var stream = new SslStream(client.GetStream());
        try
        {
            await stream.AuthenticateAsServerAsync(
                new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = _context,
                    ClientCertificateRequired = _clientCertificate,

                    // any certificate will do: what matters is that the client presented one
                    RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        !_clientCertificate || certificate is not null,
                },
                _stop.Token
            );
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(_stop.Token) is not { } line)
            {
                return;
            }

            Interlocked.Increment(ref _requests);
            var length = 0;
            while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
            {
                if (header.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    length = int.Parse(header["Content-Length:".Length..], CultureInfo.InvariantCulture);
                }
            }

            if (length > 0)
            {
                // a connection closed with a body unread is reset
                await reader.ReadBlockAsync(new char[length], _stop.Token);
            }

            if (_silent)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }

            var path = line.Split(' ')[1];
            var body = Encoding.UTF8.GetBytes(Body(path));
            var status = _redirect is null ? "200 OK" : $"307 Temporary Redirect\r\nLocation: {_redirect}{path[1..]}";
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
                ),
                _stop.Token
            );
            await stream.WriteAsync(body, _stop.Token);
            await stream.ShutdownAsync();
        }
        catch (Exception error)
            when (error is OperationCanceledException or IOException or AuthenticationException or SocketException)
        {
            // the client refused the certificate, or the test is over
        }
    }

    private string Body(string path) =>
        path switch
        {
            "/index.json" => $$"""{"resources":[{"@id":"{{Url}}flat/","@type":"PackageBaseAddress/3.0.0"}]}""",
            _ when path.StartsWith("/flat/", StringComparison.Ordinal) => """{"versions":["1.0.0","1.3.0"]}""",
            _ when path.StartsWith("/-/v1/search", StringComparison.Ordinal) =>
                """{"objects":[{"package":{"name":"left-pad","version":"1.3.0"}}]}""",
            "/-/npm/v1/security/advisories/bulk" =>
                """{"left-pad":[{"severity":"high","url":"https://advisories.test/1","title":"t","vulnerable_versions":"<1.1.0"}]}""",
            "/left-pad" or "/npm/left-pad" =>
                """{"name":"left-pad","dist-tags":{"latest":"1.3.0"},"versions":{"1.0.0":{},"1.3.0":{}}}""",
            _ => "{}",
        };
}
