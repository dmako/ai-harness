using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Core.Providers;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

/// <summary>
/// Agents' questions before background work (TASK-0322). What every harness process shares is the broker of a shared
/// server, so the broker decides: background calls are marked, and a question is announced for as long as it takes, so
/// that none starts between two of its calls. An unshared server has one process's work only: nothing is told.
/// </summary>
public partial class GenericMcpProvider
{
    private long _questions;

    /// <summary>A call of harness's own work (dead code, complexity, mutations), marked as such for a shared server's broker.</summary>
    private Task<CallToolResult> BackgroundCallAsync(
        string tool,
        IReadOnlyDictionary<string, object?> arguments,
        CancellationToken cancellationToken
    ) =>
        SharedKey.Length > 0
            ? _supervisor.CallInBackgroundAsync(tool, arguments, cancellationToken)
            : _supervisor.CallToolAsync(tool, arguments, cancellationToken);

    /// <summary>How long the broker held a call back for questions: no part of how long the server took.</summary>
    private static TimeSpan Held(CallToolResult result) =>
        result.Meta?[SharedServerMessages.HeldMs] is JsonValue value && value.TryGetValue<long>(out var ms)
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.Zero;

    /// <summary>Announces a question to the shared server's broker until disposed; null when there is none to tell.</summary>
    private async Task<Question?> QuestionAsync(string capability, CancellationToken cancellationToken)
    {
        if (SharedKey.Length is 0 || Core.Providers.Capabilities.IsArchitecture(capability))
        {
            return null;
        }

        McpProcessClient client;
        try
        {
            client = await _supervisor.ClientAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // the question's own call says what is wrong with the server
            return null;
        }

        var id = Interlocked.Increment(ref _questions).ToString(CultureInfo.InvariantCulture);
        var question = new Question(client, id);
        try
        {
            await client.QuestionAsync(id, true, cancellationToken).ConfigureAwait(false);
            return question;
        }
        catch
        {
            await question.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class Question(McpProcessClient client, string id) : IAsyncDisposable
    {
        /// <summary>Also when the question was cancelled; the broker forgets those of a connection that ends.</summary>
        public async ValueTask DisposeAsync() =>
            await client.QuestionAsync(id, false, CancellationToken.None).ConfigureAwait(false);
    }
}
