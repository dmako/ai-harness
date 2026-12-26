using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Harness.Ui.Api;

/// <summary>The live area: /api/events.</summary>
public sealed partial class HarnessApi
{
    /// <summary>
    /// /api/events as it comes: each "change" event, until <paramref name="token"/> ends it or the stream drops
    /// (the caller reconnects). Agent events are delivered separately, in order; <paramref name="connected"/>
    /// is called on the server's "ready" event: from then on every write is reported.
    /// </summary>
    public async IAsyncEnumerable<LiveChange> ChangesAsync(
        Action? connected,
        [EnumeratorCancellation] CancellationToken token,
        Action<AgentBatchEventArgs>? agent = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/events");
        Streaming?.Invoke(request);
        using var response = await SendAsync(request, token, HttpCompletionOption.ResponseHeadersRead);
        await EnsureAsync(response, token);
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await foreach (var (name, data) in ServerSentEvents.ReadAsync(stream, token))
        {
            if (name is "ready")
            {
                connected?.Invoke();
            }
            else if (
                name is "change"
                && JsonSerializer.Deserialize(data, UiJsonContext.Default.LiveChange) is { } change
            )
            {
                yield return change;
            }
            else if (
                name is "agent"
                && JsonSerializer.Deserialize(data, UiJsonContext.Default.AgentBatchEventArgs) is { } batch
            )
            {
                agent?.Invoke(batch);
            }
        }
    }
}
