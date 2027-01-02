using System.Text.Json.Nodes;
using Harness.Core.Tasks;
using Harness.Infrastructure.Workspaces;

namespace Harness.Infrastructure.Projects;

/// <summary>
/// harness ui's own choices, kept on this machine beside the global config (ui.json) so they reach every browser
/// and survive restarts: the Board's defaults (Machine › Board) and each project's Board choices. A project's sort
/// and done-age fall back to the defaults when it has none; its blueprint filter is its own only. A workspace's Board
/// (every member's tasks) keeps its choices the same way, with the members it shows instead of a blueprint.
/// </summary>
public sealed class UiPreferences(string globalDirectory)
{
    private string Path => System.IO.Path.Combine(globalDirectory, "ui.json");

    private JsonObject Load() => AtomicMachineFile.Load(Path, () => new JsonObject { ["version"] = 1 });

    /// <summary>The Board's defaults for projects without their own.</summary>
    public BoardSettings BoardDefaults() => Defaults(Load());

    /// <summary>The Board's settings for a project: its own, else the defaults.</summary>
    public BoardSettings Board(string projectId)
    {
        var all = Load();
        var defaults = Defaults(all);
        var own = all["board"]?["projects"]?[projectId] as JsonObject;
        return new(
            Sort(own) ?? defaults.Sort,
            Days(own) ?? defaults.HideDoneDays,
            own?["blueprint"]?.GetValue<string>() ?? ""
        );
    }

    /// <summary>
    /// A workspace's Board: its own sort and done-age, else the defaults, and the members chosen to be shown (none:
    /// every member). The ids are as they were chosen; some may have left the workspace since. A file written when
    /// only one member could be chosen ("project") gives that one.
    /// </summary>
    public (BoardSettings Settings, IReadOnlyList<string> Projects) WorkspaceBoard(string workspace)
    {
        var all = Load();
        var defaults = Defaults(all);
        var own = all["board"]?["workspaces"]?[workspace] as JsonObject;
        return (new(Sort(own) ?? defaults.Sort, Days(own) ?? defaults.HideDoneDays), Chosen(own));
    }

    /// <summary>Sets a workspace's own Board choices; what is not given (null) stays.</summary>
    public Task SetWorkspaceBoardAsync(
        string workspace,
        string? sort,
        int? hideDoneDays,
        IReadOnlyList<string>? projects,
        CancellationToken token = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
        return UpdateAsync(
            board =>
            {
                var target = Child(Child(board, "workspaces"), workspace);
                Set(target, sort, hideDoneDays, blueprint: null);
                if (projects is not null)
                {
                    // an empty choice is all projects: nothing is kept
                    Put(target, "projects", projects);
                    target.Remove("project");
                }
            },
            token
        );
    }

    /// <summary>Sets the defaults; what is not given (null) stays.</summary>
    public Task SetBoardDefaultsAsync(string? sort, int? hideDoneDays, CancellationToken token = default) =>
        UpdateAsync(board => Set(Child(board, "defaults"), sort, hideDoneDays, blueprint: null), token);

    /// <summary>Sets a project's own choices; what is not given (null) stays.</summary>
    public Task SetBoardAsync(
        string projectId,
        string? sort,
        int? hideDoneDays,
        string? blueprint,
        CancellationToken token = default
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        return UpdateAsync(
            board => Set(Child(Child(board, "projects"), projectId), sort, hideDoneDays, blueprint),
            token
        );
    }

    /// <summary>
    /// The sidebar's order (TASK-0262): workspaces by id, the projects outside workspaces by id, and each workspace's
    /// members by project id. What is not listed follows by name; an empty order is today's name order.
    /// </summary>
    public SidebarOrder Sidebar()
    {
        var sidebar = Load()["sidebar"] as JsonObject;
        Dictionary<string, IReadOnlyList<string>> members = new(StringComparer.Ordinal);
        if (sidebar?["members"] is JsonObject lists)
        {
            foreach (var (workspace, list) in lists)
            {
                if (Ids(list) is { Count: > 0 } ids)
                {
                    members[workspace] = ids;
                }
            }
        }

        return new(Ids(sidebar?["workspaces"]), Ids(sidebar?["projects"]), members);
    }

    /// <summary>
    /// Sets the sidebar's order; a list not given (null) stays, an empty one goes (back to the name order). Members
    /// replace only the workspaces they name.
    /// </summary>
    public Task SetSidebarAsync(
        IReadOnlyList<string>? workspaces,
        IReadOnlyList<string>? projects,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? members,
        CancellationToken token = default
    ) =>
        AtomicMachineFile.UpdateAsync(
            Path,
            Load,
            all =>
            {
                var sidebar = Child(all, "sidebar");
                Put(sidebar, "workspaces", workspaces);
                Put(sidebar, "projects", projects);
                if (members is not null)
                {
                    var lists = Child(sidebar, "members");
                    foreach (var (workspace, list) in members)
                    {
                        ArgumentException.ThrowIfNullOrWhiteSpace(workspace);
                        Put(lists, workspace, list);
                    }
                }

                return true;
            },
            token
        );

    /// <summary>Clears the sidebar's order: everything by name again.</summary>
    public Task ClearSidebarAsync(CancellationToken token = default) =>
        AtomicMachineFile.UpdateAsync(Path, Load, all => all.Remove("sidebar"), token);

    /// <summary>The most ids one sidebar list keeps.</summary>
    public const int SidebarLimit = 2000;

    private static void Put(JsonObject target, string key, IReadOnlyList<string>? ids)
    {
        if (ids is null)
        {
            return;
        }

        if (ids.Count > SidebarLimit || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 200))
        {
            throw new ArgumentException($"{key}: at most {SidebarLimit} non-empty ids of at most 200 characters");
        }

        var distinct = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length is 0)
        {
            target.Remove(key);
            return;
        }

        target[key] = new JsonArray([.. distinct.Select(id => (JsonNode?)id)]);
    }

    private static List<string> Chosen(JsonObject? board)
    {
        if (board?["projects"] is JsonArray list)
        {
            return Ids(list);
        }

        return board?["project"] is JsonValue v && v.TryGetValue<string>(out var one) && one.Length > 0 ? [one] : [];
    }

    private static List<string> Ids(JsonNode? node) =>
        node is JsonArray list
            ?
            [
                .. list.OfType<JsonValue>()
                    .Select(value => value.TryGetValue<string>(out var id) ? id : "")
                    .Where(id => id.Length > 0)
                    .Distinct(StringComparer.Ordinal),
            ]
            : [];

    private Task<bool> UpdateAsync(Action<JsonObject> edit, CancellationToken token) =>
        AtomicMachineFile.UpdateAsync(
            Path,
            Load,
            all =>
            {
                edit(Child(all, "board"));
                return true;
            },
            token
        );

    private static void Set(JsonObject target, string? sort, int? hideDoneDays, string? blueprint)
    {
        if (sort is not null)
        {
            target["sort"] = TaskBoard.ValidSort(sort);
        }

        if (hideDoneDays is { } days)
        {
            target["hide_done_days"] = TaskBoard.ValidHideDoneDays(days);
        }

        if (blueprint is not null)
        {
            target["blueprint"] = blueprint.Trim();
        }
    }

    private static BoardSettings Defaults(JsonObject all)
    {
        var defaults = all["board"]?["defaults"] as JsonObject;
        return new(Sort(defaults) ?? TaskBoard.Defaults.Sort, Days(defaults) ?? TaskBoard.Defaults.HideDoneDays);
    }

    // a value an older or hand-edited file holds that the Board no longer offers falls back to the default
    private static string? Sort(JsonObject? o) =>
        o?["sort"] is JsonValue v && v.TryGetValue<string>(out var sort) && TaskBoard.Sorts.Contains(sort)
            ? sort
            : null;

    private static int? Days(JsonObject? o) =>
        o?["hide_done_days"] is JsonValue v && v.TryGetValue<int>(out var days) && TaskBoard.HideDoneDays.Contains(days)
            ? days
            : null;

    private static JsonObject Child(JsonObject parent, string key)
    {
        if (parent[key] is JsonObject child)
        {
            return child;
        }

        child = [];
        parent[key] = child;
        return child;
    }
}

/// <summary>
/// The sidebar's order in harness ui (ui.json "sidebar"): workspace ids, the ids of the projects outside workspaces, and
/// each workspace's member ids by workspace id. What is not listed follows, by name.
/// </summary>
public sealed record SidebarOrder(
    IReadOnlyList<string> Workspaces,
    IReadOnlyList<string> Projects,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Members
);
