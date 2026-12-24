using System.Globalization;
using System.Text.Json;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Core.Providers;
using Harness.Providers.Serialization;

namespace Harness.Providers.Mcp;

/// <summary>
/// Exact cyclomatic complexity from the loaded workspace (TASK-0245): the complexity call is asked for a batch of files,
/// and a batch whose answer reaches the call's item limit is split and asked again.
/// </summary>
public partial class GenericMcpProvider
{
    public string ComplexitySource =>
        _configuration.Complexity is { } mapping ? Source(mapping.Tool) : "";

    public int ComplexityBatch => Math.Max(1, _configuration.Complexity?.Batch ?? 1);

    public async Task<IReadOnlyList<MeasuredMember>?> ComplexityAsync(
        IReadOnlyList<string> files,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(files);
        if (
            _configuration.Complexity is not { } mapping
            || _configuration.Load is not { } load
            || Volatile.Read(ref _loaded) is null && !await HoldsWorkspaceAsync(cancellationToken).ConfigureAwait(false)
        )
        {
            return null;
        }

        var workspace = await LoadAsync(load, cancellationToken).ConfigureAwait(false);
        List<MeasuredMember> members = [];
        await MeasureAsync(mapping, workspace, files, members, cancellationToken).ConfigureAwait(false);
        return members;
    }

    private async Task MeasureAsync(
        ComplexityMapping mapping,
        string workspace,
        IReadOnlyList<string> files,
        List<MeasuredMember> members,
        CancellationToken cancellationToken
    )
    {
        if (files.Count is 0)
        {
            return;
        }

        var arguments = McpMapping.Arguments(
            mapping.Args,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["root"] = _root, ["load"] = workspace }
        );
        arguments[mapping.Files] = JsonSerializer.SerializeToElement(
            files.Select(file => Path.GetFullPath(Path.Combine(_root, file))).ToArray(),
            ProjectJsonContext.Default.StringArray
        );
        var result = await ObservedAsync(
                mapping.Tool,
                ReportedAsync(
                    "complexity",
                    files.Count == 1 ? files[0] : files.Count.ToString(CultureInfo.InvariantCulture) + " files",
                    _supervisor.CallToolAsync(mapping.Tool, arguments, cancellationToken)
                )
            )
            .ConfigureAwait(false);
        if (result.IsError is true)
        {
            throw McpMapping.ToolError(Name, mapping.Tool, result);
        }

        var items = McpMapping.Lookup(McpMapping.Body(result), mapping.Items);
        var count = items.ValueKind is JsonValueKind.Array ? items.GetArrayLength() : 0;
        if (mapping.Limit > 0 && count >= mapping.Limit && files.Count > 1)
        {
            // The answer may have been cut at the limit: each half asks again.
            var half = files.Count / 2;
            await MeasureAsync(mapping, workspace, files.Take(half).ToArray(), members, cancellationToken)
                .ConfigureAwait(false);
            await MeasureAsync(mapping, workspace, files.Skip(half).ToArray(), members, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        if (count is 0)
        {
            return;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (Member(mapping, item, files) is { } member)
            {
                members.Add(member);
            }
        }
    }

    /// <summary>One answer item as a member: its path relative to the root, its name as Type.Member.</summary>
    private MeasuredMember? Member(ComplexityMapping mapping, JsonElement item, IReadOnlyList<string> files)
    {
        string Field(string path) => path.Length is 0 ? "" : McpMapping.String(McpMapping.Lookup(item, path));
        var path = Field(mapping.Path);
        if (path.Length is 0 || !int.TryParse(Field(mapping.Value), CultureInfo.InvariantCulture, out var complexity))
        {
            return null;
        }

        var relative = Relative(path, files);
        var type = Field(mapping.Type);
        var name = Field(mapping.Name) is ".ctor" or ".cctor" ? type : Field(mapping.Name);
        _ = double.TryParse(
            Field(mapping.Maintainability),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var maintainability
        );
        return new(
            relative.Replace('\\', '/'),
            int.TryParse(Field(mapping.Line), CultureInfo.InvariantCulture, out var line) ? line : 0,
            type.Length is 0 ? name : type + "." + name,
            Field(mapping.Kind),
            complexity,
            (int)Math.Round(maintainability, MidpointRounding.AwayFromZero)
        );
    }

    /// <summary>
    /// The asked file the server's path names. Matched by its end, as the server may resolve links in the root
    /// (macOS's /var is /private/var); any other path is made relative to the root.
    /// </summary>
    private string Relative(string path, IReadOnlyList<string> files)
    {
        var slashed = path.Replace('\\', '/');
        return files.FirstOrDefault(file =>
                slashed.Equals(file, PathIdentity.Comparison)
                || slashed.EndsWith("/" + file, PathIdentity.Comparison)
            )
            ?? (Path.IsPathRooted(path) ? Path.GetRelativePath(_root, path) : path);
    }

    /// <summary>
    /// What stored answers name as their source: the tool, and the version the command pins (Package@1.2.3), if any. Not
    /// the version a running server reports: a sync without one would take the same answers for another tool's.
    /// </summary>
    private string Source(string tool)
    {
        var pinned = _configuration.Args.Select(arg => arg.Split('@')).FirstOrDefault(parts => parts.Length is 2)?[1];
        return string.Join(' ', new[] { Name, tool, pinned }.Where(part => part is { Length: > 0 }));
    }
}
