using System.Globalization;
using System.Text.Json;
using Harness.Core.Architecture;
using Harness.Core.Providers;

namespace Harness.Providers.Mcp;

/// <summary>
/// Potential side effects from the loaded workspace (TASK-0283): the mutation call is asked about one type at a time,
/// by the position of its name, a batch of types at once. A type the workspace does not know (a stale position, a
/// file outside the solution) is left out; a server without the tool fails the question.
/// </summary>
public partial class GenericMcpProvider : IMutationProvider
{
    private bool? _offersMutations;

    public string MutationsSource =>
        _configuration.Mutations is { } mapping ? Name + " " + mapping.Tool + " " + PinnedVersion() : "";

    public int MutationsBatch => Math.Max(1, _configuration.Mutations?.Batch ?? 1);

    public async Task<IReadOnlyList<TypeMutations>?> MutationsAsync(
        IReadOnlyList<MutationTarget> types,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(types);
        if (
            _configuration.Mutations is not { } mapping
            || _configuration.Load is not { } load
            || Volatile.Read(ref _loaded) is null && !await HoldsWorkspaceAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            return null;
        }

        var workspace = await LoadAsync(load, cancellationToken).ConfigureAwait(false);
        await OffersMutationsAsync(mapping, cancellationToken).ConfigureAwait(false);
        var answers = await Task.WhenAll(
                types.Select(type => MutationsOfAsync(mapping, workspace, type, cancellationToken))
            )
            .ConfigureAwait(false);
        return answers.OfType<TypeMutations>().ToArray();
    }

    /// <summary>Whether the server offers the tool, asked once: an older server fails the question saying so.</summary>
    private async Task OffersMutationsAsync(MutationsMapping mapping, CancellationToken cancellationToken)
    {
        if (_offersMutations is null)
        {
            var client = await _supervisor.ClientAsync(cancellationToken).ConfigureAwait(false);
            var tools = await client.ListToolsAsync(cancellationToken).ConfigureAwait(false);
            _offersMutations = tools.Any(tool => tool.Name == mapping.Tool);
        }

        if (_offersMutations is false)
        {
            throw Failure(
                mapping.Tool,
                "the server does not offer " + mapping.Tool,
                "update it to a version that has the tool (Roslyn-Backed-MCP 5.5.0 or later)"
            );
        }
    }

    private async Task<TypeMutations?> MutationsOfAsync(
        MutationsMapping mapping,
        string workspace,
        MutationTarget type,
        CancellationToken cancellationToken
    )
    {
        var arguments = McpMapping.Arguments(
            mapping.Args,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["root"] = _root,
                ["load"] = workspace,
                ["file"] = Path.GetFullPath(Path.Combine(_root, type.Path)),
                ["line"] = type.Line.ToString(CultureInfo.InvariantCulture),
                ["column"] = type.Column.ToString(CultureInfo.InvariantCulture),
                ["type"] = type.Name,
            }
        );
        var result = await ObservedAsync(
                mapping.Tool,
                ReportedAsync(
                    "mutations",
                    type.Path + ":" + type.Line.ToString(CultureInfo.InvariantCulture) + " (" + type.Name + ")",
                    _supervisor.CallToolAsync(mapping.Tool, arguments, cancellationToken)
                )
            )
            .ConfigureAwait(false);
        if (result.IsError is true)
        {
            // A position the workspace does not resolve to a type (not in the solution, changed since): left out.
            var text = McpMapping.Text(result);
            if (
                text.Contains("\"NotFound\"", StringComparison.Ordinal)
                || text.Contains("\"InvalidArgument\"", StringComparison.Ordinal)
            )
            {
                return null;
            }

            throw McpMapping.ToolError(Name, mapping.Tool, result);
        }

        return Mutations(mapping, McpMapping.Body(result), type);
    }

    /// <summary>One answer as the type's members, with their paths relative to the root.</summary>
    internal TypeMutations Mutations(MutationsMapping mapping, JsonElement body, MutationTarget type)
    {
        var name = McpMapping.String(McpMapping.Lookup(body, mapping.Type));
        var items = McpMapping.Lookup(body, mapping.Items);
        List<MutatingMember> members = [];
        if (items.ValueKind is JsonValueKind.Array)
        {
            foreach (var item in items.EnumerateArray())
            {
                if (Member(mapping, item, name.Length > 0 ? name : type.Name, type) is { } member)
                {
                    members.Add(member);
                }
            }
        }

        var cut = McpMapping.Lookup(body, mapping.Truncated) is { ValueKind: JsonValueKind.True };
        return new(type.Path, name.Length > 0 ? name : type.Name, members, cut);
    }

    private MutatingMember? Member(MutationsMapping mapping, JsonElement item, string type, MutationTarget asked)
    {
        static string Field(JsonElement value, string path) =>
            path.Length is 0 ? "" : McpMapping.String(McpMapping.Lookup(value, path));
        var name = Field(item, mapping.Name);
        if (name.Length is 0)
        {
            return null;
        }

        var path = Field(item, mapping.Path);
        var relative = path.Length is 0 ? asked.Path : Relative(path, [asked.Path]).Replace('\\', '/');
        var scopes = McpMapping.Lookup(item, mapping.Scopes) is { ValueKind: JsonValueKind.Array } listed
            ? listed
                .EnumerateArray()
                .Select(McpMapping.String)
                .Where(scope => scope.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray()
            : [];
        var callers = McpMapping.Lookup(item, mapping.Callers) is { ValueKind: JsonValueKind.Array } calling
            ? calling.EnumerateArray().ToArray()
            : [];
        var later = mapping.Phase.Length is 0
            ? callers.Length
            : callers.Count(caller =>
                Field(caller, mapping.Phase).Equals("PostConstruction", StringComparison.OrdinalIgnoreCase)
            );
        return new(
            relative,
            int.TryParse(Field(item, mapping.Line), CultureInfo.InvariantCulture, out var line) ? line : 0,
            type,
            name is ".ctor" or ".cctor" ? type[(type.LastIndexOf('.', StringComparison.Ordinal) + 1)..] : name,
            Field(item, mapping.Kind),
            scopes,
            callers.Length,
            later
        );
    }
}
