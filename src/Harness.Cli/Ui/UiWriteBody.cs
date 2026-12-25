using System.Text.Json.Nodes;
using Harness.Core.Web;

namespace Harness.Cli.Ui;

internal sealed class UiWriteBody
{
    private readonly Dictionary<string, JsonNode?> _values;

    internal UiWriteBody(JsonObject body, params string[] fields)
    {
        _values = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in body)
        {
            if (!fields.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new UiRequestException(400, "invalid request body: unknown field \"" + name + "\"");
            }
            if (!_values.TryAdd(name, value))
            {
                throw new UiRequestException(400, "invalid request body: repeated field \"" + name + "\"");
            }
            if (!Valid(name, value))
            {
                throw new UiRequestException(400, "invalid request body: wrong type for \"" + name + "\"");
            }
        }
    }

    private static bool Valid(string name, JsonNode? value) =>
        value is null
        || (
            name.ToUpperInvariant() switch
            {
                "TASK" or "EDIT" => value is JsonObject,
                "PROJECT_IDS"
                or "DEPENDS_ON"
                or "ACCEPTANCE"
                or "SUPERSEDES"
                or "EXIT"
                or "ORDER"
                or "ALIASES"
                or "WORKSPACES"
                or "PROJECTS"
                or "PACKAGES"
                or "VALUES"
                or "HOSTS" => Strings(value),
                // the sidebar's member order: a list of ids per workspace id
                "MEMBERS" => value is JsonObject lists
                    && lists.All(pair => pair.Value is not null && Strings(pair.Value)),
                // a task's paths, or a memory's one scope
                "SCOPE" => Strings(value) || value is JsonValue one && one.TryGetValue<string>(out _),
                "KEEP_BOTH" or "DRY_RUN" or "FORCE" or "ENABLED" or "SYNC" or "ALLOW" or "PREVIEW" or "CLEAR" => value
                    is JsonValue flag
                    && flag.TryGetValue<bool>(out _),
                "HIDE_DONE_DAYS" => value is JsonValue number && number.TryGetValue<int>(out _),
                _ => value is JsonValue text && text.TryGetValue<string>(out _),
            }
        );

    private static bool Strings(JsonNode value) =>
        value is JsonArray items
        && items.All(item => item is null || item is JsonValue scalar && scalar.TryGetValue<string>(out _));

    internal string Text(string name) => _values.GetValueOrDefault(name)?.GetValue<string>() ?? "";

    internal string? Optional(string name) => _values.GetValueOrDefault(name)?.GetValue<string>();

    internal bool Flag(string name) => _values.GetValueOrDefault(name)?.GetValue<bool>() ?? false;

    internal int? Number(string name) => _values.GetValueOrDefault(name)?.GetValue<int>();

    internal string[] List(string name) =>
        _values.GetValueOrDefault(name) switch
        {
            null => [],
            JsonArray items => items.Select(n => n?.GetValue<string>() ?? "").ToArray(),
            _ => throw new UiRequestException(400, "invalid request body: wrong type for \"" + name + "\""),
        };

    /// <summary>A list of strings, or null when the field is not given.</summary>
    internal string[]? OptionalList(string name) => _values.GetValueOrDefault(name) is null ? null : List(name);

    internal JsonObject? Object(string name) => _values.GetValueOrDefault(name)?.AsObject();
}
