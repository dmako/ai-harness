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
        CancellationToken token
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body, type) };
        request.Headers.Add("X-Harness-UI", "1");
        if (Origin is { Length: > 0 } origin)
        {
            request.Headers.Add("Origin", origin);
        }
        using var response = await SendAsync(request, token);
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

    internal async Task<T> GetAsync<T>(
        string path,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type,
        CancellationToken token
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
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
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead
    )
    {
        // without the query: it may hold what was searched for
        var name = $"{request.Method} /{request.RequestUri!.OriginalString.Split('?')[0].TrimStart('/')}";
        try
        {
            return await http.SendAsync(request, completion, token);
        }
        catch (OperationCanceledException exception) when (!token.IsCancellationRequested)
        {
            var limit = http.Timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            throw new HarnessApiException(
                exception.InnerException is TimeoutException
                    ? $"{name}: no answer within {limit} s"
                    : $"{name}: the request was cut off",
                exception
            );
        }
    }

    private static HarnessApiException Unreadable(string path, JsonException exception) =>
        new($"{path.Split('?')[0]}: the answer cannot be read", exception);

    internal static async Task EnsureAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        string message;
        try
        {
            message =
                (await response.Content.ReadFromJsonAsync(UiJsonContext.Default.ApiError, token))?.Error
                ?? response.ReasonPhrase
                ?? "";
        }
        catch (JsonException)
        {
            message = response.ReasonPhrase ?? "";
        }
        throw new HarnessApiException($"{(int)response.StatusCode}: {message}");
    }
}

/// <summary>A harness ui request that failed, with the server's message, or that it got no readable answer.</summary>
public sealed class HarnessApiException : Exception
{
    public HarnessApiException()
        : base("harness ui request failed") { }

    public HarnessApiException(string message)
        : base(message) { }

    public HarnessApiException(string message, Exception inner)
        : base(message, inner) { }
}
