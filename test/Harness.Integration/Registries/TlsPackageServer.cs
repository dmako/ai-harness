using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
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
    private readonly X509Certificate2 _root;
    private readonly X509Certificate2 _certificate;
    private readonly bool _silent;
    private readonly Task _serving;
    private int _requests;

    /// <param name="name">The host name the certificate is for: null for the loopback address the server is at.</param>
    /// <param name="expired">The certificate's last day was yesterday.</param>
    /// <param name="silent">Never answers a request.</param>
    public TlsPackageServer(string? name = null, bool expired = false, bool silent = false)
    {
        _silent = silent;
        var now = DateTimeOffset.UtcNow;
        using var rootKey = RSA.Create(2048);
        var root = Request("CN=" + Issuer, rootKey);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        root.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var signing = root.CreateSelfSigned(now.AddDays(-30), now.AddDays(30));
        _root = X509CertificateLoader.LoadCertificate(signing.Export(X509ContentType.Cert));

        using var key = RSA.Create(2048);
        var leaf = Request("CN=" + (name ?? "loopback"), key);
        var names = new SubjectAlternativeNameBuilder();
        if (name is null)
        {
            names.AddIpAddress(IPAddress.Loopback);
        }
        else
        {
            names.AddDnsName(name);
        }

        leaf.CertificateExtensions.Add(names.Build());
        leaf.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        Expires = now.AddDays(expired ? -1 : 10);
        using var issued = leaf.Create(signing, now.AddDays(-10), Expires, RandomNumberGenerator.GetBytes(8));
        using var keyed = issued.CopyWithPrivateKey(key);

        // SChannel cannot serve with an ephemeral key: load it as PKCS#12
        _certificate = X509CertificateLoader.LoadPkcs12(keyed.Export(X509ContentType.Pkcs12), null);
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
        _listener.Stop();
        await _serving;
        _listener.Dispose();
        _stop.Dispose();
        _certificate.Dispose();
        _root.Dispose();
    }

    private static CertificateRequest Request(string subject, RSA key) =>
        new(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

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
                new SslServerAuthenticationOptions { ServerCertificate = _certificate },
                _stop.Token
            );
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(_stop.Token) is not { } line)
            {
                return;
            }

            Interlocked.Increment(ref _requests);
            while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 })
            {
                // the headers say nothing the answer depends on
            }

            if (_silent)
            {
                await Task.Delay(Timeout.Infinite, _stop.Token);
            }

            var body = Encoding.UTF8.GetBytes(Body(line.Split(' ')[1]));
            await stream.WriteAsync(
                Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"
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
            "/left-pad" => """{"name":"left-pad","dist-tags":{"latest":"1.3.0"},"versions":{"1.0.0":{},"1.3.0":{}}}""",
            _ => "{}",
        };
}
