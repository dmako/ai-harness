using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Harness.Core.Findings;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Workspaces;
using Microsoft.Data.Sqlite;

namespace Harness.Cli.Ui;

internal static class UiJson
{
    internal static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var resolver = HarnessJson.Resolver.WithAddedModifier(info =>
        {
            if (
                info.Type != typeof(FindingMark)
                && info.Type != typeof(FindingProposal)
                && info.Type != typeof(FindingSnapshot)
            )
            {
                return;
            }
            // These models retain default values in storage; HTTP views omit empty optional strings.
            foreach (
                var property in info.Properties.Where(p =>
                    p.PropertyType == typeof(string)
                    && (
                        info.Type == typeof(FindingMark)
                            && p.Name
                                is "reason"
                                    or "review_reason"
                                    or "memory_id"
                                    or "task_id"
                                    or "task_project"
                                    or "proposed_by"
                        || info.Type == typeof(FindingSnapshot) && p.Name is "commit"
                        || info.Type == typeof(FindingProposal)
                            && p.Name is "finding_key" or "body" or "decided_by" or "decided_at" or "note" or "result"
                    )
                )
            )
            {
                property.ShouldSerialize = (_, value) => value is string { Length: > 0 };
            }
        });
        return new(Harness.Core.Telemetry.TelemetryJson.Options) { WriteIndented = false, TypeInfoResolver = resolver };
    }

    internal static JsonNode? Node(object? value) =>
        value is JsonNode node ? node.DeepClone() : HarnessJson.SerializeToNode(value, Options);
}

internal sealed partial class UiReadService(
    ProjectLifecycle lifecycle,
    UiProjectCatalog catalog,
    ViewCache? views = null,
    UiAgents? agents = null,
    Harness.Infrastructure.Updates.UpdateOptions? updates = null
) : IUiReadApi
{
    private WorkspaceStore Workspaces => new(lifecycle.GlobalConfigurationPath, lifecycle.Registry);
    private string GlobalDirectory => Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!;

    public async Task<JsonNode?> ReadAsync(UiReadRequest request, CancellationToken token)
    {
        try
        {
            if (request.Endpoint.StartsWith("/api/projects/{id}/", StringComparison.Ordinal))
            {
                return await ProjectAsync(request, token);
            }
            if (request.Endpoint.StartsWith("/api/workspaces/{name}/", StringComparison.Ordinal))
            {
                return await WorkspaceAsync(request, token);
            }
            return await ReadGlobalAsync(request, token);
        }
        catch (UiRequestException)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        {
            throw new UiRequestException(400, exception.Message);
        }
        catch (SqliteException exception)
        {
            throw new UiRequestException(500, exception.Message);
        }
    }

    // The reads not about one project or workspace: the machine, its tools and everything across projects.
    private async Task<JsonNode?> ReadGlobalAsync(UiReadRequest request, CancellationToken token) =>
        request.Endpoint switch
        {
            "/api/projects" => UiJson.Node(
                new JsonObjectMap { ["projects"] = await catalog.ListAsync(token, Waits(request)) }
            ),
            "/api/workspaces" => await WorkspacesAsync(Waits(request), token),
            "/api/workspaces/discover" => Discover(request),
            "/api/machine" => Machine(),
            "/api/update" => await UpdateAsync(request, token),
            "/api/tools" => Tools(),
            "/api/tools/versions" => await ToolVersionsAsync(token),
            "/api/board-defaults" => BoardDefaults(),
            "/api/sidebar" => SidebarOrderView(),
            "/api/search" => await SearchAsync(request, token),
            "/api/activity" => await ActivityAsync(request, token),
            "/api/stacks" => await StacksAsync(token),
            "/api/scm" => Scm(),
            "/api/scm/new-token" => NewScmToken(request),
            "/api/shared-servers" => await SharedServersAsync(request, await catalog.ListAsync(token), token),
            "/api/knowledge" or "/api/knowledge/memories/{mid}" => Knowledge(request, token),
            _ => throw new UiRequestException(404, "unknown endpoint"),
        };

    // ?wait=0: at once, each project's state as last read, or "checking"
    private static bool Waits(UiReadRequest request) => request.Parameter("wait") is not "0";

    private static int Days(UiReadRequest request)
    {
        var value = request.Parameter("days");
        if (value.Length is 0)
        {
            return 30;
        }
        return
            int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var days)
            && days is >= 1 and <= 3650
            ? days
            : throw new UiRequestException(400, "days must be a whole number from 1 to 3650");
    }

    private static string[] Split(string value) =>
        value.Split(',').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

    private static void Trusted(UiReadRequest request, string message)
    {
        if (!request.Trusted)
        {
            throw new UiRequestException(403, message + "; it needs the X-Harness-UI: 1 header");
        }
    }

    private static bool ReadError(Exception exception) =>
        exception
            is IOException
                or InvalidDataException
                or UnauthorizedAccessException
                or InvalidOperationException
                or SqliteException
                or JsonException;

    private static HarnessDatabase Open(JsonObject project, bool tasks = false)
    {
        if (project["live"]?["state"]?.GetValue<string>() is not "ok")
        {
            throw new UiRequestException(
                409,
                "project "
                    + UiProjectCatalog.Text(project, "id")
                    + " is not readable ("
                    + UiProjectCatalog.Text(project["live"]!, "state").Replace('_', ' ')
                    + ")"
            );
        }
        try
        {
            var path = UiProjectCatalog.Text(project, "db_path");
            return tasks ? HarnessDatabase.OpenExisting(path) : HarnessDatabase.OpenReadOnly(path);
        }
        catch (Exception exception) when (ReadError(exception))
        {
            throw new UiRequestException(409, exception.Message);
        }
    }
}
