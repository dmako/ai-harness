using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Harness.Core.Providers;

/// <summary>
/// The workspace a provider's server holds for a repository, as the provider last saw it: loading (or reloading),
/// loaded with its readiness verdict, or failed with the server's error.
/// </summary>
public sealed record ProviderWorkspace
{
    /// <summary>loading, reloading, loaded or failed.</summary>
    public string State { get; init; } = "";

    public DateTimeOffset At { get; init; }

    /// <summary>How long the load (or reload) took, once it ended.</summary>
    public long Ms { get; init; }

    /// <summary>The readiness verdict once asked (ready, restore-needed, build-needed, ...); empty before.</summary>
    public string Verdict { get; init; } = "";

    public int Projects { get; init; }
    public int Errors { get; init; }

    /// <summary>The server says files changed on disk since the load and it has not caught up yet.</summary>
    public bool Stale { get; init; }

    /// <summary>The solution (or project) the workspace holds, and the server's id for it.</summary>
    public string Solution { get; init; } = "";

    public string Workspace { get; init; } = "";

    /// <summary>What the server says to do when the workspace is not ready, or the error of a failed load.</summary>
    public string Detail { get; init; } = "";

    /// <summary>The server is shared: it lives while its broker runs. Otherwise it lives with <see cref="Pid"/>.</summary>
    public bool Shared { get; init; }

    /// <summary>The shared server's key, or the harness process that runs an unshared server.</summary>
    public string Key { get; init; } = "";

    public int Pid { get; init; }
}

/// <summary>
/// One small file per provider and repository under the machine's provider directory (providers/workspaces), written
/// whole by the provider as its workspace loads, reloads and reports its readiness (TASK-0244); harness doctor,
/// harness ui and provider_status read it. Writing is best effort and never fails a call.
/// </summary>
public sealed class ProviderWorkspaces(string directory)
{
    /// <summary>The workspaces directory next to the global config: providers/workspaces.</summary>
    public static string DirectoryFor(string globalConfigurationPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "providers", "workspaces");

    /// <summary>Waits before the next try of a write that found its file open elsewhere.</summary>
    public Action<TimeSpan> Wait { get; init; } = Thread.Sleep;

    public void Write(string provider, string root, ProviderWorkspace workspace)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        var entry = new JsonObject
        {
            ["provider"] = provider,
            ["root"] = root,
            ["state"] = workspace.State,
            ["at"] = workspace.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["ms"] = workspace.Ms,
            ["verdict"] = workspace.Verdict,
            ["projects"] = workspace.Projects,
            ["errors"] = workspace.Errors,
            ["stale"] = workspace.Stale,
            ["solution"] = workspace.Solution,
            ["workspace"] = workspace.Workspace,
            ["detail"] = workspace.Detail.Length > 1000 ? workspace.Detail[..1000] : workspace.Detail,
            ["shared"] = workspace.Shared,
            ["key"] = workspace.Key,
            ["pid"] = workspace.Pid,
        };
        var path = PathFor(provider, root);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Directory.CreateDirectory(directory);
                var temporary = path + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
                File.WriteAllText(temporary, entry.ToJsonString());
                File.Move(temporary, path, overwrite: true);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 4)
            {
                // Windows refuses to replace a file that someone has open, with either of the two errors
                Wait(TimeSpan.FromMilliseconds(20 * (attempt + 1)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return;
            }
        }
    }

    /// <summary>The workspace last recorded for the provider and repository; null when none was.</summary>
    public ProviderWorkspace? Read(string provider, string root)
    {
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(PathFor(provider, root)))?.AsObject();
            if (node is null)
            {
                return null;
            }

            return new()
            {
                State = (string?)node["state"] ?? "",
                At = DateTimeOffset.TryParse(
                    (string?)node["at"],
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var at
                )
                    ? at
                    : DateTimeOffset.MinValue,
                Ms = (long?)node["ms"] ?? 0,
                Verdict = (string?)node["verdict"] ?? "",
                Projects = (int?)node["projects"] ?? 0,
                Errors = (int?)node["errors"] ?? 0,
                Stale = (bool?)node["stale"] ?? false,
                Solution = (string?)node["solution"] ?? "",
                Workspace = (string?)node["workspace"] ?? "",
                Detail = (string?)node["detail"] ?? "",
                Shared = (bool?)node["shared"] ?? false,
                Key = (string?)node["key"] ?? "",
                Pid = (int?)node["pid"] ?? 0,
            };
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or JsonException
                        or InvalidOperationException
                        or FormatException
            )
        {
            return null;
        }
    }

    /// <summary>One file per provider and repository, whichever spelling of the root (c:\ or C:\ on Windows).</summary>
    private string PathFor(string provider, string root)
    {
        var key = OperatingSystem.IsWindows() ? Path.GetFullPath(root).ToUpperInvariant() : Path.GetFullPath(root);
        return Path.Combine(
            directory,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\n" + key)))[..32] + ".json"
        );
    }
}
