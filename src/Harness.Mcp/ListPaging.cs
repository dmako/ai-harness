using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Mcp;

/// <summary>
/// Pages the list of a tool's finished result (TASK-0250), as memory_search pages its own (TASK-0248): the result's
/// list keeps the items from the cursor's offset that fit the response budget beside the rest of the result, and the
/// result gains total, next_cursor while more remain, and truncated when the budget cut it short. An item larger than
/// the whole budget is shortened (its longest text cut, its longest lists trimmed) so the paging goes on.
/// </summary>
internal static class ListPaging
{
    /// <summary>One paged tool: its list, and the item field set true when an item was shortened (null: none).</summary>
    internal sealed record PagedList(string List, string? Mark = null);

    /// <summary>
    /// The tools whose list can outgrow a client's tool-output limit. Not here: memory_search (pages itself),
    /// get_context (its own byte budget), and the tools about one record or with a few short rows.
    /// </summary>
    internal static IReadOnlyDictionary<string, PagedList> Tools { get; } =
        new Dictionary<string, PagedList>(StringComparer.Ordinal)
        {
            ["goals_current"] = new("memories"),
            ["constraints_current"] = new("memories"),
            ["decisions_for"] = new("memories"),
            ["memory_proposals"] = new("proposals"),
            ["task_blueprints"] = new("blueprints"),
            ["architecture_findings"] = new("groups"),
            ["search_project"] = new("results"),
            ["package_api"] = new("results"),
            ["scm_list_merge_requests"] = new("merge_requests"),
            ["scm_get_projects"] = new("projects"),
            ["scm_get_merge_request_comments"] = new("comments"),
            ["scm_get_merge_request_diff"] = new("files", "truncated"),
        };

    private const int ShortField = 80;

    /// <summary>
    /// The page of a paged tool's result (content: its JSON object); null when the tool is not paged or its result
    /// has no list.
    /// </summary>
    /// <exception cref="ArgumentException">The cursor is malformed or belongs to another query.</exception>
    public static JsonObject? Page(
        string tool,
        IDictionary<string, JsonElement>? arguments,
        JsonElement content,
        int budget
    )
    {
        if (
            !Tools.TryGetValue(tool, out var paged)
            || content.ValueKind is not JsonValueKind.Object
            || JsonNode.Parse(content.GetRawText()) is not JsonObject root
            || root[paged.List] is not JsonArray list
        )
        {
            return null;
        }

        var key = ResultPages.QueryKey(tool, arguments);
        var cursor =
            arguments is not null
            && arguments.TryGetValue("cursor", out var given)
            && given.ValueKind is JsonValueKind.String
                ? given.GetString()!
                : "";
        var position = ResultPages.Start(cursor, key, DateTimeOffset.UtcNow);
        List<JsonNode> items = [.. list.Select(item => item?.DeepClone()).OfType<JsonNode>()];
        var total = items.Count;
        root[paged.List] = new JsonArray();
        root["total"] = total;
        var page = ResultPages.Take(
            items,
            position.Offset,
            int.MaxValue,
            budget,
            ResultPages.Bytes(root),
            item => item,
            (item, bytes) => Fit(item, bytes, paged.Mark)
        );
        root[paged.List] = new JsonArray([.. page.Items.Cast<JsonNode>()]);
        if (page.More(total))
        {
            root["next_cursor"] = ResultPages.Cursor(key, page.Next, position.Snapshot);
        }

        if (page.Truncated)
        {
            root["truncated"] = true;
        }

        return root;
    }

    /// <summary>
    /// An item shortened to at most bytes of JSON: its biggest text cut or its biggest list trimmed, again and again;
    /// what still does not fit keeps only its short fields. Marked with mark when given.
    /// </summary>
    internal static JsonNode Fit(JsonNode item, int bytes, string? mark)
    {
        var node = item.DeepClone();
        if (mark is not null && node is JsonObject marked)
        {
            marked[mark] = true;
        }

        for (var round = 0; round < 256; round++)
        {
            var excess = ResultPages.Bytes(node) - bytes;
            if (excess <= 0)
            {
                return node;
            }

            var biggest = Biggest(node);
            if (biggest is null)
            {
                break;
            }

            var (target, size) = biggest.Value;
            if (target is JsonArray array)
            {
                // trim from the end, keeping the first element
                var removed = 0;
                while (array.Count > 1 && removed < excess)
                {
                    removed += ResultPages.Bytes(array[^1]) + 1;
                    array.RemoveAt(array.Count - 1);
                }
            }
            else if (target.GetValue<string>() is { } text)
            {
                var keep = Math.Max(size - excess - 8, 0);
                JsonNode cut = JsonValue.Create(ResultPages.Cut(text, keep));
                switch (target.Parent)
                {
                    case JsonObject parent:
                        parent[target.GetPropertyName()] = cut;
                        break;
                    case JsonArray parent:
                        parent[target.GetElementIndex()] = cut;
                        break;
                }
            }
        }

        return ResultPages.Bytes(node) <= bytes ? node : Skeleton(node, mark);
    }

    /// <summary>The biggest string, or list of more than one element, inside node by JSON size.</summary>
    private static (JsonNode Node, int Bytes)? Biggest(JsonNode node)
    {
        (JsonNode Node, int Bytes)? best = null;
        void Visit(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject value:
                    foreach (var (_, child) in value)
                    {
                        Visit(child);
                    }

                    break;
                case JsonArray value:
                    if (value.Count > 1 && ResultPages.Bytes(value) is var size && size > (best?.Bytes ?? 0))
                    {
                        best = (value, size);
                    }

                    foreach (var child in value)
                    {
                        Visit(child);
                    }

                    break;
                case JsonValue value when value.GetValueKind() is JsonValueKind.String:
                    var length = ResultPages.Bytes(value);
                    // a string longer than the ellipsis it would become
                    if (value.Parent is not null && length > 8 && length > (best?.Bytes ?? 0))
                    {
                        best = (value, length);
                    }

                    break;
            }
        }

        Visit(node);
        return best;
    }

    /// <summary>
    /// What is left of an item nothing else shortened enough: every field kept, so it still matches its schema, with
    /// each text cut short and each list emptied.
    /// </summary>
    private static JsonNode Skeleton(JsonNode node, string? mark)
    {
        var kept = Bare(node);
        if (mark is not null && kept is JsonObject value)
        {
            value[mark] = true;
        }

        return kept;
    }

    private static JsonNode Bare(JsonNode node) =>
        node switch
        {
            JsonObject value => new JsonObject(
                value.Select(pair => KeyValuePair.Create(pair.Key, pair.Value is null ? null : Bare(pair.Value)))
            ),
            JsonArray => new JsonArray(),
            JsonValue value when value.GetValueKind() is JsonValueKind.String => JsonValue.Create(
                ResultPages.Cut(value.GetValue<string>(), ShortField)
            ),
            _ => node.DeepClone(),
        };
}
