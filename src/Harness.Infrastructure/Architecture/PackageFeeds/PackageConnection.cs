using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>
/// The connections package sources are read over (TASK-0292): the one place their HTTP handlers are set up, and what
/// a failed connection means. .NET reports a refused certificate with texts that differ by system and language, so
/// the validation callback records why the platform refused it instead of those texts being read.
/// </summary>
internal static class PackageConnection
{
    /// <summary>How long a connection may take to open: a host that drops packets is told apart from a slow answer.</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The extended key usage a server's certificate needs (id-kp-serverAuth).</summary>
    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    /// <summary>A chain that found no trusted root: what further trust anchors can change.</summary>
    private const X509ChainStatusFlags NoRoot = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;

    /// <summary>
    /// Sets up a handler for package sources: decompressing, connections renewed every five minutes, and a refused
    /// certificate explained. The platform's certificate validation decides, as without the callback.
    /// </summary>
    /// <param name="authorities">
    /// The CAs an npm configuration names, trusted beside the system's store by every connection of this handler
    /// (TASK-0293): npm registry requests alone give any.
    /// </param>
    public static SocketsHttpHandler Configure(SocketsHttpHandler handler, NpmAuthorities? authorities = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        if (handler.ConnectTimeout == Timeout.InfiniteTimeSpan)
        {
            handler.ConnectTimeout = ConnectTimeout;
        }

        handler.SslOptions.RemoteCertificateValidationCallback ??= authorities is null
            ? Validate
            : (sender, certificate, chain, errors) => Validate(sender, certificate, chain, errors, authorities);
        return handler;
    }

    /// <summary>
    /// The platform's own decision: true only when it found no error. A refused certificate ends the handshake with
    /// the exception that says why, which reaches the request's caller as the inner exception.
    /// </summary>
    internal static bool Validate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors
    ) =>
        errors is SslPolicyErrors.None
            ? true
            : throw new CertificateRefusedException(
                Refusals((sender as SslStream)?.TargetHostName ?? "", certificate as X509Certificate2, chain, errors)
            );

    /// <summary>
    /// The platform's own decision first. Only a certificate whose chain it did not accept is looked at again, with
    /// the npm configuration's CAs as the only trust anchors and every other check in place (signatures, dates, basic
    /// constraints, the use as a server); a certificate for another host stays refused whatever its chain.
    /// </summary>
    internal static bool Validate(
        object sender,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        NpmAuthorities authorities
    )
    {
        if (
            certificate is not X509Certificate2 server
            || chain is null
            || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)
            || !errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)
        )
        {
            return Validate(sender, certificate, chain, errors);
        }

        var host = (sender as SslStream)?.TargetHostName ?? "";

        // a certificate this system distrusts by name, or knows to be revoked, is not trusted by a setting
        if ((Status(chain) & (X509ChainStatusFlags.ExplicitDistrust | X509ChainStatusFlags.Revoked)) is not 0)
        {
            throw new CertificateRefusedException(Refusals(host, server, chain, errors));
        }

        X509Certificate2Collection loaded = [];
        try
        {
            using var own = AuthorityChain(server, chain.ChainPolicy, authorities, loaded);
            if (own.Build(server))
            {
                errors &= ~SslPolicyErrors.RemoteCertificateChainErrors;
                return errors is SslPolicyErrors.None
                    ? true
                    : throw new CertificateRefusedException(Refusals(host, server, own, errors));
            }

            // the chain that found its root says what else is wrong; one with a wrong signature only found a CA of the
            // same name
            var rooted = (Status(own) & (NoRoot | X509ChainStatusFlags.NotSignatureValid)) is 0;
            throw new CertificateRefusedException(Refusals(host, server, rooted ? own : chain, errors, asked: true));
        }
        finally
        {
            foreach (var item in loaded)
            {
                item.Dispose();
            }
        }
    }

    /// <summary>
    /// The chain that trusts only the CAs given. An intermediate CA certificate helps to build it without being
    /// trusted, and a certificate that is no CA is an anchor only for the server presenting that very certificate.
    /// </summary>
    /// <param name="platform">The policy of the platform's own chain: its revocation and download settings, and the
    /// certificates the server sent.</param>
    /// <param name="loaded">Gets the certificates to dispose of after the chain.</param>
    private static X509Chain AuthorityChain(
        X509Certificate2 server,
        X509ChainPolicy platform,
        NpmAuthorities authorities,
        X509Certificate2Collection loaded
    )
    {
        var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        policy.VerificationFlags = X509VerificationFlags.NoFlag;
        policy.RevocationMode = platform.RevocationMode;
        policy.RevocationFlag = platform.RevocationFlag;
        policy.UrlRetrievalTimeout = platform.UrlRetrievalTimeout;
        policy.DisableCertificateDownloads = platform.DisableCertificateDownloads;
        policy.ApplicationPolicy.Add(new Oid(ServerAuthentication));
        policy.ExtraStore.AddRange(platform.ExtraStore);
        var presented = server.RawData;
        foreach (
            var anchor in authorities.Roots.Concat(
                authorities.Servers.Where(item => item.AsSpan().SequenceEqual(presented))
            )
        )
        {
            policy.CustomTrustStore.Add(Load(anchor));
        }

        foreach (var intermediate in authorities.Intermediates)
        {
            policy.ExtraStore.Add(Load(intermediate));
        }

        return chain;

        X509Certificate2 Load(byte[] data)
        {
            var certificate = X509CertificateLoader.LoadCertificate(data);
            loaded.Add(certificate);
            return certificate;
        }
    }

    /// <summary>
    /// What a failed request says of its source. No text of the exceptions is used: they may name a proxy with its
    /// password, or only point to an inner exception.
    /// </summary>
    /// <param name="timeout">How long the client waited for an answer.</param>
    /// <param name="npm">An npm registry's request, whose CA may be named in .npmrc.</param>
    public static PackageSourceException Explain(Exception error, Uri url, TimeSpan timeout, bool npm = false) =>
        Explain(error, url, timeout, Proxy(url), npm);

    /// <param name="proxy">The proxy the request went through; null for none.</param>
    internal static PackageSourceException Explain(
        Exception error,
        Uri url,
        TimeSpan timeout,
        Uri? proxy,
        bool npm = false
    )
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(url);
        var chain = Chain(error).ToArray();
        if (chain.OfType<CertificateRefusedException>().FirstOrDefault() is { } refused)
        {
            return Refused(refused.Refusals, url, npm, error);
        }

        var socket = chain.OfType<SocketException>().FirstOrDefault()?.SocketErrorCode;

        // the connection itself could not be opened in time (ConnectTimeout), or no answer came within the client's
        if (chain.Any(item => item is OperationCanceledException or TimeoutException) || socket is SocketError.TimedOut)
        {
            return TimedOut(chain, socket, url, proxy, timeout, error);
        }

        return Broken(chain, socket, url, proxy, error);
    }

    private static PackageSourceException Refused(
        IReadOnlyList<CertificateRefusal> refusals,
        Uri url,
        bool npm,
        Exception error
    ) =>
        new(
            "tls",
            string.Join("; ", refusals.Select(refusal => refusal.Reason(url.IdnHost))),
            string.Join(
                "; ",
                refusals
                    .Select(refusal => refusal.Fix(url.IdnHost, npm ? url.Authority : ""))
                    .Distinct(StringComparer.Ordinal)
            ),
            error
        );

    private static PackageSourceException TimedOut(
        Exception[] chain,
        SocketError? socket,
        Uri url,
        Uri? proxy,
        TimeSpan timeout,
        Exception error
    )
    {
        var server = Address(url);
        var peer = Peer(url, proxy);
        var (detail, fix) =
            IsConnectTimeout(chain) || socket is SocketError.TimedOut
                ? (
                    $"no connection to {peer} in time",
                    "check the network, VPN or firewall between this computer and " + peer + Proxied(proxy)
                )
                : (
                    $"{server} did not answer within {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s",
                    $"try again, and check that {server} is up and the network, VPN or proxy lets its answers through"
                );
        return new("unreachable", detail, fix, error) { TimedOut = true };
    }

    /// <summary>A connection that failed for another reason than time: the proxy, the name, TLS or the network.</summary>
    private static PackageSourceException Broken(
        Exception[] chain,
        SocketError? socket,
        Uri url,
        Uri? proxy,
        Exception error
    )
    {
        var kind = KindOf(chain);
        if (kind is HttpRequestError.ProxyTunnelError)
        {
            var status = chain.OfType<HttpRequestException>().FirstOrDefault(item => item.StatusCode is not null);
            return ProxyRefused(url, proxy, status?.StatusCode, error);
        }

        if (
            kind is HttpRequestError.NameResolutionError
            || socket is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain
        )
        {
            return Unreachable(
                $"the host name {(proxy ?? url).IdnHost} cannot be resolved",
                "check the spelling of the host name and the DNS; an internal name may need the VPN" + Proxied(proxy),
                error
            );
        }

        if (kind is HttpRequestError.SecureConnectionError)
        {
            var server = Address(url);
            return new(
                "tls",
                $"the TLS handshake with {server} failed",
                $"check that {server} serves https, that it offers a TLS version this computer accepts, and whether "
                    + "it asks for a client certificate",
                error
            );
        }

        return NoConnection(kind, socket, url, proxy, error);
    }

    private static PackageSourceException NoConnection(
        HttpRequestError kind,
        SocketError? socket,
        Uri url,
        Uri? proxy,
        Exception error
    )
    {
        var peer = Peer(url, proxy);
        var code = socket?.ToString() ?? (kind is HttpRequestError.Unknown ? "" : kind.ToString());
        return socket switch
        {
            SocketError.ConnectionRefused => Unreachable(
                $"{peer} refused the connection",
                "check the port, and that the server is running" + Proxied(proxy),
                error
            ),
            SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => Unreachable(
                $"there is no network route to {peer}",
                "check the network or VPN connection" + Proxied(proxy),
                error
            ),
            _ when kind is HttpRequestError.ResponseEnded => Unreachable(
                $"{Address(url)} closed the connection before its answer was complete",
                "try again, and check the network or proxy",
                error
            ),
            _ => Unreachable(
                $"the connection to {peer} failed" + (code.Length > 0 ? $" ({code})" : ""),
                "check the network or proxy",
                error
            ),
        };
    }

    /// <summary>The first cause .NET names, the outermost exception first.</summary>
    private static HttpRequestError KindOf(Exception[] chain) =>
        chain
            .Select(item =>
                item switch
                {
                    HttpRequestException request => request.HttpRequestError,
                    HttpIOException io => io.HttpRequestError,
                    _ => (HttpRequestError?)null,
                }
            )
            .FirstOrDefault(item => item is not null and not HttpRequestError.Unknown)
        ?? HttpRequestError.Unknown;

    /// <summary>What the connection was opened to: the proxy, when there is one.</summary>
    private static string Peer(Uri url, Uri? proxy) => proxy is null ? Address(url) : "the proxy " + Address(proxy);

    private static string Proxied(Uri? proxy) =>
        proxy is null ? "" : "; the proxy comes from HTTPS_PROXY or HTTP_PROXY, or the system's settings";

    private static PackageSourceException Unreachable(string detail, string fix, Exception error) =>
        new("unreachable", detail, fix, error);

    /// <summary>
    /// What an answer that is neither a success nor a missing document says: a proxy that wants credentials, or the
    /// server's status.
    /// </summary>
    public static PackageSourceException Answered(HttpResponseMessage response, Uri url)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(url);
        return response.StatusCode is HttpStatusCode.ProxyAuthenticationRequired
            ? ProxyRefused(url, Proxy(url), response.StatusCode, null)
            : new(
                "unreachable",
                $"{Address(url)} answered {Status(response)}",
                "try again later, or ask whoever runs " + Address(url)
            );
    }

    /// <summary>An answer's status as text: "503 Service Unavailable".</summary>
    public static string Status(HttpResponseMessage response) =>
        (((int)response.StatusCode).ToString(CultureInfo.InvariantCulture) + " " + response.ReasonPhrase).TrimEnd();

    private static PackageSourceException ProxyRefused(Uri url, Uri? proxy, HttpStatusCode? status, Exception? error) =>
        new(
            "unreachable",
            (proxy is null ? "the proxy" : "the proxy " + Address(proxy))
                + $" did not let the connection to {Address(url)} through"
                + (status is { } code ? $" ({(int)code})" : ""),
            "check the proxy in HTTPS_PROXY or HTTP_PROXY, or in the system's settings, and the credentials it wants; "
                + $"when {url.IdnHost} is reached without a proxy, add it to NO_PROXY",
            error
        );

    /// <summary>The proxy this process sends a request for a URL through; null for none.</summary>
    private static Uri? Proxy(Uri url) =>
        !HttpClient.DefaultProxy.IsBypassed(url) && HttpClient.DefaultProxy.GetProxy(url) is { } proxy && proxy != url
            ? proxy
            : null;

    /// <summary>host:port: never a URL's user or path.</summary>
    private static string Address(Uri url) =>
        (url.HostNameType is UriHostNameType.IPv6 ? url.Host : url.IdnHost)
        + ":"
        + url.Port.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// A connection that ran into ConnectTimeout ends with a TimeoutException; the client's own timeout has the
    /// cancelled request inside its TimeoutException.
    /// </summary>
    private static bool IsConnectTimeout(Exception[] chain) =>
        Array.FindIndex(chain, item => item is TimeoutException) is >= 0 and var at
        && !chain.Skip(at + 1).Any(item => item is OperationCanceledException);

    private static IEnumerable<Exception> Chain(Exception error)
    {
        for (var item = error; item is not null; item = item.InnerException)
        {
            yield return item;
        }
    }

    /// <summary>Every fault a chain and its certificates have.</summary>
    private static X509ChainStatusFlags Status(X509Chain? chain) =>
        (chain?.ChainStatus ?? [])
            .Concat(
                (chain?.ChainElements ?? Enumerable.Empty<X509ChainElement>()).SelectMany(element =>
                    element.ChainElementStatus
                )
            )
            .Aggregate(X509ChainStatusFlags.NoError, (all, item) => all | item.Status);

    /// <summary>Why the platform refused a certificate, each reason with its fix: the issuer first, then the name and the dates.</summary>
    /// <param name="asked">The CAs of an npm configuration were asked too.</param>
    private static List<CertificateRefusal> Refusals(
        string host,
        X509Certificate2? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        bool asked = false
    )
    {
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            return [new(CertificateFault.Missing, host)];
        }

        List<CertificateRefusal> found = [];
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            var elements = chain?.ChainElements.ToArray() ?? [];
            var status = Status(chain);
            if ((status & NoRoot) is not 0)
            {
                var last = elements.Length > 0 ? elements[^1].Certificate : certificate;
                found.Add(
                    new(CertificateFault.Untrusted, host)
                    {
                        Name = Clean(last.GetNameInfo(X509NameType.SimpleName, forIssuer: true)),
                        BesideAuthorities = asked,
                        Incomplete = !status.HasFlag(X509ChainStatusFlags.UntrustedRoot),
                        SelfSigned = certificate
                            .SubjectName.RawData.AsSpan()
                            .SequenceEqual(certificate.IssuerName.RawData),
                    }
                );
            }

            var now = DateTime.UtcNow;
            var dated = elements
                .Select(element => element.Certificate)
                .Prepend(certificate)
                .FirstOrDefault(item =>
                    item.NotAfter.ToUniversalTime() < now || item.NotBefore.ToUniversalTime() > now
                );
            if (dated is not null)
            {
                var expired = dated.NotAfter.ToUniversalTime() < now;
                found.Add(
                    new(expired ? CertificateFault.Expired : CertificateFault.NotYetValid, host)
                    {
                        Name = dated.Equals(certificate)
                            ? ""
                            : Clean(dated.GetNameInfo(X509NameType.SimpleName, forIssuer: false)),
                        Date = expired ? dated.NotAfter : dated.NotBefore,
                    }
                );
            }

            if (status.HasFlag(X509ChainStatusFlags.Revoked))
            {
                found.Add(new(CertificateFault.Revoked, host));
            }

            if (found.Count is 0)
            {
                found.Add(new(CertificateFault.Other, host) { Name = status.ToString() });
            }
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            found.Add(new(CertificateFault.OtherName, host) { Name = Names(certificate) });
        }

        return found;
    }

    /// <summary>The host names a certificate is for: three at most, its subject when it lists none.</summary>
    private static string Names(X509Certificate2 certificate)
    {
        string[] names = [];
        try
        {
            names =
            [
                .. certificate
                    .Extensions.OfType<X509SubjectAlternativeNameExtension>()
                    .SelectMany(extension =>
                        extension
                            .EnumerateDnsNames()
                            .Concat(extension.EnumerateIPAddresses().Select(ip => ip.ToString()))
                    )
                    .Select(Clean),
            ];
        }
        catch (CryptographicException)
        {
            // a malformed list of names: the subject is shown instead
        }

        return names.Length switch
        {
            0 => Clean(certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false)),
            <= 3 => string.Join(", ", names),
            _ => string.Join(", ", names.Take(3)) + " and " + (names.Length - 3) + " more",
        };
    }

    /// <summary>A name the server chose, cut to one short line of plain characters.</summary>
    private static string Clean(string name)
    {
        var plain = string.Concat(
                name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '.' or '-' or '_' or '*' or ':')
            )
            .Trim();
        return plain.Length > 80 ? plain[..80] : plain;
    }
}
