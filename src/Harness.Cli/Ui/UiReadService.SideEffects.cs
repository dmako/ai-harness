using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Architecture.Mutations;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Tools;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    private const int SideEffectRows = 20;
    private const int MaxSideEffectRows = 500;

    /// <summary>What fixes a failure, on the page itself: its Ask again.</summary>
    private const string AskAgain = "Ask again starts the server, loads the workspace and asks for the rest";

    /// <summary>
    /// Architecture › Side effects (TASK-0283): the C# members the last syncs found changing state, as
    /// roslyn-backed-mcp's find_type_mutations reported them, with their mutation scopes, callers and configured level;
    /// a page of them (<c>offset</c>, <c>limit</c>, only those with a <c>scope</c>), the highest level first. Members
    /// that wait to be asked again keep their last answer and are <c>updating</c> (TASK-0338). Without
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
        var measuring = levels.Enabled && id.Length > 0 ? Measuring.State(id) : MeasureState.None;
        var (state, reason, fix) = SideEffectsState(levels.Enabled, provider, measurement, measuring);
        JsonObject? enable = null;
        if (state is "unavailable")
        {
            var (blocked, offer) = unreadable.Length > 0 ? (unreadable, null) : SideEffectsSwitch(root);
            reason += blocked.Length > 0 ? "; " + blocked : "";
            enable = offer;
        }
        var all = levels.Enabled ? measurement?.AllRows() ?? [] : [];
        var members = all.Select(row => row.Member).ToArray();
        var updating = all.Where(row => row.Updating)
            .Select(row => row.Member)
            .ToHashSet<MutatingMember>(ReferenceEqualityComparer.Instance);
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
            // whether the page can have the rest asked now
            ["askable"] = provider && state is "waiting" or "partial" or "failed",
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
            // how many of all members show their last answer until the new one is there
            ["updating"] = updating.Count,
            ["rows"] = new JsonArray(
                page.Select(row => (JsonNode)SideEffectRow(row.Member, row.Level, updating.Contains(row.Member)))
                    .ToArray()
            ),
            ["more"] = (long)offset + page.Length < shown.Count,
        };
        return answer;
    }

    /// <summary>
    /// Why the side effects are (partly) unavailable, and what fixes it; ready answers no reason. While the background
    /// measurer works on them they are measuring, whatever the last attempt ended with (TASK-0301).
    /// </summary>
    private static (string State, string? Reason, string? Fix) SideEffectsState(
        bool enabled,
        bool provider,
        MutationMeasurement? measurement,
        MeasureState measuring
    )
    {
        if (!enabled)
        {
            return ("off", "turned off in the configuration ([architecture.mutations] enabled = false)", null);
        }

        if (measuring is not MeasureState.None && measurement is not { Complete: true })
        {
            return ("measuring", MeasuringReason(measurement, measuring), null);
        }

        if (measurement is null)
        {
            return provider
                ? (
                    "waiting",
                    "the C# types were not asked about yet; the next sync has it done in the background",
                    null
                )
                : (
                    "unavailable",
                    "they come from roslyn-backed-mcp's find_type_mutations, and no enabled provider here answers it",
                    null
                );
        }

        var asked = Asked(measurement);
        var stale = provider ? "" : "; roslyn-backed-mcp is no longer enabled here, so these are its last answers";
        if (measurement.Failed)
        {
            return ("failed", $"{asked}; then it failed: {measurement.Waiting}{stale}", provider ? AskAgain : null);
        }

        if (measurement.Files.Count < measurement.Total)
        {
            // cut short with its last words still "being asked": the measurer or the computer ended
            var why = measurement.Waiting is null or MeasureQuestions.UnderWay ? "" : ": " + measurement.Waiting;
            return ("partial", $"{asked}; the rest wait for the next sync{why}{stale}", null);
        }

        if (!measurement.Complete)
        {
            return ("partial", $"{Outdated(measurement)} until the next sync has them counted again{stale}", null);
        }

        return ("ready", stale.Length is 0 ? null : stale[2..], null);
    }

    private static string Asked(MutationMeasurement measurement) =>
        $"asked for {measurement.Files.Count.ToString(CultureInfo.InvariantCulture)} of"
        + $" {measurement.Total.ToString(CultureInfo.InvariantCulture)} C# files";

    /// <summary>Which members show counts of an earlier state (TASK-0338).</summary>
    private static string Outdated(MutationMeasurement measurement)
    {
        var count = measurement.AllRows().Count(row => row.Updating);
        return count is 1
            ? "code that may call one member changed since its callers were counted; its last count is shown"
            : $"code that may call {count.ToString(CultureInfo.InvariantCulture)} members changed since their callers were"
                + " counted; their last counts are shown";
    }

    private static string MeasuringReason(MutationMeasurement? measurement, MeasureState measuring) =>
        (measuring, measurement) switch
        {
            (MeasureState.Queued, { } known) when known.Files.Count >= known.Total => Outdated(known)
                + " until they are updated in the background, which waits for its turn",
            (_, { } known) when known.Files.Count >= known.Total => Outdated(known)
                + " while they are being updated in the background",
            (MeasureState.Queued, null) => "waiting for its turn; it goes on by itself in the background",
            (MeasureState.Queued, _) => Asked(measurement)
                + "; the rest wait for their turn and go on by themselves in the background",
            (_, null) => "starting; it goes on by itself in the background",
            _ => Asked(measurement) + "; it goes on by itself in the background",
        };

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

    private static JsonObject SideEffectRow(MutatingMember member, string? level, bool updating) =>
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
            ["updating"] = updating,
            ["level"] = level,
        };
}
