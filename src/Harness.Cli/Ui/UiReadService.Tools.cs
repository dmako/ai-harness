using System.Text.Json.Nodes;
using Harness.Cli.Setup;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Tools;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>GET /api/tools: the agent clients and provider tools on this machine, and whether harness uses each.</summary>
    private JsonNode? Tools() =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["config"] = lifecycle.GlobalConfigurationPath,
                ["tools"] = DetectTools().Select(ToolView).ToArray(),
            }
        );

    /// <summary>POST /api/tools/{name}/setup: sets a detected tool up, then answers the tools as they are now.</summary>
    private async Task<JsonNode?> SetUpToolAsync(UiWriteRequest request, CancellationToken token)
    {
        var tool = Tool(request);
        var result = await MachineTools.SetUpAsync(
            tool,
            lifecycle.GlobalConfigurationPath,
            new ClientConfiguration(ClientPaths.Current()),
            SetupCommandRunner.Executable(""),
            token
        );
        return SetUpAnswer(result);
    }

    /// <summary>
    /// POST /api/tools/{name}/enabled {"enabled": true|false}: switches a provider on or off whatever its state, then
    /// answers the tools as they are now.
    /// </summary>
    private async Task<JsonNode?> SwitchToolAsync(UiWriteRequest request, CancellationToken token)
    {
        var tool = Tool(request);
        var on = new UiWriteBody(request.Body, "enabled").Flag("enabled");
        MachineToolSetup result;
        try
        {
            result = await MachineTools.SwitchAsync(
                tool,
                on,
                lifecycle.GlobalConfigurationPath,
                new ClientConfiguration(ClientPaths.Current()),
                SetupCommandRunner.Executable(""),
                token
            );
        }
        catch (InvalidOperationException error)
        {
            throw new UiRequestException(400, error.Message);
        }
        return SetUpAnswer(result);
    }

    private MachineTool Tool(UiWriteRequest request)
    {
        var name = request.Route.Value("name");
        return DetectTools().FirstOrDefault(t => t.Name == name)
            ?? throw new UiRequestException(404, "unknown tool \"" + name + "\"");
    }

    private JsonNode? SetUpAnswer(MachineToolSetup result) =>
        UiJson.Node(
            new JsonObjectMap
            {
                ["result"] = new JsonObjectMap
                {
                    ["name"] = result.Name,
                    ["changed"] = result.Changed,
                    ["path"] = result.Path,
                    ["message"] = result.Message,
                },
                ["tools"] = DetectTools().Select(ToolView).ToArray(),
            }
        );

    private IReadOnlyList<MachineTool> DetectTools()
    {
        var global = ConfigurationLoader.LoadFiles(lifecycle.GlobalConfigurationPath, "");
        return MachineTools.Detect(global.Value.Providers, new ClientConfiguration(ClientPaths.Current()));
    }

    private static JsonObjectMap ToolView(MachineTool tool) =>
        new()
        {
            ["name"] = tool.Name,
            ["title"] = tool.Title,
            ["kind"] = tool.Kind,
            ["executable"] = tool.Executable,
            ["path"] = tool.Path.Length is 0 ? null : tool.Path,
            ["state"] = tool.State,
            ["detail"] = tool.Detail,
            ["can_set_up"] = tool.CanSetUp,
            ["on"] = tool.On,
            ["hint"] = tool.Hint,
            ["homepage"] = tool.Homepage,
        };
}
