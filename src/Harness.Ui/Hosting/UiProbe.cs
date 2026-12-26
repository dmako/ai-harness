using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Harness.Ui.Hosting;

/// <summary>What is on the UI's address.</summary>
public enum UiServerProbe
{
    /// <summary>A harness ui.</summary>
    Harness,

    /// <summary>Nothing listens there: the connection was refused or never made.</summary>
    Nothing,

    /// <summary>Something accepted the connection but has not answered in the time given.</summary>
    Silent,

    /// <summary>Something else answers: another program holds the port.</summary>
    Foreign,
}

/// <summary>
/// Asks an address whether harness ui serves it (TASK-0295). GET /api/version costs the server nothing and names
/// harness; a release before 0.21 has no such endpoint and is known by how it refuses it. It uses nothing of the UI, so
/// that another project can compile this file too. Its handler comes from <see cref="CreateHandler"/>.
/// </summary>
public sealed class UiProbe(HttpMessageHandler handler) : IDisposable
{
    /// <summary>The endpoint asked.</summary>
    public const string Endpoint = "/api/version";

    /// <summary>What a harness ui answers as its <c>app</c>.</summary>
    public const string Identity = "harness ui";

    /// <summary>
    /// How long a connection may take before nothing listens there.
    /// </summary>
    public static TimeSpan ConnectTimeout { get; } = TimeSpan.FromSeconds(3);

    private readonly HttpClient _client = new(handler, disposeHandler: false)
    {
        // the caller decides how long to wait: a probe that gives up early makes a busy server start over
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1 << 16,
    };

    /// <summary>A handler that tells a connection never made from an answer that is late.</summary>
    public static SocketsHttpHandler CreateHandler() =>
        new()
        {
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false,
            ConnectCallback = ConnectAsync,
        };

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
#pragma warning disable CA2000 // the returned stream owns it
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
#pragma warning restore CA2000
        try
        {
            if (OperatingSystem.IsWindows() && context.InitialRequestMessage.RequestUri is { IsLoopback: true })
            {
                TakeFirstRefusal(socket);
            }
            await socket.ConnectAsync(context.DnsEndPoint, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Windows asks a closed port again three times, 0.5 s apart, so a refusal takes 2 s. On this computer the first
    /// one is final (libuv connects to loopback the same way).
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static void TakeFirstRefusal(Socket socket)
    {
        // SIO_TCP_INITIAL_RTO with TCP_INITIAL_RTO_PARAMETERS { Rtt = 0xFFFF (the default), MaxSynRetransmissions = 0xFE (none) }
        const int InitialRto = unchecked((int)0x98000011);
        try
        {
            socket.IOControl(InitialRto, [0xFF, 0xFF, 0xFE, 0], null);
        }
        catch (SocketException)
        {
            // not offered here: the refusal only takes longer
        }
    }

    /// <summary>Asks once and waits for the answer until <paramref name="token"/> is cancelled.</summary>
    /// <returns>Never <see cref="UiServerProbe.Silent"/>: that is for the caller who stops waiting.</returns>
    public async Task<UiServerProbe> AskAsync(Uri server, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(server);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(server, Endpoint));
            request.Headers.Add("X-Harness-UI", "1");
            using var response = await _client.SendAsync(request, token);
            var body = await response.Content.ReadAsStringAsync(token);
            return IsHarness(response, body) ? UiServerProbe.Harness : UiServerProbe.Foreign;
        }
        catch (OperationCanceledException exception)
            when (!token.IsCancellationRequested && exception.InnerException is TimeoutException)
        {
            // the handler's ConnectTimeout
            return UiServerProbe.Nothing;
        }
        catch (HttpRequestException exception)
            when (exception.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
            )
        {
            return UiServerProbe.Nothing;
        }
        catch (HttpRequestException)
        {
            // it accepted the connection but did not speak HTTP as harness does
            return UiServerProbe.Foreign;
        }
    }

    public void Dispose() => _client.Dispose();

    private static bool IsHarness(HttpResponseMessage response, string body) =>
        response.StatusCode switch
        {
            HttpStatusCode.OK => Text(body, "app") is Identity,
            // harness ui before 0.21: its own words for an endpoint it does not know, under the headers it always sends
            HttpStatusCode.NotFound => Text(body, "error") is "unknown endpoint"
                && response.Headers.TryGetValues("X-Content-Type-Options", out var options)
                && options.Contains("nosniff", StringComparer.Ordinal)
                && response.Headers.TryGetValues("Content-Security-Policy", out var policies)
                && policies.Any(policy => policy.Contains("frame-ancestors 'none'", StringComparison.Ordinal)),
            _ => false,
        };

    /// <summary>The text property <paramref name="name"/> of a JSON object; null when there is none.</summary>
    private static string? Text(string body, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return
                document.RootElement.ValueKind is JsonValueKind.Object
                && document.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind is JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
