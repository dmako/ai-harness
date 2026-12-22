using Harness.Core.Providers;
using Harness.Core.Serialization;
using Harness.Infrastructure.Updates;

namespace Harness.Infrastructure.Projects;

/// <summary>
/// Whether the codebase-memory-mcp a provider runs is older than its newest release (TASK-0279), for provider_status,
/// harness ui's providers and Machine › Tools. The version is the one its running server reported (serverInfo), else
/// what its executable prints with --version; the newest release comes from <see cref="CodebaseMemoryRelease"/>.
/// </summary>
public static class CodebaseMemoryUpdate
{
    /// <summary>The version the server reported, else the one its executable prints; empty when neither is known.</summary>
    public static async Task<string> InstalledAsync(
        string command,
        string? serverVersion,
        CancellationToken cancellationToken = default
    )
    {
        if (CodebaseMemoryRelease.Version(serverVersion) is { } reported)
        {
            return reported.Text;
        }

        var answer = await CodebaseMemoryAutoIndex
            .RunAsync(command, ["--version"], cancellationToken)
            .ConfigureAwait(false);
        return answer is { ExitCode: 0 } && CodebaseMemoryRelease.Version(answer.Output) is { } printed
            ? printed.Text
            : "";
    }

    /// <summary>
    /// The update note for the configured codebase-memory provider named <paramref name="provider"/>; null when it
    /// is not that provider, its version is unknown or it is up to date. GitHub is asked (in the background, at most
    /// daily) only while [update] check is on.
    /// </summary>
    public static async Task<ToolRelease?> CheckAsync(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        string provider,
        string? serverVersion,
        string globalConfigurationPath,
        CancellationToken cancellationToken = default
    )
    {
        if (CodebaseMemoryAutoIndex.Find(providers) is not { } found || found.Name != provider)
        {
            return null;
        }

        return await CheckAsync(found.Provider.Command, serverVersion, globalConfigurationPath, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>The update note for the executable <paramref name="command"/> (or the version its server reported).</summary>
    public static async Task<ToolRelease?> CheckAsync(
        string command,
        string? serverVersion,
        string globalConfigurationPath,
        CancellationToken cancellationToken = default
    )
    {
        var installed = await InstalledAsync(command, serverVersion, cancellationToken).ConfigureAwait(false);
        if (installed.Length is 0)
        {
            return null;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!;
        return CodebaseMemoryRelease.Check(
            installed,
            directory,
            UpdateChecker.Configured(globalConfigurationPath).Check
        );
    }

    /// <summary>The note as provider_status and harness ui show it.</summary>
    public static JsonObjectMap View(ToolRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return new JsonObjectMap
        {
            ["installed"] = release.Installed,
            ["latest"] = release.Latest,
            ["url"] = release.Url.ToString(),
            ["detail"] = release.Detail,
            ["fix"] = release.Fix,
        };
    }
}
