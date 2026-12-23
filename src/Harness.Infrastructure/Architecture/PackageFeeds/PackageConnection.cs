using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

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

    /// <summary>
    /// Sets up a handler for package sources: decompressing, connections renewed every five minutes, and a refused
    /// certificate explained. The platform's certificate validation decides, as without the callback.
    /// </summary>
    public static SocketsHttpHandler Configure(SocketsHttpHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        if (handler.ConnectTimeout == Timeout.InfiniteTimeSpan)
        {
            handler.ConnectTimeout = ConnectTimeout;
        }

        handler.SslOptions.RemoteCertificateValidationCallback ??= Validate;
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
    /// What a failed request says of its source. No text of the exceptions is used: they may name a proxy with its
    /// password, or only point to an inner exception.
    /// </summary>
    /// <param name="timeout">How long the client waited for an answer.</param>
    public static PackageSourceException Explain(Exception error, Uri url, TimeSpan timeout) =>
        Explain(error, url, timeout, Proxy(url));

    /// <param name="proxy">The proxy the request went through; null for none.</param>
    internal static PackageSourceException Explain(Exception error, Uri url, TimeSpan timeout, Uri? proxy)
    {
        ArgumentNullException.ThrowIfNull(error);
        ArgumentNullException.ThrowIfNull(url);
        var chain = Chain(error).ToArray();
        if (chain.OfType<CertificateRefusedException>().FirstOrDefault() is { } refused)
        {
            var refusals = refused.Refusals;
            return new(
                "tls",
                string.Join("; ", refusals.Select(refusal => refusal.Reason(url.IdnHost))),
                string.Join(
                    "; ",
                    refusals.Select(refusal => refusal.Fix(url.IdnHost)).Distinct(StringComparer.Ordinal)
                ),
                error
            );
        }

        var kind =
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
        var socket = chain.OfType<SocketException>().FirstOrDefault()?.SocketErrorCode;
        var server = Address(url);
        var peer = proxy is null ? server : "the proxy " + Address(proxy);
        var proxied = proxy is null ? "" : "; the proxy comes from HTTPS_PROXY or HTTP_PROXY, or the system's settings";
        PackageSourceException Unreachable(string detail, string fix) => new("unreachable", detail, fix, error);

        // the connection itself could not be opened in time (ConnectTimeout), or no answer came within the client's
        if (chain.Any(item => item is OperationCanceledException or TimeoutException) || socket is SocketError.TimedOut)
        {
            return IsConnectTimeout(chain) || socket is SocketError.TimedOut
                ? Unreachable(
                    $"no connection to {peer} in time",
                    "check the network, VPN or firewall between this computer and " + peer + proxied
                )
                : Unreachable(
                    $"{server} did not answer within {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s",
                    $"try again, and check that {server} is up and the network, VPN or proxy lets its answers through"
                );
        }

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
                "check the spelling of the host name and the DNS; an internal name may need the VPN" + proxied
            );
        }

        if (kind is HttpRequestError.SecureConnectionError)
        {
            return new(
                "tls",
                $"the TLS handshake with {server} failed",
                $"check that {server} serves https, that it offers a TLS version this computer accepts, and whether "
                    + "it asks for a client certificate",
                error
            );
        }

        var code = socket?.ToString() ?? (kind is HttpRequestError.Unknown ? "" : kind.ToString());
        return socket switch
        {
            SocketError.ConnectionRefused => Unreachable(
                $"{peer} refused the connection",
                "check the port, and that the server is running" + proxied
            ),
            SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.NetworkDown => Unreachable(
                $"there is no network route to {peer}",
                "check the network or VPN connection" + proxied
            ),
            _ when kind is HttpRequestError.ResponseEnded => Unreachable(
                $"{server} closed the connection before its answer was complete",
                "try again, and check the network or proxy"
            ),
            _ => Unreachable(
                $"the connection to {peer} failed" + (code.Length > 0 ? $" ({code})" : ""),
                "check the network or proxy"
            ),
        };
    }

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

    /// <summary>Why the platform refused a certificate, each reason with its fix: the issuer first, then the name and the dates.</summary>
    private static List<CertificateRefusal> Refusals(
        string host,
        X509Certificate2? certificate,
        X509Chain? chain,
        SslPolicyErrors errors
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
            var status = (chain?.ChainStatus ?? [])
                .Concat(elements.SelectMany(element => element.ChainElementStatus))
                .Aggregate(X509ChainStatusFlags.NoError, (all, item) => all | item.Status);
            if ((status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) is not 0)
            {
                var last = elements.Length > 0 ? elements[^1].Certificate : certificate;
                found.Add(
                    new(CertificateFault.Untrusted, host)
                    {
                        Name = Clean(last.GetNameInfo(X509NameType.SimpleName, forIssuer: true)),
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
