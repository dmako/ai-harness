using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Tools;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    private const int SideEffectRows = 20;
    private const int MaxSideEffectRows = 500;

    /// <summary>
    /// Architecture › Side effects (TASK-0283): the C# members the last syncs found changing state, as
    /// roslyn-backed-mcp's find_type_mutations reported them, with their mutation scopes, callers and configured level;
    /// a page of them (<c>offset</c>, <c>limit</c>, only those with a <c>scope</c>), the highest level first. Without
    /// answers (turned off, no provider, no sync yet, a failed one) <c>state</c> and <c>reason</c> say why.
    /// </summary>
    private JsonObject SideEffects(JsonObject project, UiReadRequest request)
    {
        var id = UiProjectCatalog.Text(project, "id");
        var root = UiProjectCatalog.Text(project, "root");
        var offset = Count(request, "offset", 0, 0, int.MaxValue);
        var limit = Count(request, "limit", SideEffectRows, 1, MaxSideEffectRows);
        var scope = request.Parameter("scope");
        HarnessConfiguration configuration;
        var unreadable = "";
        try
        {
            configuration = ConfigurationLoader
                .LoadFiles(lifecycle.GlobalConfigurationPath, ConfigurationPaths.ProjectPath(root))
                .Value;
        }
        catch (InvalidDataException error)
        { /* The findings keep the default levels too. */
            configuration = new();
            unreadable = error.Message;
        }

        var levels = configuration.Architecture.Mutations;
        var provider = configuration.Providers.Values.Any(p => p.IsEnabled() && p.Mutations is not null);
        var measurement = id.Length > 0 ? MutationStore.For(lifecycle.GlobalConfigurationPath, id).Load() : null;
        var (state, reason, fix) = SideEffectsState(levels.Enabled, provider, measurement);
        JsonObject? enable = null;
        if (state is "unavailable")
        {
            var (blocked, offer) = unreadable.Length > 0 ? (unreadable, null) : SideEffectsSwitch(root);
            reason += blocked.Length > 0 ? "; " + blocked : "";
            enable = offer;
        }
        var members = levels.Enabled ? measurement?.AllMembers() ?? [] : [];
        var rows = SideEffectsReader.Rows(members, levels);
        var shown = scope.Length is 0
            ? rows
            : rows.Where(row => row.Member.Scopes.Contains(scope, StringComparer.Ordinal)).ToArray();
        var page = shown.Skip(offset).Take(limit).ToArray();
        JsonObject answer = new()
        {
            ["state"] = state,
            ["reason"] = reason,
            ["fix"] = fix,
            ["enable"] = enable,
            ["source"] = measurement?.Source ?? "",
            ["measured_at"] = measurement?.MeasuredAt ?? "",
            ["commit"] = measurement?.Commit ?? "",
            ["files"] = measurement?.Files.Count ?? 0,
            ["total"] = measurement?.Total ?? 0,
            ["types"] = measurement?.Files.Values.Sum(file => file.Types) ?? 0,
            ["cut"] = measurement?.Files.Values.Sum(file => file.Cut) ?? 0,
            ["scopes"] = new JsonArray(
                MutationScopes
                    .All.Select(name =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["scope"] = name,
                                ["members"] = members.Count(member =>
                                    member.Scopes.Contains(name, StringComparer.Ordinal)
                                ),
                                ["level"] = levels.LevelOf(name),
                            }
                    )
                    .ToArray()
            ),
            ["members"] = shown.Count,
            ["rows"] = new JsonArray(page.Select(row => (JsonNode)SideEffectRow(row.Member, row.Level)).ToArray()),
            ["more"] = (long)offset + page.Length < shown.Count,
        };
        return answer;
    }

    /// <summary>Why the side effects are (partly) unavailable, and what fixes it; ready answers no reason.</summary>
    private static (string State, string? Reason, string? Fix) SideEffectsState(
        bool enabled,
        bool provider,
        MutationMeasurement? measurement
    )
    {
        if (!enabled)
        {
            return ("off", "turned off in the configuration ([architecture.mutations] enabled = false)", null);
        }

        if (measurement is null)
        {
            return provider
                ? (
                    "waiting",
                    "no sync has asked about the C# types yet; syncs ask while a roslyn-backed-mcp server holds the"
                        + " workspace (an agent session, or the fix)",
                    MutationStore.Fix
                )
                : (
                    "unavailable",
                    "they come from roslyn-backed-mcp's find_type_mutations, and no enabled provider here answers it",
                    null
                );
        }

        var files = measurement.Files.Count.ToString(CultureInfo.InvariantCulture);
        var total = measurement.Total.ToString(CultureInfo.InvariantCulture);
        var stale = provider ? "" : "; roslyn-backed-mcp is no longer enabled here, so these are its last answers";
        if (measurement.Failed)
        {
            return (
                "failed",
                $"asked for {files} of {total} C# files; then it failed: {measurement.Waiting}{stale}",
                MutationStore.Fix
            );
        }

        if (measurement.Files.Count < measurement.Total)
        {
            var server = measurement.Waiting?.Contains("server", StringComparison.Ordinal) is true;
            return (
                "partial",
                $"asked for {files} of {total} C# files; the rest wait for a later sync: {measurement.Waiting}{stale}",
                server ? MutationStore.Fix : null
            );
        }

        return ("ready", stale.Length is 0 ? null : stale[2..], null);
    }

    /// <summary>
    /// Whether switching Roslyn-Backed-MCP on for this machine would answer this project's side effects (TASK-0291):
    /// the switch to offer (the tool and the global configuration it changes), else why it would not work.
    /// </summary>
    private (string Blocked, JsonObject? Enable) SideEffectsSwitch(string root)
    {
        var tool = DetectTools().First(t => t.Name is MachineTools.Roslyn);
        if (tool.State is MachineTools.Missing)
        {
            return ($"{tool.Title} is not installed: {tool.Hint}", null);
        }

        // a project's table replaces the machine's of the same name, whatever the machine's says
        var table = tool.Table ?? tool.Name;
        var project = ConfigurationPaths.ProjectPath(root);
        if (ConfigurationLoader.LoadFiles("", project).Value.Providers.TryGetValue(table, out var own))
        {
            var says = own.IsEnabled() ? "does not offer it" : "turns it off";
            return (
                $"this project's {project} {says} ([providers.{table}]), and replaces the machine's, so switching it on"
                    + " for the machine would have no effect: change that file",
                null
            );
        }

        var global = lifecycle.GlobalConfigurationPath;
        var machine = ConfigurationLoader.LoadFiles(global, "").Value.Providers.GetValueOrDefault(table);
        if (machine is not null && (machine.Mutations is null || machine.IsEnabled()))
        {
            return ($"[providers.{table}] in {global} does not offer it: change that file", null);
        }

        return ("", new JsonObject { ["tool"] = tool.Name, ["config"] = global });
    }

    private static JsonObject SideEffectRow(MutatingMember member, string? level) =>
        new()
        {
            ["type"] = member.Type,
            ["name"] = member.Name,
            ["kind"] = member.Kind,
            ["path"] = member.Path,
            ["line"] = member.Line,
            ["scopes"] = new JsonArray(member.Scopes.Select(scope => (JsonNode?)scope).ToArray()),
            ["callers"] = member.Callers,
            ["later"] = member.Later,
            ["level"] = level,
        };
}
