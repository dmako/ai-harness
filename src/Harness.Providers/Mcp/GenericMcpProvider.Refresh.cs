using System.Globalization;
using System.Text;
using System.Text.Json;
using Harness.Core.Providers;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

/// <summary>Bringing the provider's index up to date after a sync.</summary>
public partial class GenericMcpProvider
{
    /// <summary>How long a refresh waits before it is asked again.</summary>
    internal static readonly TimeSpan RefreshPause = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A refresh is not asked again once it has taken this long (TASK-0323). codebase-memory's own runs seen in the way
    /// of one took 2 to 12 s.
    /// </summary>
    internal static readonly TimeSpan RefreshBound = TimeSpan.FromSeconds(30);

    /// <summary>The most times an aborted refresh is asked again: each may take as long as the first.</summary>
    internal const int RefreshReruns = 2;

    protected async Task<RefreshResult> RefreshCoreAsync(RefreshRequest request, CancellationToken cancellationToken)
    {
        if (_configuration.Resolve is not null)
        {
            try
            {
                _ = await ResolveProjectAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ProviderNotIndexedException error) when (!(_linked && _configuration.IndexWorktrees))
            {
                return new(true, error.Message);
            }
            catch (ProviderNotIndexedException)
            { /* Explicit worktree indexing is allowed to create its index. */
            }
        }
        var mapping = _configuration.Refresh!;
        if (await WorkspaceRefreshAsync(mapping, request, cancellationToken).ConfigureAwait(false) is { } reloaded)
        {
            return reloaded;
        }

        return await RefreshIndexAsync(mapping, request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks for the refresh; again, after a pause, while another index operation is in its way and when it was aborted,
    /// within <see cref="RefreshBound"/>. One still in its way then is no failure: the refresh is pending, and the next
    /// sync asks for it. An abort that stays is one.
    /// </summary>
    private async Task<RefreshResult> RefreshIndexAsync(
        RefreshMapping mapping,
        RefreshRequest request,
        CancellationToken cancellationToken
    )
    {
        var arguments = RefreshArguments(mapping, request);
        var busy = Pattern(mapping.Busy);
        var aborted = Pattern(mapping.Retry);
        var started = _clock.GetTimestamp();
        var reruns = 0;
        while (true)
        {
            // settled before the call, so that what is recorded of it and what follows agree
            var again = reruns < RefreshReruns && _clock.GetElapsedTime(started) < RefreshBound;
            var result = await ObservedAsync(
                    mapping.Tool,
                    ReportedAsync(
                        "index.refresh",
                        request.Full ? "full" : string.Join(" ", request.Changed?.Take(5) ?? []),
                        _supervisor.CallToolAsync(mapping.Tool, arguments, cancellationToken),
                        Passing
                    ),
                    Passing
                )
                .ConfigureAwait(false);
            if (!Passing(result))
            {
                return Refreshed(mapping, result);
            }

            if (Busy(result))
            {
                if (_clock.GetElapsedTime(started) >= RefreshBound)
                {
                    return new(
                        Detail: string.Create(
                            CultureInfo.InvariantCulture,
                            $"{Name} was still busy after {RefreshBound.TotalSeconds:0} s ({McpMapping.FirstLine(McpMapping.Text(result))}); the next sync refreshes the index"
                        ),
                        Pending: true
                    );
                }
            }
            else
            {
                reruns++;
            }

            await Task.Delay(RefreshPause, _clock, cancellationToken).ConfigureAwait(false);

            bool Passing(CallToolResult answer) => Busy(answer) || again && Aborted(answer);
        }

        bool Busy(CallToolResult answer) => answer.IsError is true && busy?.IsMatch(McpMapping.Text(answer)) is true;
        bool Aborted(CallToolResult answer) =>
            answer.IsError is true && aborted?.IsMatch(McpMapping.Text(answer)) is true;
    }

    private RefreshResult Refreshed(RefreshMapping mapping, CallToolResult result)
    {
        var text = McpMapping.Text(result);
        if (Pattern(mapping.Skip)?.IsMatch(text) is true)
        {
            return new(true, McpMapping.FirstLine(text));
        }

        if (result.IsError is true)
        {
            throw McpMapping.ToolError(Name, mapping.Tool, result);
        }

        var detail = McpMapping.FirstLine(text);
        return new(
            false,
            mapping.Tool
                + ": "
                + (Encoding.UTF8.GetByteCount(detail) > 160 ? McpMapping.Utf8Prefix(detail, 157, "...") : detail)
        );
    }

    private Dictionary<string, object?> RefreshArguments(RefreshMapping mapping, RefreshRequest request)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (key, value) in _linked ? mapping.Args.Concat(mapping.WorktreeArgs) : mapping.Args)
        {
            arguments[key] =
                value.ValueKind is JsonValueKind.String
                    ? value.GetString() switch
                    {
                        "{full}" => request.Full,
                        "{changed}" => request.Changed?.ToArray() ?? [],
                        { } text => text.Replace("{root}", _root, StringComparison.Ordinal),
                        _ => value.Clone(),
                    }
                    : value.Clone();
        }

        return arguments;
    }
}
