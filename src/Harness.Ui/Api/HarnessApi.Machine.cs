using System.Globalization;
using System.Text.Json;

namespace Harness.Ui.Api;

/// <summary>
/// The machine area: the installation, Board defaults, telemetry, SCM connections, shared servers, search and docs.
/// </summary>
public sealed partial class HarnessApi
{
    public Task<MachineInfo> MachineAsync(CancellationToken token) =>
        GetAsync("api/machine", UiJsonContext.Default.MachineInfo, token);

    /// <summary>The update state; refresh: the user asked, so GitHub is asked now rather than the day's answer kept.</summary>
    public Task<UpdateInfo> UpdateAsync(CancellationToken token, bool refresh = false) =>
        GetAsync(refresh ? "api/update?refresh=1" : "api/update", UiJsonContext.Default.UpdateInfo, token);

    /// <summary>Installs the newest release over the running harness; it is used after a restart.</summary>
    public async Task<UpdateApplied> ApplyUpdateAsync(CancellationToken token) =>
        Read(
            await PostAsync("api/update/apply", Nothing, UiJsonContext.Default.DictionaryStringString, token),
            UiJsonContext.Default.UpdateApplied
        );

    public Task<BoardDefaultsAnswer> BoardDefaultsAsync(CancellationToken token) =>
        GetAsync("api/board-defaults", UiJsonContext.Default.BoardDefaultsAnswer, token);

    public async Task<BoardDefaults> SetBoardDefaultsAsync(BoardDefaultsChange change, CancellationToken token) =>
        Read(
            await PostAsync("api/board-defaults", change, UiJsonContext.Default.BoardDefaultsChange, token),
            UiJsonContext.Default.BoardDefaultsAnswer
        ).Defaults;

    public async Task<TelemetryState> SetTelemetryAsync(TelemetryChange change, CancellationToken token) =>
        Read(
            await PostAsync("api/telemetry", change, UiJsonContext.Default.TelemetryChange, token),
            UiJsonContext.Default.TelemetryAnswer
        ).Telemetry;

    public Task<ScmList> ScmAsync(CancellationToken token) => GetAsync("api/scm", UiJsonContext.Default.ScmList, token);

    /// <summary>How to create a token on the server typed in the SCM dialog.</summary>
    public Task<ScmNewTokens> NewScmTokenAsync(string type, string address, CancellationToken token) =>
        GetAsync(
            $"api/scm/new-token?type={Uri.EscapeDataString(type)}&url={Uri.EscapeDataString(address)}",
            UiJsonContext.Default.ScmNewTokens,
            token
        );

    /// <summary>Adds an SCM connection, or edits <paramref name="editing"/> (an empty token keeps the stored one).</summary>
    public Task SaveScmAsync(string? editing, ScmForm form, CancellationToken token) =>
        PostAsync(
            editing is null ? "api/scm" : $"api/scm/{Uri.EscapeDataString(editing)}/edit",
            form,
            UiJsonContext.Default.ScmForm,
            token
        );

    public Task RemoveScmAsync(string name, CancellationToken token) =>
        PostAsync(
            $"api/scm/{Uri.EscapeDataString(name)}/remove",
            Nothing,
            UiJsonContext.Default.DictionaryStringString,
            token
        );

    /// <summary>
    /// Replaces a connection's GitLab token by a new one that expires on <paramref name="expires"/>, and tests it.
    /// </summary>
    public async Task<ScmRenewal> RenewScmAsync(string name, DateOnly expires, CancellationToken token) =>
        Read(
            await PostAsync(
                $"api/scm/{Uri.EscapeDataString(name)}/renew",
                new ScmRenew { ExpiresAt = expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                UiJsonContext.Default.ScmRenew,
                token,
                RenewLimit
            ),
            UiJsonContext.Default.ScmRenewal
        );

    /// <summary>As long as GitLab's answers and the test after them can take: the server goes on without the page.</summary>
    private static readonly TimeSpan RenewLimit = TimeSpan.FromMinutes(4);

    /// <summary>Tests a saved connection by name, or the form's values as typed (aliases are not tested).</summary>
    public async Task<ScmTest> TestScmAsync(ScmForm form, CancellationToken token) =>
        Read(
            await PostAsync(
                "api/scm/test",
                new ScmForm
                {
                    Name = form.Name,
                    Type = form.Type,
                    Address = form.Address,
                    Token = form.Token,
                },
                UiJsonContext.Default.ScmForm,
                token
            ),
            UiJsonContext.Default.ScmTestAnswer
        ).Test;

    public Task<ToolList> ToolsAsync(CancellationToken token) =>
        GetAsync("api/tools", UiJsonContext.Default.ToolList, token);

    /// <summary>Sets a detected tool up: a provider in the global config, a client's harness MCP server.</summary>
    public async Task<ToolSetupAnswer> SetUpToolAsync(string name, CancellationToken token) =>
        Read(
            await PostAsync(
                $"api/tools/{Uri.EscapeDataString(name)}/setup",
                Nothing,
                UiJsonContext.Default.DictionaryStringString,
                token
            ),
            UiJsonContext.Default.ToolSetupAnswer
        );

    /// <summary>Switches a provider on or off in the global config, whatever its state.</summary>
    public async Task<ToolSetupAnswer> SwitchToolAsync(string name, bool enabled, CancellationToken token) =>
        Read(
            await PostAsync(
                $"api/tools/{Uri.EscapeDataString(name)}/enabled",
                new ToolSwitch { Enabled = enabled },
                UiJsonContext.Default.ToolSwitch,
                token
            ),
            UiJsonContext.Default.ToolSetupAnswer
        );

    /// <summary>The newest version of each pinned provider package (it reads the package sources: slower).</summary>
    public Task<ToolVersions> ToolVersionsAsync(CancellationToken token) =>
        GetAsync("api/tools/versions", UiJsonContext.Default.ToolVersions, token);

    /// <summary>Pins a provider's package to <paramref name="version"/> in the global config.</summary>
    public async Task<ToolSetupAnswer> UpdateToolAsync(string name, string version, CancellationToken token) =>
        Read(
            await PostAsync(
                $"api/tools/{Uri.EscapeDataString(name)}/update",
                new ToolUpdate { Version = version },
                UiJsonContext.Default.ToolUpdate,
                token
            ),
            UiJsonContext.Default.ToolSetupAnswer
        );

    /// <summary>Stops a provider's running shared servers, so the next question starts what is configured now.</summary>
    public async Task<ToolSetupAnswer> RestartToolAsync(string name, CancellationToken token) =>
        Read(
            await PostAsync(
                $"api/tools/{Uri.EscapeDataString(name)}/restart",
                Nothing,
                UiJsonContext.Default.DictionaryStringString,
                token
            ),
            UiJsonContext.Default.ToolSetupAnswer
        );

    public Task<SharedServers> SharedServersAsync(string? projectId, CancellationToken token) =>
        GetAsync(
            "api/shared-servers" + (projectId is null ? "" : "?project=" + Uri.EscapeDataString(projectId)),
            UiJsonContext.Default.SharedServers,
            token
        );

    /// <summary>restart or stop one shared server, or a project's; start a project's stopped shared provider.</summary>
    public Task SharedServerAsync(string action, SharedServerAction body, CancellationToken token) =>
        PostAsync($"api/shared-servers/{action}", body, UiJsonContext.Default.SharedServerAction, token);

    public Task<SearchAnswer> SearchAsync(string query, CancellationToken token) =>
        GetAsync("api/search?q=" + Uri.EscapeDataString(query), UiJsonContext.Default.SearchAnswer, token);

    public Task<DocText> DocAsync(string slug, CancellationToken token) =>
        GetAsync("api/docs/" + Uri.EscapeDataString(slug), UiJsonContext.Default.DocText, token);

    private static T Read<T>(JsonElement answer, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type)
    {
        try
        {
            return answer.Deserialize(type) ?? throw new HarnessApiException("empty answer");
        }
        catch (JsonException exception)
        {
            throw new HarnessApiException("the answer cannot be read", exception);
        }
    }
}
