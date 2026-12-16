using System.Globalization;
using System.Text.Json;
using Harness.Core.Memory;
using Harness.Core.Projects;
using Harness.Core.Serialization;

namespace Harness.Mcp.Memory;

internal static class MemoryTools
{
    public static async Task<object> CallAsync(
        string name,
        IDictionary<string, JsonElement>? arguments,
        IMemorySession session,
        string caller,
        CancellationToken cancellationToken,
        int responseBytes = HarnessRuntime.DefaultResponseBytes
    )
    {
        var args = new Arguments(arguments, name);
        return name switch
        {
            "memory_put" => Put(await session.PutMemoryAsync(PutInput(args, caller), cancellationToken)),
            "memory_supersede" => await SupersedeAsync(args, session, caller, cancellationToken),
            "memory_get" => MemoryViews.Detail(
                await session.ReadMemoryAsync(args.String("id"), args.Boolean("history"), cancellationToken)
            ),
            "memory_search" => await SearchPageAsync(arguments, args, session, responseBytes, cancellationToken),
            "goals_current" or "constraints_current" or "decisions_for" => await SearchAsync(
                name,
                args,
                session,
                cancellationToken
            ),
            "memory_propose" => await ProposeAsync(args, session, caller, cancellationToken),
            "memory_proposals" => new JsonObjectMap
            {
                ["proposals"] = (
                    await session.ListProposalsAsync(args.String("status"), args.Integer("limit"), cancellationToken)
                )
                    .Select(MemoryViews.Proposal)
                    .ToArray(),
            },
            "memory_review" => await ReviewAsync(args, session, caller, cancellationToken),
            _ => throw new InvalidOperationException("Unknown memory tool."),
        };
    }

    private static MemoryInput PutInput(Arguments args, string caller) =>
        new()
        {
            Type = MemoryText.ParseType(args.String("type")),
            Content = args.String("content"),
            Scope = MemoryScope.Parse(args.String("scope")),
            Source = new MemorySource(args.String("source_type"), args.String("source_ref"), caller),
            Confidence = args.Number("confidence"),
            ValidUntil = Expiry(args.String("valid_until")),
            Supersedes = args.Array("supersedes"),
            SupersedeReason = args.String("reason"),
            Force = args.Boolean("force"),
        };

    private static async Task<Dictionary<string, object?>> SupersedeAsync(
        Arguments args,
        IMemorySession session,
        string caller,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(args.String("reason")))
        {
            throw new ArgumentException("reason is required: say why the old memory no longer holds");
        }

        return Put(
            await session.SupersedeMemoryAsync(
                args.String("id"),
                new MemoryInput
                {
                    Type = args.OptionalType(),
                    Content = args.String("content"),
                    Scope = args.OptionalScope(),
                    Source = new MemorySource(args.String("source_type"), args.String("source_ref"), caller),
                    SupersedeReason = args.String("reason"),
                },
                cancellationToken
            )
        );
    }

    /// <summary>memory_search, or the goals, constraints or decisions that apply to a scope.</summary>
    private static async Task<Dictionary<string, object?>> SearchAsync(
        string name,
        Arguments args,
        IMemorySession session,
        CancellationToken cancellationToken
    )
    {
        if (name is "decisions_for" && string.IsNullOrWhiteSpace(args.String("scope")))
        {
            throw new ArgumentException(
                "scope is required (project (default), path:<dir or file>, subsystem:<name> or branch:<name>)"
            );
        }

        var list = await session.SearchMemoryAsync(SearchQuery(name, args), cancellationToken);
        return SearchOutput(list, list.Memories.Select(MemoryViews.Memory).ToArray());
    }

    /// <summary>
    /// memory_search, one page at a time (TASK-0248): up to limit memories from the cursor's offset that fit the
    /// response budget, with total, next_cursor while more remain, and truncated when the budget cut the page short.
    /// </summary>
    private static async Task<Dictionary<string, object?>> SearchPageAsync(
        IDictionary<string, JsonElement>? arguments,
        Arguments args,
        IMemorySession session,
        int responseBytes,
        CancellationToken cancellationToken
    )
    {
        var key = ResultPages.QueryKey("memory_search", arguments);
        var position = ResultPages.Start(args.String("cursor"), key, DateTimeOffset.UtcNow);
        var limit = args.Integer("limit") is var given and > 0 ? Math.Min(given, 100) : 20;
        var full = Detail(args.String("detail"));
        var list = await session.SearchMemoryAsync(
            SearchQuery("memory_search", args) with
            {
                Limit = ResultPages.Scan,
            },
            cancellationToken
        );
        var output = SearchOutput(list, []);
        var total = list.Memories.Count;
        output["total"] = total;
        var snapshot = new MemoryTimestamp(position.Snapshot);
        if (position.Offset > 0 && list.Memories.Any(memory => memory.UpdatedAt.CompareTo(snapshot) > 0))
        {
            output["note"] = Joined(
                output.GetValueOrDefault("note") as string,
                "knowledge changed since the first page: this page may skip or repeat memories; search again without cursor for a consistent list"
            );
        }

        // set before the page is measured, so the budget counts it
        if (
            !full
            && list.Memories.Skip(position.Offset).Take(limit).Any(memory => memory.Content.Length > SummaryLength)
        )
        {
            output["hint"] = Joined(
                output.GetValueOrDefault("hint") as string,
                $"a summary shows a memory's first {SummaryLength} characters, cut ones ending in …: memory_get gives one in full, detail \"full\" all of them"
            );
        }

        var page = ResultPages.Take(
            list.Memories,
            position.Offset,
            limit,
            responseBytes,
            ResultPages.Bytes(output),
            full ? MemoryViews.Memory : Summary,
            Fitted
        );
        output["memories"] = page.Items.ToArray();
        if (page.More(total))
        {
            output["next_cursor"] = ResultPages.Cursor(key, page.Next, position.Snapshot);
        }

        if (page.Truncated)
        {
            output["truncated"] = true;
        }

        return output;
    }

    /// <summary>How many characters of a memory's content the summary view shows.</summary>
    internal const int SummaryLength = 120;

    /// <summary>Whether detail asks for the full view; summary (the default) is the compact one.</summary>
    private static bool Detail(string detail) =>
        detail.Trim() switch
        {
            "" or "summary" => false,
            "full" => true,
            _ => throw new ArgumentException($"detail must be summary or full, got {HarnessJson.Serialize(detail)}"),
        };

    /// <summary>
    /// The compact view of memory_search (TASK-0249): id, type, scope (left out when it is project, the default) and
    /// the content's first characters; memory_get or detail "full" gives the rest.
    /// </summary>
    private static Dictionary<string, object?> Summary(MemoryRecord memory)
    {
        var content = memory.Content.ReplaceLineEndings(" ").Trim();
        Dictionary<string, object?> view = new(StringComparer.Ordinal)
        {
            ["id"] = memory.Id,
            ["type"] = memory.Type,
            ["content"] = content.Length <= SummaryLength ? content : Shortened(content),
        };
        if (memory.Scope != MemoryScope.Project)
        {
            view["scope"] = memory.Scope.ToString();
        }

        return view;
    }

    /// <summary>The first SummaryLength characters, back to the last word end when one is near, and an ellipsis.</summary>
    private static string Shortened(string content)
    {
        var length = SummaryLength;
        if (char.IsHighSurrogate(content[length - 1]))
        {
            length--;
        }

        var space = content.AsSpan(0, length).LastIndexOf(' ');
        return (space >= SummaryLength * 3 / 4 ? content[..space] : content[..length]).TrimEnd() + "…";
    }

    /// <summary>A memory too long for a page on its own: its content cut to fit, the rest left to memory_get.</summary>
    private static Dictionary<string, object?> Fitted(MemoryRecord memory, int bytes)
    {
        var view = MemoryViews.Memory(memory with { Content = "" });
        view["content_truncated"] = true;
        view["content"] = ResultPages.Cut(memory.Content, Math.Max(bytes - ResultPages.Bytes(view), 0));
        return view;
    }

    private static string Joined(string? first, string second) =>
        string.IsNullOrEmpty(first) ? second : first + "\n" + second;

    private static Dictionary<string, object?> SearchOutput(MemorySearchResult list, object[] memories)
    {
        Dictionary<string, object?> output = new(StringComparer.Ordinal) { ["memories"] = memories };
        MemoryViews.Add(output, "scope", list.Scope);
        MemoryViews.Add(output, "branch", list.Branch);
        MemoryViews.Add(output, "note", list.Note);
        MemoryViews.Add(output, "hint", list.Hint);
        if (list.Elsewhere.Count > 0)
        {
            output["elsewhere"] = list.Elsewhere.Select(MemoryViews.Found).ToArray();
        }

        return output;
    }

    private static MemoryQuery SearchQuery(string name, Arguments args)
    {
        string[] types = name switch
        {
            "goals_current" => ["goal"],
            "constraints_current" => ["constraint"],
            "decisions_for" => [.. MemoryText.AreaTypes],
            _ => args.Array("types").Select(MemoryText.ParseType).ToArray(),
        };
        return new MemoryQuery
        {
            Text = args.String("query"),
            Types = types,
            Scope = string.IsNullOrWhiteSpace(args.String("scope")) ? null : MemoryScope.Parse(args.String("scope")),
            IncludeInactive = args.Boolean("include_inactive"),
            Limit = name is "memory_search" ? Math.Clamp(args.Integer("limit"), 0, 100) : 100,
        };
    }

    private static async Task<Dictionary<string, object?>> ProposeAsync(
        Arguments args,
        IMemorySession session,
        string caller,
        CancellationToken cancellationToken
    )
    {
        var proposed = await session.ProposeMemoryAsync(
            new MemoryProposalInput(
                MemoryText.ParseType(args.String("type")),
                args.String("content"),
                MemoryScope.Parse(args.String("scope")),
                new MemorySource("agent", args.String("source_ref"), caller),
                args.String("rationale"),
                args.String("supersedes").Trim()
            ),
            cancellationToken
        );
        Dictionary<string, object?> output = new(StringComparer.Ordinal) { ["status"] = proposed.Status };
        if (proposed.Memory is not null)
        {
            output["memory"] = MemoryViews.Memory(proposed.Memory);
        }

        if (proposed.Proposal is not null)
        {
            output["proposal"] = MemoryViews.Proposal(proposed.Proposal);
        }

        if (proposed.Related.Count > 0)
        {
            output["related"] = proposed.Related.Select(MemoryViews.Similar).ToArray();
        }

        output["hint"] = proposed.Status switch
        {
            "proposed" => "Waiting for the user's approval; mention it to them."
                + (
                    proposed.Related.Count > 0
                        ? " It resembles current memories (related); approving may supersede one."
                        : ""
                ),
            "already_memory" => "An equivalent current memory already exists; nothing proposed.",
            _ => "The same proposal is already waiting for approval.",
        };
        return output;
    }

    /// <summary>Rejects the proposal, or approves it (possibly needing a decision against similar memories).</summary>
    private static async Task<object> ReviewAsync(
        Arguments args,
        IMemorySession session,
        string caller,
        CancellationToken cancellationToken
    )
    {
        var action = args.String("action").Trim();
        if (action.Equals("reject", StringComparison.OrdinalIgnoreCase))
        {
            var rejected = await session.RejectMemoryAsync(
                args.String("id"),
                caller,
                args.String("note"),
                cancellationToken
            );
            return new JsonObjectMap { ["status"] = "rejected", ["proposal"] = MemoryViews.Proposal(rejected) };
        }
        if (!action.Equals("approve", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("action must be approve or reject");
        }

        var reviewed = await session.ApproveMemoryAsync(
            args.String("id"),
            new MemoryApprovalInput
            {
                Type = args.OptionalType(),
                Content = args.String("content"),
                Scope = args.OptionalScope(),
                Supersedes = args.Array("supersedes"),
                KeepBoth = args.Boolean("keep_both"),
                By = caller,
                Note = args.String("note"),
            },
            cancellationToken
        );
        return Reviewed(reviewed);
    }

    private static Dictionary<string, object?> Reviewed(MemoryApprovalResult reviewed)
    {
        Dictionary<string, object?> output = new(StringComparer.Ordinal)
        {
            ["status"] = reviewed.Status,
            ["proposal"] = MemoryViews.Proposal(reviewed.Proposal),
        };
        if (reviewed.Memory is not null)
        {
            output["memory"] = MemoryViews.Memory(reviewed.Memory);
        }

        if (reviewed.Similar.Count > 0)
        {
            output["similar"] = reviewed.Similar.Select(MemoryViews.Similar).ToArray();
        }

        if (reviewed.Status is "needs_decision")
        {
            output["hint"] =
                "Not stored yet: it resembles current memories. Ask the user whether it replaces one (approve again with supersedes=[id]) or is separate (keep_both=true).";
        }

        return output;
    }

    private static Dictionary<string, object?> Put(MemoryPutResult result)
    {
        Dictionary<string, object?> output = new(StringComparer.Ordinal) { ["status"] = result.Status };
        if (result.Memory is not null)
        {
            output["memory"] = MemoryViews.Memory(result.Memory);
        }

        if (result.Similar.Count > 0)
        {
            output["similar"] = result.Similar.Select(MemoryViews.Similar).ToArray();
        }

        if (result.Superseded.Count > 0)
        {
            output["superseded"] = result.Superseded;
        }

        var hint = result.Status switch
        {
            "needs_decision" =>
                "Nothing stored: similar memories exist. If this replaces one, call memory_supersede with its id; if it says the same thing, do nothing; if it is genuinely different, call memory_put again with force=true.",
            "duplicate" => "An equivalent current memory already exists; it was reaffirmed, not duplicated.",
            _ => result.Hint,
        };
        MemoryViews.Add(output, "hint", hint);
        return output;
    }

    private static MemoryTimestamp? Expiry(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            if (
                DateTimeOffset.TryParseExact(
                    value,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal,
                    out var day
                )
            )
            {
                return new MemoryTimestamp(day);
            }

            return MemoryTimestamp.Parse(value);
        }
        catch (FormatException)
        {
            throw new ArgumentException(
                $"valid_until must be RFC 3339 (2026-01-31T12:00:00Z) or a date (2026-01-31), got {HarnessJson.Serialize(value)}"
            );
        }
    }

    private sealed class Arguments(IDictionary<string, JsonElement>? values, string tool)
    {
        public string String(string name) =>
            values is not null && values.TryGetValue(name, out var value) ? value.GetString()! : "";

        public bool Boolean(string name) =>
            values is not null && values.TryGetValue(name, out var value) && value.GetBoolean();

        public double? Number(string name) =>
            values is not null && values.TryGetValue(name, out var value) && value.ValueKind is not JsonValueKind.Null
                ? value.GetDouble()
                : null;

        public int Integer(string name)
        {
            if (values is null || !values.TryGetValue(name, out var value))
            {
                return 0;
            }

            var number = value.GetDouble();
            // Decode numeric arguments before applying the integer field range.
            if (number >= 9223372036854775808d || number <= -9223372036854775808d)
            {
                var formatted = number.ToString("G", CultureInfo.InvariantCulture);
                if (Math.Abs(number) < 1e21)
                {
                    formatted = decimal.Parse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture)
                        .ToString("0", CultureInfo.InvariantCulture);
                }
                else
                {
                    formatted = formatted.Replace('E', 'e');
                }

                var input = tool is "memory_search" ? "memorySearchInput" : "memoryProposalsInput";
                throw new ArgumentException(
                    $"json: cannot unmarshal number {formatted}}} overflows input field {input}.{name} of type int"
                );
            }
            return (int)Math.Clamp(number, int.MinValue, int.MaxValue);
        }

        public string[] Array(string name) =>
            values is not null && values.TryGetValue(name, out var value) && value.ValueKind is not JsonValueKind.Null
                ? value.EnumerateArray().Select(item => item.GetString()!).ToArray()
                : [];

        public MemoryScope? OptionalScope() => String("scope").Length is 0 ? null : MemoryScope.Parse(String("scope"));

        public string OptionalType() => String("type").Length is 0 ? "" : MemoryText.ParseType(String("type"));
    }
}
