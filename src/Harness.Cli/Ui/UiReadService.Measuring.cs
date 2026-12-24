using System.Text.Json.Nodes;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture.Measuring;
using Harness.Infrastructure.Projects;

namespace Harness.Cli.Ui;

/// <summary>
/// The background measuring of a project's C# files (TASK-0301) as its pages see and steer it: what it is at, Ask now
/// and Stop, and its start once a workspace is loaded from the page.
/// </summary>
internal sealed partial class UiReadService
{
    private MeasureQueue Measuring => MeasureQueue.For(lifecycle.GlobalConfigurationPath);

    /// <summary>
    /// POST /api/projects/{id}/measuring {"action": "start" | "stop"}: has what waits asked in the background, or stops
    /// that for this project; what is answered stays. Answers the state then.
    /// </summary>
    private async Task<JsonNode?> MeasuringAsync(JsonObject project, JsonObject body, CancellationToken token)
    {
        RequirePresent(project);
        var action = new UiWriteBody(body, "action").Text("action");
        var id = UiProjectCatalog.Text(project, "id");
        switch (action)
        {
            case "stop":
                Measuring.Withdraw(id);
                break;
            case "start":
                var background =
                    BackgroundMeasuring.Machine
                    ?? throw new UiRequestException(409, "this harness ui cannot start the background measuring");
                var location = await lifecycle.LocateAsync(
                    UiProjectCatalog.Text(project, "root"),
                    cancellationToken: token
                );
                if (await background.RequestAsync(location, token) is { } problem)
                {
                    throw new UiRequestException(500, "the background measuring could not be started: " + problem);
                }

                break;
            default:
                throw new UiRequestException(400, "action must be start or stop");
        }

        return new JsonObject { ["state"] = StateName(Measuring.State(id)) };
    }

    /// <summary>
    /// A workspace was loaded from the page: the C# files that waited for it are measured. Best effort, since the
    /// next sync asks for them too.
    /// </summary>
    private async Task MeasureLoadedAsync(string root)
    {
        if (BackgroundMeasuring.Machine is not { } background)
        {
            return;
        }

        try
        {
            var location = await lifecycle.LocateAsync(root).ConfigureAwait(false);
            _ = await background.RequestAsync(location, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error) when (ReadError(error))
        {
            // the project cannot be read now
        }
    }

    private static string StateName(MeasureState state) =>
        state switch
        {
            MeasureState.Asking => "asking",
            MeasureState.Queued => "queued",
            _ => "none",
        };
}
