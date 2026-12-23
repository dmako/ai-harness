using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Harness.Ui.Api;
using Harness.Ui.ViewModels;

namespace Harness.Ui.Services;

/// <summary>
/// What every view model of the page shares: the API, the host, toasts, dialogs and live updates. Live updates wait
/// while a dialog is open.
/// </summary>
public sealed class UiServices : IDisposable
{
    public UiServices(HarnessApi api, UiHostContext host, LiveUpdates? live = null, ToastService? toasts = null)
    {
        Api = api;
        Host = host;
        Dialogs = new DialogService();
        Toasts = toasts ?? new ToastService();
        Live = live ?? new LiveUpdates(() => Dialogs.IsOpen);
        TaskDetails = new TaskDetails(api, Live);
        Syncs = new ProjectSyncs(api, Toasts, Live);
    }

    public HarnessApi Api { get; }
    public UiHostContext Host { get; }
    public DialogService Dialogs { get; }
    public ToastService Toasts { get; }
    public LiveUpdates Live { get; }

    /// <summary>What a task's dialog reads, kept briefly and fetched ahead when a card is pointed at.</summary>
    public TaskDetails TaskDetails { get; }

    /// <summary>Syncing a project from the page, one sync per project at a time, and each project's sync state.</summary>
    public ProjectSyncs Syncs { get; }

    /// <summary>
    /// A write from the page (app.js post() then afterWrite()): sent through the API's one write path, then "Done"
    /// and the sections showing what <paramref name="changed"/> names reloaded (<paramref name="writer"/>, the
    /// section that wrote, with them); a refusal is a toast with the server's message and is thrown on.
    /// </summary>
    public async Task<JsonElement> WriteAsync<TBody>(
        string path,
        TBody body,
        JsonTypeInfo<TBody> type,
        LiveChange changed,
        CancellationToken token,
        ILiveSection? writer = null,
        string done = "Done"
    )
    {
        try
        {
            var answer = await Api.PostAsync(path, body, type, token);
            Toasts.Show(done);
            Live.Refresh(changed, writer);
            return answer;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Toasts.Fail("Not done", exception.Message);
            throw;
        }
    }

    public void Dispose()
    {
        TaskDetails.Dispose();
        Live.Dispose();
    }
}
