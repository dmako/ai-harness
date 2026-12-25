using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

public sealed partial class DeploymentSection
{
    /// <summary>
    /// Downloads the missing charts once the user agreed to the hosts. When a chart turns out to come from another one,
    /// the server refuses (409) and the question is asked again with what it names now.
    /// </summary>
    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (!CanDownload || _deployment is not { } deployment || _drawn is not { } drawn)
        {
            return;
        }
        (DownloadNote, DownloadError) = (null, null);
        var stop = _download = new();
        var token = stop.Token;
        try
        {
            if (!await DownloadAsync(drawn.From, deployment.Environment.ValueFiles, deployment.Downloads, token))
            {
                return;
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            DownloadError = "Could not download: " + exception.Message;
            return;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            DownloadNote = "The download was cancelled.";
        }
        finally
        {
            Downloading = false;
            if (_download == stop)
            {
                Stop(ref _download);
            }
        }
        // also after a cancel: what was complete by then is there
        await DrawAsync();
    }

    /// <summary>Asks and downloads; false when the user said no.</summary>
    private async Task<bool> DownloadAsync(
        DeployedFrom from,
        IReadOnlyList<string> values,
        IReadOnlyList<HelmDownloadHost> hosts,
        CancellationToken token
    )
    {
        HashSet<string>? agreed = null;
        var application = from.Kind is DeployedKind.Application ? from.Id : null;
        while (hosts.Count > 0)
        {
            if (!await _services.Dialogs.ConfirmAsync(Question(hosts, agreed, application is not null)))
            {
                return false;
            }
            token.ThrowIfCancellationRequested();
            agreed = [.. hosts.Select(one => one.Host)];
            DownloadLine =
                $"Downloading {Shell.Plural(hosts.Sum(one => one.Charts.Count), "chart")} from {string.Join(", ", agreed)}…";
            Downloading = true;
            try
            {
                Report(
                    await _services.Api.DownloadChartsAsync(
                        ProjectId!,
                        new()
                        {
                            Chart = application is null ? from.Id : null,
                            Values = application is null ? values : null,
                            Application = application,
                            Hosts = [.. agreed],
                        },
                        token
                    ),
                    agreed
                );
                return true;
            }
            catch (HarnessApiException exception) when (exception.Status is 409)
            {
                Downloading = false;
                var report = application is null
                    ? _services.Api.HelmDependenciesAsync(ProjectId!, from.Id!, values, token)
                    : _services.Api.ApplicationChartsAsync(ProjectId!, application, token);
                hosts = (await report).Downloads;
                if (hosts.Count > 0 && hosts.All(one => agreed.Contains(one.Host)))
                {
                    throw; // nothing new to agree to: asking again would go round in circles
                }
            }
        }
        DownloadNote = "Nothing is left to download.";
        return true;
    }

    private static ConfirmDialog Question(
        IReadOnlyList<HelmDownloadHost> hosts,
        HashSet<string>? agreed,
        bool application
    )
    {
        var lines = hosts.Select(one =>
            $"• {one.Host}{(agreed is not null && !agreed.Contains(one.Host) ? " (new)" : "")}: {string.Join(", ", one.Charts)}"
        );
        var asks = application ? "application" : "one";
        var intro = agreed is null
            ? $"Harness asks these hosts for the charts this {asks} needs:"
            : "The charts come from other hosts than the ones you agreed to. Harness would now ask:";
        return new()
        {
            Title = agreed is null ? "Download the missing charts?" : "Ask other hosts too?",
            Message =
                $"{intro}\n\n{string.Join('\n', lines)}\n\nNo login is sent. The charts are kept in harness's own cache on this machine, for all your projects; the repository stays as it is.",
            AcceptLabel = "Download",
        };
    }

    private void Report(HelmDownloadAnswer answer, HashSet<string> agreed)
    {
        _refused.Clear();
        foreach (var one in answer.Report.Dependencies.Where(one => one.Problem is not null))
        {
            _refused[KeyOf(one)] = one.Problem!;
        }
        var further = answer.Contacted.Where(host => !agreed.Contains(host)).ToArray();
        string[] parts =
        [
            answer.Downloaded.Count > 0
                ? $"Downloaded {Shell.Plural(answer.Downloaded.Count, "chart")}."
                : "No chart was downloaded.",
            further.Length > 0 ? $"They led on to {string.Join(", ", further)}." : "",
            .. answer.Notes,
        ];
        DownloadNote = string.Join(' ', parts.Where(part => part.Length > 0));
    }

    /// <summary>Ends the running download; charts that are complete stay in the cache.</summary>
    [RelayCommand]
    private void CancelDownload() => Stop(ref _download);
}
