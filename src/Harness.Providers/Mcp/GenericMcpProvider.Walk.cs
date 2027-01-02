using System.Diagnostics;
using Harness.Core.Providers;

namespace Harness.Providers.Mcp;

/// <summary>
/// A walk (code.impact): the walked capability asked for the query, then for each member it answered, hop by hop up
/// to the mapping's depth, one call after another.
/// </summary>
public partial class GenericMcpProvider
{
    /// <summary>A walk asks for this many answers per hop; more would only be cut by the walk's own limit.</summary>
    private const int WalkLimit = 200;

    /// <summary>The most calls one walk makes, so a wide fan-out cannot keep a search busy.</summary>
    private const int WalkCalls = ProviderLimits.WalkCalls;

    private async Task<ProviderResult> WalkAsync(
        ProviderRequest request,
        CapabilityMapping walk,
        CancellationToken cancellationToken
    )
    {
        var (prepared, unasked) = await PrepareAsync(request, cancellationToken).ConfigureAwait(false);
        if (unasked is not null)
        {
            return unasked;
        }

        await using var question = await QuestionAsync(request.Capability, cancellationToken).ConfigureAwait(false);
        var start = await WalkStartAsync(request, walk, prepared, cancellationToken).ConfigureAwait(false);
        if (start.Failure is not null)
        {
            return start.Failure;
        }

        var reached = new Reached(request, start);
        var depth = walk.Depth > 0 ? walk.Depth : 4;
        for (var hop = 1; hop <= depth && reached.More; hop++)
        {
            foreach (var target in reached.Targets())
            {
                if (!reached.MayAsk())
                {
                    return reached.Result(cut: true);
                }

                var answer = await HopAsync(walk.Walk, target, cancellationToken).ConfigureAwait(false);
                if (reached.Add(answer, hop) is { } ended)
                {
                    return ended;
                }
            }
        }

        return reached.Result(cut: false);
    }

    /// <summary>One member's answer, reported as a call harness makes itself (TASK-0265).</summary>
    private async Task<ProviderResult> HopAsync(string capability, string target, CancellationToken cancellationToken)
    {
        var asked = Stopwatch.GetTimestamp();
        var answer = await AskAsync(new(capability, target, Limit: WalkLimit), true, cancellationToken)
            .ConfigureAwait(false);
        Report(
            "impact.hop",
            target,
            asked,
            answer.Error?.Message ?? "",
            answer.TimedOut,
            answer.Bytes,
            answer.Items,
            answer.Truncated
        );
        return answer;
    }

    /// <summary>
    /// What a walk has reached so far: each member once, at the hop it was first reached, and of those the ones within
    /// the request's path as its items.
    /// </summary>
    private sealed class Reached
    {
        private readonly ProviderRequest _request;
        private readonly Named _start;
        private readonly int _limit;
        private readonly List<ProviderItem> _items = [];
        private readonly HashSet<string> _seen;
        private List<string> _next;
        private int _calls;
        private int _bytes;
        private bool _timedOut;

        internal Reached(ProviderRequest request, Named start)
        {
            _request = request;
            _start = start;
            _limit = request.Limit > 0 ? request.Limit : 20;
            _next = start.Full
                ? [request.Query]
                : [.. start.Symbols.Select(symbol => symbol.Name).Distinct(StringComparer.Ordinal)];
            _seen = _next.Select(SymbolName.Unparametrized).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Whether a next hop has anyone to ask.</summary>
        internal bool More => _next.Count > 0;

        /// <summary>The members to ask in the next hop: those new in the last one, or where the walk starts.</summary>
        internal List<string> Targets()
        {
            var targets = _next;
            _next = [];
            return targets;
        }

        /// <summary>Counts one more call; false when the walk has made all it may.</summary>
        internal bool MayAsk() => ++_calls <= WalkCalls;

        /// <summary>
        /// Adds a call's answer; the walk's result when it ends here, the limit being reached or the first hop having
        /// failed. A later hop's failure leaves only that member's callers out.
        /// </summary>
        internal ProviderResult? Add(ProviderResult answer, int hop)
        {
            _bytes = checked(_bytes + answer.Bytes);
            _timedOut |= answer.TimedOut;
            if (answer.Error is not null)
            {
                return hop is 1 ? answer with { Bytes = _bytes } : null;
            }

            return answer.Items.All(item => TryAdd(item, hop)) ? null : Result(cut: true);
        }

        /// <summary>Adds a member, which is walked on from even outside the path; false when the limit leaves it out.</summary>
        private bool TryAdd(ProviderItem item, int hop)
        {
            var member = Member(item);
            if (member.Length is 0 || !_seen.Add(member))
            {
                return true;
            }

            _next.Add(member);
            if (!_request.Covers(item.Path ?? ""))
            {
                return true;
            }

            if (_items.Count == _limit)
            {
                return false;
            }

            _items.Add(item with { Depth = hop, Label = string.IsNullOrEmpty(item.Label) ? "calls" : item.Label });
            return true;
        }

        private static string Member(ProviderItem item) =>
            SymbolName.Unparametrized(item.QualifiedName is { Length: > 0 } name ? name : item.Name ?? "");

        internal ProviderResult Result(bool cut) =>
            new()
            {
                Items = _items,
                Bytes = _bytes,
                Truncated = cut || _start.Cut,
                Note = _start.Note,
                TimedOut = _timedOut,
            };
    }
}
