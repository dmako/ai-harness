using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Harness.Infrastructure.Architecture.PackageFeeds;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>One GET.</summary>
/// <param name="Repository">The repository it is for: the host the user agreed to.</param>
/// <param name="Url">What to ask, which an index, a registry or a redirect may have named.</param>
/// <param name="What">What is asked for, as messages name it.</param>
/// <param name="Most">The most bytes the answer may have.</param>
internal sealed record HelmGet(Uri Repository, Uri Url, string What, int Most)
{
    public string Accept { get; init; } = "";

    /// <summary>A registry's anonymous token; it stays on the host it was given for.</summary>
    public string Token { get; init; } = "";

    // a record prints its members, the token and a signed URL's query included
    public override string ToString() => What;
}

/// <summary>An answer that was read, or a refusal (401, 403, 404) with its headers and no body.</summary>
/// <param name="Url">Where it came from after redirects.</param>
internal sealed record HelmAnswer(HttpStatusCode Status, Uri Url, byte[] Body, HttpResponseHeaders Headers)
{
    public bool Found => Status is HttpStatusCode.OK;

    public bool Refused => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
}

/// <summary>
/// The requests of one download, to addresses that untrusted charts, indexes and registries name. It sends GETs without
/// a login or cookie, follows redirects itself, and reads answers up to a limit. A host other than the
/// repository's is asked only when it is no more internal than that one, so that a public repository cannot make
/// harness ask the user's own computer or network.
/// </summary>
/// <param name="http">A client that follows no redirect, unpacks nothing and checks certificates.</param>
internal sealed class HelmHttp(HttpClient http, Func<string, CancellationToken, Task<IPAddress[]>> resolve)
{
    private const int MostRedirects = 5;

    private static readonly Lazy<HttpClient> Shared = new(() =>
    {
        var handler = new SocketsHttpHandler { UseCookies = false };
        var client = NpmRegistry.Create(handler);
        // an archive is checked as it is sent: unpacked on the way it would have another digest
        handler.AutomaticDecompression = DecompressionMethods.None;
        client.Timeout = TimeSpan.FromSeconds(20);
        return client;
    });

    /// <summary>The process's client for chart repositories: 20 s until an answer starts.</summary>
    public static HttpClient Default => Shared.Value;

    /// <summary>Every host asked, in order.</summary>
    public List<string> Contacted { get; } = [];

    public async Task<HelmAnswer> GetAsync(HelmGet get, CancellationToken token)
    {
        var url = Checked(get.Url, get.Repository);
        var bearer = get.Token;
        var hop = 0;
        while (true)
        {
            await ReachableAsync(url, get.Repository, token).ConfigureAwait(false);
            var host = HelmSource.HostOf(url);
            if (!Contacted.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                Contacted.Add(host);
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (get.Accept.Length > 0)
            {
                request.Headers.Accept.ParseAdd(get.Accept);
            }

            if (bearer.Length > 0)
            {
                request.Headers.Authorization = new("Bearer", bearer);
            }

            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                    .ConfigureAwait(false);
                switch (response.StatusCode)
                {
                    case HttpStatusCode.OK:
                        var body = await ReadAsync(response, get, token).ConfigureAwait(false);
                        return new(response.StatusCode, url, body, response.Headers);
                    case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound:
                        return new(response.StatusCode, url, [], response.Headers);
                    case HttpStatusCode.MovedPermanently
                    or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect when response.Headers.Location is { } target:
                        if (hop++ == MostRedirects)
                        {
                            throw Unfollowed(url, $"redirects more than {MostRedirects} times");
                        }

                        var next = Checked(target.IsAbsoluteUri ? target : new Uri(url, target), url);
                        bearer = SameServer(url, next) ? bearer : "";
                        url = next;
                        break;
                    default:
                        throw PackageConnection.Answered(response, url);
                }
            }
            catch (Exception error)
                when (error is HttpRequestException or IOException
                    || error is OperationCanceledException && !token.IsCancellationRequested
                )
            {
                throw PackageConnection.Explain(error, url, http.Timeout);
            }
        }
    }

    /// <summary>A URL somebody else named, or why it is not asked: another scheme, a login in it, or a step from https to http.</summary>
    private static Uri Checked(Uri url, Uri from)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("http" or "https"))
        {
            throw Unfollowed(from, "points to an address that is not http or https");
        }

        if (url.UserInfo.Length > 0)
        {
            throw Unfollowed(from, $"points to {HelmSource.HostOf(url)} with a login in the URL");
        }

        return url.Scheme is "http" && from.Scheme is "https"
            ? throw Unfollowed(from, $"points from https to http ({HelmSource.HostOf(url)})")
            : url;
    }

    private static bool SameServer(Uri one, Uri other) =>
        Uri.Compare(one, other, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase)
            is 0;

    /// <summary>
    /// The repository's own host is the user's choice, internal or not. Another one may be as internal as that at
    /// most: a public repository leads to public hosts, one of the user's network also to others there.
    /// </summary>
    private async Task ReachableAsync(Uri url, Uri repository, CancellationToken token)
    {
        if (url.IdnHost.Equals(repository.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (await ReachAsync(url, token).ConfigureAwait(false) is not { } other)
        {
            // it cannot be resolved here: the request says so itself, or a proxy resolves it
            return;
        }

        if (other > (await ReachAsync(repository, token).ConfigureAwait(false) ?? Reach.Public))
        {
            throw Unfollowed(
                repository,
                $"points to {HelmSource.HostOf(url)}, an address inside this computer's own network"
            );
        }
    }

    private enum Reach
    {
        Public,
        Network,
        Computer,
        Link,
    }

    /// <summary>The most internal of a host's addresses; null when it cannot be resolved.</summary>
    private async Task<Reach?> ReachAsync(Uri url, CancellationToken token)
    {
        try
        {
            IPAddress[] addresses = IPAddress.TryParse(url.IdnHost, out var address)
                ? [address]
                : await resolve(url.IdnHost, token).ConfigureAwait(false);
            return addresses.Length > 0 ? addresses.Max(Of) : null;
        }
        catch (Exception error) when (error is SocketException or ArgumentException)
        {
            return null;
        }
    }

    private static Reach Of(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address))
        {
            return Reach.Computer;
        }

        var bytes = address.GetAddressBytes();
        if (address.AddressFamily is AddressFamily.InterNetworkV6)
        {
            return bytes switch
            {
                _ when address.Equals(IPAddress.IPv6Any) => Reach.Computer,
                _ when address.IsIPv6LinkLocal || address.IsIPv6Multicast => Reach.Link,
                _ when address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal => Reach.Network,
                // an IPv4 address translated by NAT64 (64:ff9b::/96) or 6to4 (2002::/16)
                [0x00, 0x64, 0xFF, 0x9B, ..] => Of(new IPAddress(bytes.AsSpan(12))),
                [0x20, 0x02, ..] => Of(new IPAddress(bytes.AsSpan(2, 4))),
                _ => Reach.Public,
            };
        }

        return bytes switch
        {
            [0, ..] => Reach.Computer,
            [169, 254, ..] or [>= 224, ..] => Reach.Link,
            [10, ..] or [172, >= 16 and < 32, ..] or [192, 168, ..] or [100, >= 64 and < 128, ..] => Reach.Network,
            _ => Reach.Public,
        };
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, HelmGet get, CancellationToken token)
    {
        if (response.Content.Headers.ContentLength > get.Most)
        {
            throw TooLarge(get);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var body = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (body.Length + read > get.Most)
            {
                throw TooLarge(get);
            }

            await body.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }

        return body.ToArray();
    }

    private static PackageSourceException TooLarge(HelmGet get) =>
        new(
            "size",
            $"{get.What} is larger than the {get.Most / (1024 * 1024)} MiB harness reads",
            "check that the repository in Chart.yaml is the right one"
        );

    private static PackageSourceException Unfollowed(Uri from, string what) =>
        new(
            "invalid",
            $"{HelmSource.HostOf(from)} {what}, which is not followed",
            "check the repository in Chart.yaml, or ask whoever runs it"
        );
}
