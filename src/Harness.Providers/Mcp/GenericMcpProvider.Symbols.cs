using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Providers;
using ModelContextProtocol.Protocol;

namespace Harness.Providers.Mcp;

/// <summary>
/// Names as agents give them (TASK-0322): a server that knows symbols by their full name or handle is first asked, by
/// a call that is quick for a name it does not know, whether the name is a full one; any other is searched, and the
/// capability asked about each symbol it names by its handle.
/// </summary>
public partial class GenericMcpProvider
{
    /// <summary>The most symbols (a name's overloads count as one) one short name is asked as.</summary>
    internal const int SymbolBound = 10;

    /// <summary>The most pages of one symbol search, and how many are asked for at once after the first.</summary>
    private const int SymbolPages = 20;
    private const int SymbolPagesAtOnce = 4;

    /// <summary>One symbol the search listed that the name fits.</summary>
    /// <param name="Name">Its full name without parameters, type arguments kept.</param>
    private sealed record Symbol(SymbolName.Fit Fit, string Name, string Plain, string Handle, bool Source);

    /// <summary>What a name stands for: a full name, the symbols it names (none: not found), or a failed call.</summary>
    /// <param name="Answer">The capability's own answer for a full name, when the call that knows them is its own.</param>
    private sealed record Named(
        bool Full,
        IReadOnlyList<Symbol> Symbols,
        string Note = "",
        bool Cut = false,
        Part? Answer = null,
        ProviderResult? Failure = null
    );

    /// <summary>The capability's call for the name: as given when it is a full one, else for each symbol it names.</summary>
    private async Task<Part> NamedCallAsync(
        ProviderRequest request,
        Call call,
        OverloadMapping overloads,
        IReadOnlyDictionary<string, string> values,
        int limit,
        CancellationToken cancellationToken
    )
    {
        var named = await NamedAsync(request, call, values, limit, cancellationToken).ConfigureAwait(false);
        if (named.Failure is { } failure)
        {
            return new(failure);
        }

        if (named.Full)
        {
            return await OverloadedCallAsync(request, call, overloads, values, limit, named.Answer, cancellationToken)
                .ConfigureAwait(false);
        }

        if (named.Symbols.Count is 0)
        {
            return new(new() { Note = named.Note, Truncated = named.Cut });
        }

        var handles = named.Symbols.Select(symbol => symbol.Handle).ToArray();
        var part = await EachAsync(request, call, overloads, handles, values, limit, cancellationToken)
            .ConfigureAwait(false);
        return part with
        {
            Result = part.Result with { Note = named.Note, Truncated = part.Result.Truncated || named.Cut },
        };
    }

    private async Task<Named> NamedAsync(
        ProviderRequest request,
        Call call,
        IReadOnlyDictionary<string, string> values,
        int limit,
        CancellationToken cancellationToken
    )
    {
        if (_configuration.Symbols is not { } symbols)
        {
            return new(true, []);
        }

        var name = new SymbolName(request.Query);
        if (symbols.Known.Length > 0 && name.Dotted)
        {
            var own = symbols.Known == call.Mapping.Tool;
            var known = own
                ? await ExecuteCallAsync(request, call, values, limit, cancellationToken).ConfigureAwait(false)
                : await KnownAsync(symbols, call, values, cancellationToken).ConfigureAwait(false);
            if (!own && known.Result.Error is not null)
            {
                return new(false, [], Failure: known.Result);
            }

            if (!known.Matched)
            {
                // the call's own failure is the answer too, unless the name is overloaded and asked by handles
                return new(true, [], Answer: own ? known : null);
            }
        }

        return await FindAsync(symbols, name, values, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The call that knows only full names, when it is not the capability's own: matched is a miss.</summary>
    private async Task<Part> KnownAsync(
        SymbolsMapping symbols,
        Call call,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken
    )
    {
        var (result, failure) = await SymbolCallAsync(
                "symbols.known",
                values["query"],
                symbols.Known,
                McpMapping.Arguments(symbols.KnownArgs, values),
                call.Miss,
                cancellationToken
            )
            .ConfigureAwait(false);
        return failure is not null
            ? new(new() { Error = failure, TimedOut = failure.InnerException is TimeoutException })
            : new(new(), Matched: result is not null && Missed(result, call.Miss));
    }

    /// <summary>The name is not known: flagged as an error, or said in an unflagged answer.</summary>
    private static bool Missed(CallToolResult result, Regex? miss) =>
        result.IsError is true || miss?.IsMatch(McpMapping.Text(result)) is true;

    /// <summary>
    /// A call about a name, reported as harness's own; an answer that the name is not known (<paramref name="miss"/>)
    /// is an answer, not a failure.
    /// </summary>
    private async Task<(CallToolResult? Result, ProviderException? Failure)> SymbolCallAsync(
        string kind,
        string query,
        string tool,
        Dictionary<string, object?> arguments,
        Regex? miss,
        CancellationToken cancellationToken
    )
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var result = await ObservedAsync(tool, _supervisor.CallToolAsync(tool, arguments, cancellationToken))
                .ConfigureAwait(false);
            var text = McpMapping.Text(result);
            var failed = result.IsError is true && miss?.IsMatch(text) is not true;
            Report(kind, query, started, failed ? text : "", false, Encoding.UTF8.GetByteCount(text));
            return failed ? (null, McpMapping.ToolError(Name, tool, result)) : (result, null);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Report(kind, query, started, error.Message, error is TimeoutException, 0);
            return (null, Failure(tool, error.Message, inner: error));
        }
    }

    /// <summary>The symbols the name stands for: the best fit found, in source files before others.</summary>
    private async Task<Named> FindAsync(
        SymbolsMapping mapping,
        SymbolName name,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken
    )
    {
        var cut = false;
        foreach (var text in name.Searches())
        {
            var found = await SearchAsync(mapping, name, text, values, cancellationToken).ConfigureAwait(false);
            if (found.Failure is { } failure)
            {
                return new(
                    false,
                    [],
                    Failure: new() { Error = failure, TimedOut = failure.InnerException is TimeoutException }
                );
            }

            cut |= found.Cut;
            if (Best(found.Symbols) is { Count: > 0 } best)
            {
                return Asked(name, best, found.Cut);
            }
        }

        return new(
            false,
            [],
            $"no symbol of the solution is named {name.Text}"
                + (cut ? $" among the first the search lists ({SymbolPages} pages)" : "")
                + " (case counts; a library's symbol needs its full name, Namespace.Type.Member)",
            cut
        );
    }

    private static List<Symbol> Best(IReadOnlyList<Symbol> symbols)
    {
        var source = symbols.Any(symbol => symbol.Source);
        var candidates = symbols.Where(symbol => symbol.Source == source).ToArray();
        var fit = candidates.Select(symbol => symbol.Fit).DefaultIfEmpty().Max();
        return [.. candidates.Where(symbol => symbol.Fit == fit).DistinctBy(symbol => symbol.Handle)];
    }

    /// <summary>The symbols to ask about, up to <see cref="SymbolBound"/> names, and what the answer says of them.</summary>
    private static Named Asked(SymbolName name, List<Symbol> found, bool cut)
    {
        var names = found.GroupBy(symbol => symbol.Plain, StringComparer.Ordinal).ToArray();
        var asked = names.Take(SymbolBound).ToArray();
        var symbols = asked.SelectMany(group => group).ToArray();
        var listed = string.Join(", ", asked.Select(group => Described([.. group])));
        var count = (cut ? "at least " : "") + names.Length.ToString(CultureInfo.InvariantCulture);
        var note = (names.Length, cut) switch
        {
            (> SymbolBound, _) =>
                $"{name.Text} names {count} symbols, the first {SymbolBound} asked: {listed}; for another give its type too (Type.Member)",
            (1, false) => symbols[0].Name == name.Text ? "" : $"{name.Text} is {listed}",
            (_, false) => $"{name.Text} names {count} symbols, each asked: {listed}",
            _ =>
                $"{name.Text} names {count} symbols, each asked: {listed}; the search was cut, so there may be more (give Type.Member)",
        };
        return new(false, symbols, note, cut || names.Length > SymbolBound);
    }

    private static string Described(IReadOnlyList<Symbol> overloads) =>
        overloads[0].Name
        + (overloads.Count > 1 ? $" ({overloads.Count.ToString(CultureInfo.InvariantCulture)} overloads)" : "");

    /// <summary>
    /// The listed symbols the name fits, page by page until the last, until more than <see cref="SymbolBound"/> names
    /// fit, or up to <see cref="SymbolPages"/>. A later page that fails keeps the ones before it.
    /// </summary>
    private async Task<(IReadOnlyList<Symbol> Symbols, bool Cut, ProviderException? Failure)> SearchAsync(
        SymbolsMapping mapping,
        SymbolName name,
        string text,
        IReadOnlyDictionary<string, string> values,
        CancellationToken cancellationToken
    )
    {
        List<Symbol> symbols = [];
        var first = await PageAsync(mapping, name, text, values, 0, cancellationToken).ConfigureAwait(false);
        if (first.Failure is not null)
        {
            return ([], false, first.Failure);
        }

        symbols.AddRange(first.Symbols);
        var more = first.More && first.Listed > 0;
        var last = false;
        var page = 1;
        while (more && !Enough(symbols))
        {
            if (page >= SymbolPages)
            {
                return (symbols, true, null);
            }

            var from = page;
            var pages = await Task.WhenAll(
                    Enumerable
                        .Range(from, Math.Min(SymbolPagesAtOnce, SymbolPages - from))
                        .Select(at =>
                            PageAsync(mapping, name, text, values, (long)at * first.Listed, cancellationToken)
                        )
                )
                .ConfigureAwait(false);
            symbols.AddRange(pages.SelectMany(listed => listed.Symbols));
            if (pages.Any(listed => listed.Failure is not null))
            {
                return (symbols, true, null);
            }

            more = pages[^1].More;
            page += pages.Length;
            // the server may stop listing exactly here, without saying that more symbols match
            last = page == SymbolPages && pages[^1].Listed == first.Listed;
        }

        return (symbols, more || last, null);
    }

    /// <summary>More names fit than are asked about; only of source symbols, which later pages may still bring.</summary>
    private static bool Enough(List<Symbol> symbols) =>
        symbols
            .Where(symbol => symbol.Source)
            .Select(symbol => symbol.Plain)
            .Distinct(StringComparer.Ordinal)
            .Skip(SymbolBound)
            .Any();

    private async Task<(IReadOnlyList<Symbol> Symbols, int Listed, bool More, ProviderException? Failure)> PageAsync(
        SymbolsMapping mapping,
        SymbolName name,
        string text,
        IReadOnlyDictionary<string, string> values,
        long offset,
        CancellationToken cancellationToken
    )
    {
        var arguments = McpMapping.Arguments(
            mapping.Args,
            new Dictionary<string, string>(values, StringComparer.Ordinal) { ["query"] = text }
        );
        if (offset > 0)
        {
            arguments[mapping.Page] = offset;
        }

        var (result, failure) = await SymbolCallAsync("symbols", text, mapping.Tool, arguments, null, cancellationToken)
            .ConfigureAwait(false);
        if (result is null)
        {
            return ([], 0, false, failure);
        }

        try
        {
            var body = McpMapping.Body(result);
            var (entries, found) = McpMapping.Collect(body, mapping.Items);
            if (!found)
            {
                return ([], 0, false, Failure(mapping.Tool, $"response has no list at \"{mapping.Items}\""));
            }

            var more = mapping.More.Length > 0 && McpMapping.String(McpMapping.Lookup(body, mapping.More)) is "true";
            return (
                [.. entries.Select(entry => Listed(mapping, name, entry)).OfType<Symbol>()],
                entries.Count,
                more,
                null
            );
        }
        catch (InvalidDataException error)
        {
            return ([], 0, false, Failure(mapping.Tool, error.Message, inner: error));
        }
    }

    /// <summary>A listed symbol, when the name fits it; a namespace has no callers or references of its own.</summary>
    private static Symbol? Listed(SymbolsMapping mapping, SymbolName name, McpMapping.Entry entry)
    {
        string Field(string path) => path.Length is 0 ? "" : McpMapping.String(entry.Field(path));
        var qualified = Field(mapping.Qualified);
        var handle = Field(mapping.Value);
        if (handle.Length is 0 || Field(mapping.Kind) is "Namespace")
        {
            return null;
        }

        var fit = name.Of(qualified, Field(mapping.Name));
        return fit is SymbolName.Fit.None
            ? null
            : new(
                fit,
                SymbolName.Unparametrized(qualified),
                SymbolName.Plain(qualified),
                handle,
                mapping.Path.Length is 0 || Field(mapping.Path).Length > 0
            );
    }

    /// <summary>
    /// Where a walk starts: the names of the symbols the query stands for, so that a short name walks as its full one.
    /// </summary>
    private async Task<Named> WalkStartAsync(
        ProviderRequest request,
        CapabilityMapping walk,
        IReadOnlyDictionary<string, string> prepared,
        CancellationToken cancellationToken
    )
    {
        if (!_plans.TryGetValue(walk.Walk, out var plan) || plan.Calls[0].Mapping.Overloads is null)
        {
            return new(true, []);
        }

        var asked = new ProviderRequest(walk.Walk, request.Query, Limit: 1);
        var values = Values(asked, 1);
        foreach (var (key, value) in prepared)
        {
            values[key] = value;
        }

        return await NamedAsync(asked, plan.Calls[0], values, 1, cancellationToken).ConfigureAwait(false);
    }
}
