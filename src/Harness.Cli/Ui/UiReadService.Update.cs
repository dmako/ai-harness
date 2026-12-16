using System.Text.Json.Nodes;
using Harness.Core.Serialization;
using Harness.Core.Web;
using Harness.Infrastructure.Updates;

namespace Harness.Cli.Ui;

/// <summary>
/// GET /api/update: this version and the newest GitHub release (asked at most daily; unknown offline or with
/// [update] check = false; ?refresh=1, the user's own Check for updates, asks GitHub now), whether it is newer and
/// whether this harness ui can install it. POST /api/update/apply installs it over the running harness (a write: it needs the X-Harness-UI header); the
/// running processes keep the old version until restarted.
/// </summary>
internal sealed partial class UiReadService
{
    private static readonly UpdateOptions DefaultUpdates = new();

    private UpdateOptions Updates => updates ?? DefaultUpdates;

    private async Task<JsonNode?> UpdateAsync(UiReadRequest request, CancellationToken token)
    {
        var configured = UpdateChecker.Configured(lifecycle.GlobalConfigurationPath);
        var current = BuildInformation.Current().Version;
        var refresh = request.Parameter("refresh") is "1" or "true";
        var status =
            configured.Check || refresh
                ? await new UpdateChecker(GlobalDirectory, Updates).CheckAsync(
                    current,
                    configured.Prerelease,
                    refresh,
                    token
                )
                : new UpdateStatus(current, null, null, null, configured.Prerelease);
        var (canApply, applyNote) = Applicable(status);
        return UiJson.Node(
            new JsonObjectMap
            {
                ["current"] = status.Current,
                ["latest"] = status.Latest,
                ["newer"] = status.Newer,
                ["url"] = status.Url?.ToString(),
                ["notes"] = status.Notes,
                ["published"] = status.Published,
                ["checked_at"] = status.CheckedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["prerelease"] = status.Prerelease,
                ["check"] = configured.Check,
                ["error"] = status.Error,
                ["can_apply"] = canApply,
                ["apply_note"] = applyNote,
            }
        );
    }

    /// <summary>Whether Update can install the newest release here, and why not when it cannot.</summary>
    private (bool CanApply, string? Note) Applicable(UpdateStatus status)
    {
        if (status.Newer is not true || status.Release is null)
        {
            return (false, null);
        }
        if ((Updates.InstallDirectory ?? UpdateInstaller.RunningInstall()) is null)
        {
            return (false, "This harness ui was not started from a release executable: download the release instead.");
        }
        var target = Updates.Target ?? UpdateTarget.Current;
        return target?.MainArchive(status.Release) is null
            ? (false, $"The release has no archive for {target?.ToString() ?? "this platform"}.")
            : (true, null);
    }

    private async Task<JsonNode?> ApplyUpdateAsync(CancellationToken token)
    {
        var configured = UpdateChecker.Configured(lifecycle.GlobalConfigurationPath);
        var current = BuildInformation.Current().Version;
        var status = await new UpdateChecker(GlobalDirectory, Updates).CheckAsync(
            current,
            configured.Prerelease,
            refresh: true,
            token
        );
        if (status.Release is null)
        {
            throw new UiRequestException(502, "cannot find a newer release: " + (status.Error ?? "GitHub lists none"));
        }
        if (status.Newer is not true)
        {
            throw new UiRequestException(409, $"harness {current} is up to date (latest {status.Latest})");
        }
        try
        {
            var result = await new UpdateInstaller(Updates).InstallAsync(status.Release, null, token);
            return UiJson.Node(
                new JsonObjectMap
                {
                    ["ok"] = true,
                    ["version"] = result.Version,
                    ["replaced"] = result.Replaced,
                    ["message"] = string.Join(
                        Environment.NewLine,
                        [
                            UpdateCommand.Summary(current, result),
                            .. await UpdateCommand.ProvidersAsync(result.Directory, token),
                        ]
                    ),
                    ["restart"] = true,
                }
            );
        }
        catch (UpdateException exception)
        {
            throw new UiRequestException(409, exception.Message);
        }
        catch (HttpRequestException exception)
        {
            throw new UiRequestException(502, "downloading the release failed: " + exception.Message);
        }
    }
}
