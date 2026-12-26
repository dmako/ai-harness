using System.Text.Json.Nodes;
using Harness.Cli.Setup;
using Harness.Core.Architecture;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Clients;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Tools;
using Harness.Infrastructure.Updates;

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

    /// <summary>
    /// GET /api/tools/versions: for each provider started through dnx with a pinned package, the newest stable version
    /// above the pinned one on its package sources (null when there is none), and the sources that could not be read;
    /// for codebase-memory-mcp found on this machine, the version it prints and its newest release when that is newer
    /// (TASK-0279), with where to get it.
    /// </summary>
    private async Task<JsonNode?> ToolVersionsAsync(CancellationToken token)
    {
        var pinned = DetectTools().Where(tool => tool.Pin is not null).ToArray();
        PackageLookup lookup = new(new Dictionary<string, PackageStatus>(), [], []);
        if (pinned.Length > 0)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            lookup = await PackageMetadata
                .For(lifecycle.GlobalConfigurationPath)
                .LookupAsync(
                    NuGetSettings.Load(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
                    pinned.Select(tool => (tool.Pin!.Package, tool.Pin.Version)),
                    PackageMetadata.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
                    timeout.Token
                );
        }

        var released = await ReleasedVersionsAsync(token);
        return UiJson.Node(
            new JsonObjectMap
            {
                ["versions"] = pinned
                    .Select(tool => new JsonObjectMap
                    {
                        ["name"] = tool.Name,
                        ["package"] = tool.Pin!.Package,
                        ["version"] = tool.Pin.Version,
                        ["latest"] = lookup
                            .Packages.GetValueOrDefault(PackageCheck.Key(tool.Pin.Package, tool.Pin.Version))
                            ?.Latest,
                    })
                    .Concat(released)
                    .ToArray(),
                ["problems"] = SourceProblems(lookup.Problems),
            }
        );
    }

    /// <summary>
    /// codebase-memory-mcp found on this machine (TASK-0279): the version its executable prints and, when its newest
    /// release is newer, that release and where to get it; none when it is not found or prints no version.
    /// </summary>
    private async Task<JsonObjectMap[]> ReleasedVersionsAsync(CancellationToken token)
    {
        if (
            DetectTools().FirstOrDefault(tool => tool.Name is "codebase-memory" && tool.Path.Length > 0)
            is not { } memory
        )
        {
            return [];
        }

        var installed = await CodebaseMemoryUpdate.InstalledAsync(memory.Path, null, token);
        if (installed.Length is 0)
        {
            return [];
        }

        var release = CodebaseMemoryRelease.Check(
            installed,
            GlobalDirectory,
            UpdateChecker.Configured(lifecycle.GlobalConfigurationPath).Check
        );
        return
        [
            new JsonObjectMap
            {
                ["name"] = memory.Name,
                ["package"] = CodebaseMemoryRelease.Tool,
                ["version"] = installed,
                ["latest"] = release?.Latest,
                ["url"] = release?.Url.ToString(),
                ["fix"] = release?.Fix,
            },
        ];
    }

    /// <summary>
    /// POST /api/tools/{name}/update {"version"}: pins a dnx provider's package to that version in the global config,
    /// then answers the tools as they are now and how many of its shared servers run the old version (Restart stops
    /// them).
    /// </summary>
    private async Task<JsonNode?> UpdateToolAsync(UiWriteRequest request, CancellationToken token)
    {
        var tool = Tool(request);
        var version = new UiWriteBody(request.Body, "version").Text("version");
        if (tool.Pin is null || tool.Table is null)
        {
            throw new UiRequestException(400, $"{tool.Title} does not pin a package started by dnx");
        }

        bool changed;
        try
        {
            (changed, _) = await ProviderPins.SetVersionAsync(
                lifecycle.GlobalConfigurationPath,
                tool.Table,
                version,
                token
            );
        }
        catch (InvalidOperationException error)
        {
            throw new UiRequestException(400, error.Message);
        }

        var running = RunningServers(tool.Table).Length;
        var restart = running > 0 ? ": restart it so its running server uses the new version" : "";
        var message = changed
            ? $"[providers.{tool.Table}] now starts {tool.Pin.Package} {version} (was {tool.Pin.Version})" + restart
            : $"[providers.{tool.Table}] already starts {tool.Pin.Package} {version}";
        return Answer(new(tool.Name, changed, lifecycle.GlobalConfigurationPath, message), running);
    }

    /// <summary>
    /// POST /api/tools/{name}/restart: stops the provider's running shared servers, so the next question starts the
    /// version the configuration names now; answers the tools as they are now.
    /// </summary>
    private async Task<JsonNode?> RestartToolAsync(UiWriteRequest request, CancellationToken token)
    {
        var name = request.Route.Value("name");
        // a provider a project's config sets up is not on Machine › Tools; its running servers still restart
        var tool = DetectTools().FirstOrDefault(t => t.Name == name)
            ?? (
                RunningServers(name).Length > 0
                    ? new MachineTool(
                        name,
                        name,
                        MachineTools.Provider,
                        "",
                        "",
                        MachineTools.Configured,
                        "",
                        false,
                        Table: name
                    )
                    : throw new UiRequestException(404, "unknown tool \"" + name + "\"")
            );
        var table = tool.Table ?? tool.Name;
        var stopped = 0;
        foreach (var record in RunningServers(table))
        {
            stopped += await SharedServerListing.ChangeAsync(record, "stop", token) ? 1 : 0;
        }

        var starts = tool.Pin is { } pin ? $"{pin.Package} {pin.Version}" : tool.Title;
        var message =
            stopped switch
            {
                0 => $"No shared server of {tool.Title} is running: the next question starts {starts}",
                1 => $"Stopped the shared server of {tool.Title}: the next question starts {starts}",
                _ => $"Stopped {stopped} shared servers of {tool.Title}: the next question starts {starts}",
            } + "; agent sessions started before the change keep their version until they are restarted";
        return Answer(new(tool.Name, stopped > 0, lifecycle.GlobalConfigurationPath, message), 0);
    }

    /// <summary>The provider's shared servers running now, for any project.</summary>
    private Harness.Infrastructure.Processes.Shared.SharedServerRecord[] RunningServers(string provider) =>
        SharedServerListing
            .Files(lifecycle.GlobalConfigurationPath)
            .Running()
            .Where(record => record.Provider == provider)
            .ToArray();

    private JsonObject Answer(MachineToolSetup result, int running)
    {
        var answer = SetUpAnswer(result)!.AsObject();
        answer["running"] = running;
        return answer;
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
            ["package"] = tool.Pin?.Package,
            ["version"] = tool.Pin?.Version,
            ["default_version"] = tool.Pin is { Default.Length: > 0 } pin ? pin.Default : null,
        };
}
