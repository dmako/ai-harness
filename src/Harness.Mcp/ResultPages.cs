using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Harness.Core.Serialization;

namespace Harness.Mcp;

/// <summary>
/// Paging of a list result (TASK-0248): an opaque <c>cursor</c> in, <c>next_cursor</c>, <c>total</c> and
/// <c>truncated</c> out, as MCP pages its own <c>*/list</c> methods. A page holds at most <c>limit</c> items and
/// stops before its JSON text would exceed the response budget (<c>[mcp] response_bytes</c>), so a result stays
/// under an MCP client's tool-output limit however long its items are.
/// </summary>
internal static class ResultPages
{
    /// <summary>How many matches one search reads to page through and count (<c>total</c>).</summary>
    public const int Scan = 5000;

    /// <summary>Room kept for the paging fields (next_cursor, total, truncated) and their separators.</summary>
    private const int PagingBytes = 160;
    private const string Version = "1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Where a page starts and when the first page was read.</summary>
    public sealed record Position(int Offset, DateTimeOffset Snapshot);

    /// <summary>One page: the item views it holds, and how far it got.</summary>
    public sealed record Page(IReadOnlyList<object> Items, int Next, bool Truncated)
    {
        public bool More(int total) => Next < total;
    }

    /// <summary>
    /// The key of a query: the tool and its arguments, except the paging ones (cursor, limit), so a cursor only
    /// continues the query it came from.
    /// </summary>
    public static string QueryKey(string tool, IDictionary<string, JsonElement>? arguments)
    {
        var text = new StringBuilder(tool);
        foreach (
            var (name, value) in (arguments ?? new Dictionary<string, JsonElement>()).OrderBy(
                pair => pair.Key,
                StringComparer.Ordinal
            )
        )
        {
            if (name is "cursor" or "limit")
            {
                continue;
            }

            text.Append('\n').Append(name).Append('=').Append(value.GetRawText());
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    /// <summary>The position a cursor names; no cursor starts a new query now.</summary>
    /// <exception cref="ArgumentException">The cursor is malformed or belongs to another query.</exception>
    public static Position Start(string cursor, string queryKey, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(cursor))
        {
            return new Position(0, now);
        }

        string[] parts;
        try
        {
            parts = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor.Trim())).Split('|');
        }
        catch (FormatException)
        {
            throw Malformed();
        }

        if (
            parts.Length is not 4
            || parts[0] != Version
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
        )
        {
            throw Malformed();
        }

        if (parts[2] != queryKey)
        {
            throw new ArgumentException(
                "cursor belongs to a different query: pass it only with the same arguments it was returned for, or search again without cursor"
            );
        }

        return new Position(offset, DateTimeOffset.FromUnixTimeSeconds(seconds));
    }

    /// <summary>The cursor that continues a query at offset.</summary>
    public static string Cursor(string queryKey, int offset, DateTimeOffset snapshot) =>
        Base64Url.EncodeToString(
            Encoding.UTF8.GetBytes(
                string.Join(
                    '|',
                    Version,
                    offset.ToString(CultureInfo.InvariantCulture),
                    queryKey,
                    snapshot.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
                )
            )
        );

    /// <summary>The UTF-8 length of a value's JSON text, as a tool result writes it.</summary>
    public static int Bytes(object? value) =>
        Encoding.UTF8.GetByteCount(
            value is System.Text.Json.Nodes.JsonNode node
                ? node.ToJsonString(JsonOptions)
                : HarnessJson.Serialize(value, JsonOptions)
        );

    /// <summary>A JSON node's text, as a tool result writes it.</summary>
    public static string Text(System.Text.Json.Nodes.JsonNode node) => node.ToJsonString(JsonOptions);

    /// <summary>
    /// Takes up to limit items from offset whose views fit in the budget beside the rest of the result (envelope:
    /// its JSON without the items). The first item of a page that alone exceeds the budget is passed to fit with
    /// the bytes left, which returns a smaller view of it, so every page advances.
    /// </summary>
    public static Page Take<T>(
        IReadOnlyList<T> items,
        int offset,
        int limit,
        int budget,
        int envelope,
        Func<T, object> view,
        Func<T, int, object> fit
    )
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(fit);
        var left = budget - envelope - PagingBytes;
        List<object> page = [];
        var index = Math.Clamp(offset, 0, items.Count);
        while (index < items.Count && page.Count < limit)
        {
            var item = view(items[index]);
            var size = Bytes(item) + (page.Count is 0 ? 0 : 1);
            if (size > left)
            {
                if (page.Count is not 0)
                {
                    return new Page(page, index, true);
                }

                page.Add(fit(items[index], Math.Max(left, 0)));
                return new Page(page, index + 1, true);
            }

            page.Add(item);
            left -= size;
            index++;
        }

        return new Page(page, index, false);
    }

    /// <summary>Text cut to at most maxBytes of JSON (escapes counted), ending with an ellipsis when cut.</summary>
    public static string Cut(string text, int maxBytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Bytes(text) <= maxBytes)
        {
            return text;
        }

        var (low, high) = (0, text.Length);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (Bytes(Shortened(text, middle)) <= maxBytes)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return Shortened(text, low);
    }

    private static string Shortened(string text, int length)
    {
        // never split a surrogate pair
        if (length > 0 && length < text.Length && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..length] + "…";
    }

    private static ArgumentException Malformed() =>
        new("cursor is malformed: pass a next_cursor exactly as a result returned it, or search again without cursor");
}
