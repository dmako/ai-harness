using System.Globalization;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Harness.Ui.Api;

/// <summary>
/// The harness ui HTTP API, typed. <paramref name="http"/> has the harness ui address as its BaseAddress. Every write
/// goes through <see cref="PostAsync{TBody}"/>: harness ui takes a write only with X-Harness-UI: 1 and an Origin of
/// its own address; a browser sends Origin itself, another host (desktop, tests) sets <see cref="Origin"/>.
/// Every request goes through <see cref="SendAsync"/>, so one that times out fails as any other: with a
/// <see cref="HarnessApiException"/>.
/// </summary>
public sealed partial class HarnessApi(HttpClient http)
{
    /// <summary>Lets a host stream a response body as it arrives (the browser's fetch buffers it otherwise).</summary>
    public Action<HttpRequestMessage>? Streaming { get; init; }

    /// <summary>What the hosts set as HttpClient's Timeout: longer than the longest request, a download of charts.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(6);

    /// <summary>How long a request may take unless it says otherwise: HttpClient's own limit.</summary>
    private static readonly TimeSpan Usual = TimeSpan.FromSeconds(100);

    /// <summary>The Origin to send with writes (http://host:port), for hosts that are not a page of harness ui.</summary>
    public string? Origin { get; init; }

    /// <summary>A read as JSON, for answers that have no typed contract yet; fails with the server's message.</summary>
    public async Task<JsonElement> ReadAsync(string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, token);
        await EnsureAsync(response, token);
        return JsonElement.Parse(await response.Content.ReadAsStringAsync(token));
    }

    /// <summary>
    /// A write: POSTs <paramref name="body"/> as JSON with the headers harness ui requires and fails with the server's
    /// message; the answer is returned for writes that send something back.
    /// </summary>
    public async Task<JsonElement> PostAsync<TBody>(
        string path,
        TBody body,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TBody> type,
        CancellationToken token,
        TimeSpan? limit = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, type) };
        request.Headers.Add("X-Harness-UI", "1");
        if (Origin is { Length: > 0 } origin)
        {
            request.Headers.Add("Origin", origin);
        }
        using var response = await SendAsync(request, token, limit: limit);
        await EnsureAsync(response, token);
        var text = await response.Content.ReadAsStringAsync(token);
        try
        {
            return text.Length is 0 ? default : JsonElement.Parse(text);
        }
        catch (JsonException exception)
        {
            throw Unreadable(path, exception);
        }
    }

    /// <param name="ownPage">Says that harness ui's own page asks, for a read the server does for nobody else.</param>
    internal async Task<T> GetAsync<T>(
        string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken token,
        bool ownPage = false
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (ownPage)
        {
            request.Headers.Add("X-Harness-UI", "1");
        }
        using var response = await SendAsync(request, token);
        await EnsureAsync(response, token);
        try
        {
            return await response.Content.ReadFromJsonAsync(type, token)
                ?? throw new HarnessApiException($"{path}: empty answer");
        }
        catch (JsonException exception)
        {
            throw Unreadable(path, exception);
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/>: the one place that talks to the server. HttpClient reports its Timeout as a
    /// cancellation, which nothing on the page takes for a failure: it becomes a <see cref="HarnessApiException"/>
    /// naming the request and the limit. Only a cancellation asked for with <paramref name="token"/> stays one. The
    /// answer is read whole here, so the limit covers its body too, unless <paramref name="completion"/> asks for the
    /// headers only (the event stream, which has no end).
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken token,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead,
        TimeSpan? limit = null
    )
    {
        var name = Name(request);
        var most = limit ?? Usual;
        most = http.Timeout > TimeSpan.Zero && http.Timeout < most ? http.Timeout : most;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (http.Timeout != most)
        {
            stop.CancelAfter(most);
        }
        try
        {
            var response = await http.SendAsync(request, completion, stop.Token);
            // a handler need not set it, and EnsureAsync names the request by it
            response.RequestMessage ??= request;
            return response;
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            throw new HarnessApiException(
                exception.InnerException is TimeoutException || stop.IsCancellationRequested
                    ? $"{name}: no answer within {most.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s"
                    : $"{name}: the request was cut off",
                exception
            );
        }
    }

    /// <summary>The request as failures name it, without the query: it may hold what was searched for.</summary>
    private static string Name(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        var path = uri.IsAbsoluteUri ? uri.AbsolutePath : uri.OriginalString.Split('?')[0];
        return $"{request.Method} /{path.TrimStart('/')}";
    }

    private static HarnessApiException Unreadable(string path, JsonException exception) =>
        new($"{path.Split('?')[0]}: the answer cannot be read", exception);

    /// <summary>
    /// Fails for a refusal with the server's message alone, as people read it (<see cref="HarnessApiException.Status"/>
    /// holds the status); an answer without one is told by its request and status.
    /// </summary>
    internal static async Task EnsureAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        string? message = null;
        try
        {
            message = (await response.Content.ReadFromJsonAsync(UiJsonContext.Default.ApiError, token))?.Error;
        }
        catch (JsonException)
        { // not harness ui's answer, such as a proxy's page
        }
        var status = (int)response.StatusCode;
        if (string.IsNullOrWhiteSpace(message))
        {
            // HTTP/2 and the browser give no reason phrase
            message =
                $"{Name(response.RequestMessage!)}: failed with status {status} {response.ReasonPhrase}".TrimEnd();
        }
        throw new HarnessApiException(message) { Status = status };
    }
}

/// <summary>
/// A harness ui request that failed, with the server's message, or that it got no readable answer. The message is shown
/// as it is; code decides by <see cref="Status"/>.
/// </summary>
public sealed class HarnessApiException : Exception
{
    /// <summary>The answer's HTTP status; 0 when there was no answer or it could not be read.</summary>
    public int Status { get; init; }

    public HarnessApiException()
        : base("harness ui request failed") { }

    public HarnessApiException(string message)
        : base(message) { }

    public HarnessApiException(string message, Exception inner)
        : base(message, inner) { }
}
