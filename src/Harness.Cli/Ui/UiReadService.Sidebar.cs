using System.Text.Json.Nodes;
using Harness.Core.Serialization;
using Harness.Core.Web;

namespace Harness.Cli.Ui;

/// <summary>
/// The sidebar's order (TASK-0262), kept in this machine's ui.json so every browser and the desktop app show the same:
/// GET /api/sidebar, and POST /api/sidebar to set lists (what is not given stays) or clear it (back to names).
/// </summary>
internal sealed partial class UiReadService
{
    private JsonNode? SidebarOrderView()
    {
        var order = Settings.Sidebar();
        JsonObjectMap members = [];
        foreach (var (workspace, ids) in order.Members)
        {
            members[workspace] = ids.ToArray();
        }

        return UiJson.Node(
            new JsonObjectMap
            {
                ["workspaces"] = order.Workspaces.ToArray(),
                ["projects"] = order.Projects.ToArray(),
                ["members"] = members,
            }
        );
    }

    private async Task<JsonNode?> SetSidebarOrderAsync(JsonObject body, CancellationToken token)
    {
        var fields = new UiWriteBody(body, "workspaces", "projects", "members", "clear");
        if (fields.Flag("clear"))
        {
            await Settings.ClearSidebarAsync(token);
            return SidebarOrderView();
        }

        Dictionary<string, IReadOnlyList<string>>? members = null;
        if (fields.Object("members") is { } lists)
        {
            members = new(StringComparer.Ordinal);
            foreach (var (workspace, list) in lists)
            {
                members[workspace] = list!.AsArray().Select(id => id?.GetValue<string>() ?? "").ToArray();
            }
        }

        if (fields.OptionalList("workspaces") is null && fields.OptionalList("projects") is null && members is null)
        {
            throw new UiRequestException(400, "give workspaces, projects, members or clear");
        }

        await Settings.SetSidebarAsync(
            fields.OptionalList("workspaces"),
            fields.OptionalList("projects"),
            members,
            token
        );
        return SidebarOrderView();
    }
}
