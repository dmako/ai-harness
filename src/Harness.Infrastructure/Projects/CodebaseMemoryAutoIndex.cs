using System.ComponentModel;
using System.Diagnostics;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;

namespace Harness.Infrastructure.Projects;

/// <summary>Codebase-memory's auto_index setting as its executable reports it.</summary>
public enum AutoIndexState
{
    /// <summary>The executable cannot be run, or its answer is not true or false: nothing to check.</summary>
    Unknown,
    On,
    Off,
}

/// <summary>What 'harness doctor --fix codebase-memory-index' changed or would change.</summary>
public sealed record CodebaseMemoryFix(string Provider, bool Changed, bool Ok, string Message);

/// <summary>
/// The codebase-memory-index check: codebase-memory indexes a repository on its own only with its per-user
/// auto_index setting on (off is its default), and harness's pack only refreshes an index that exists, so with it off
/// a repository nobody indexed by hand stays without a graph and every question there fails (TASK-0281). The fix runs
/// <c>codebase-memory-mcp config set auto_index true</c>; the setting is the user's, so it covers every client.
/// </summary>
public static class CodebaseMemoryAutoIndex
{
    public const string Name = "codebase-memory-index";
    public const string Pack = "codebase-memory";
    public const string Setting = "auto_index";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>The enabled provider that runs codebase-memory: the pack's, or one whose command is its executable.</summary>
    public static (string Name, ProviderConfiguration Provider)? Find(
        IReadOnlyDictionary<string, ProviderConfiguration> providers
    )
    {
        ArgumentNullException.ThrowIfNull(providers);
        foreach (var (name, provider) in providers.OrderBy(pair => pair.Key != Pack).ThenBy(pair => pair.Key))
        {
            if (provider.IsEnabled() && provider.Type is "mcp" && IsCodebaseMemory(name, provider))
            {
                return (name, provider);
            }
        }

        return null;
    }

    private static bool IsCodebaseMemory(string name, ProviderConfiguration provider) =>
        provider.Pack == Pack
        || name == Pack
        || Path.GetFileNameWithoutExtension(provider.Command)
            .Equals("codebase-memory-mcp", StringComparison.OrdinalIgnoreCase);

    /// <summary>The command harness runs to turn the setting on, as shown to the user.</summary>
    public static string SetCommand(ProviderConfiguration provider) => $"{provider.Command} config set {Setting} true";

    /// <summary>The setting now: Unknown when the executable cannot be run or does not answer true or false.</summary>
    public static async Task<AutoIndexState> ReadAsync(
        ProviderConfiguration provider,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(provider);
        var answer = await RunAsync(provider.Command, ["config", "get", Setting], cancellationToken)
            .ConfigureAwait(false);
        if (answer is not { ExitCode: 0 })
        {
            return AutoIndexState.Unknown;
        }

        // "false", or "auto_index = false" in an executable that names the key
        var word = answer
            .Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault()
            ?.Split([' ', '=', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
        return word?.ToUpperInvariant() switch
        {
            "TRUE" => AutoIndexState.On,
            "FALSE" => AutoIndexState.Off,
            _ => AutoIndexState.Unknown,
        };
    }

    /// <summary>
    /// The check for the configured providers; null (skipped) without an enabled codebase-memory provider or a runnable
    /// executable. <paramref name="read"/> tells the setting in place of the executable (harness ui shares one read).
    /// </summary>
    public static async Task<HealthCheck?> CheckAsync(
        IReadOnlyDictionary<string, ProviderConfiguration> providers,
        Func<ProviderConfiguration, CancellationToken, Task<AutoIndexState>>? read,
        CancellationToken cancellationToken
    )
    {
        if (Find(providers) is not { } found)
        {
            return null;
        }

        return Health(found.Name, await (read ?? ReadAsync)(found.Provider, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>The check for a state, with the provider it concerns; null while the state is unknown.</summary>
    public static HealthCheck? Health(string provider, AutoIndexState state) =>
        state switch
        {
            AutoIndexState.On => new(
                Name,
                "ok",
                $"{Pack}'s {Setting} is true: it indexes a repository on its own (provider {provider})"
            ),
            AutoIndexState.Off => new(
                Name,
                "warn",
                $"{Pack}'s {Setting} is false (its default): a repository nobody indexed by hand stays without a graph, "
                    + "and every codebase-memory question there fails",
                $"harness doctor --fix {Name} (shows the change first; runs '{Pack}-mcp config set {Setting} true', a per-user setting)"
            ),
            _ => null,
        };

    /// <summary>
    /// Turns the setting on through the provider's executable (only shows the command with
    /// <paramref name="dryRun"/>); with it on already nothing is run.
    /// </summary>
    public static async Task<CodebaseMemoryFix> ApplyAsync(
        string directory,
        string globalConfigurationPath,
        bool dryRun,
        CancellationToken cancellationToken = default
    )
    {
        var repository = await GitRepository.DiscoverAsync(directory, cancellationToken).ConfigureAwait(false);
        var loaded = ConfigurationLoader.LoadFiles(
            globalConfigurationPath,
            ConfigurationPaths.ProjectPath(repository.Root)
        );
        if (Find(loaded.Value.Providers) is not { } found)
        {
            return new("", false, true, $"{Name}: no enabled codebase-memory provider is configured: nothing to fix");
        }

        var (name, provider) = found;
        var command = SetCommand(provider);
        switch (await ReadAsync(provider, cancellationToken).ConfigureAwait(false))
        {
            case AutoIndexState.On:
                return new(name, false, true, $"{Name}: {Setting} is already true: nothing to fix");
            case AutoIndexState.Unknown:
                return new(
                    name,
                    false,
                    false,
                    $"{Name}: cannot read {Setting} from '{provider.Command}': nothing was changed"
                );
        }

        if (dryRun)
        {
            return new(name, true, true, $"Would run: {command}");
        }

        var answer = await RunAsync(provider.Command, ["config", "set", Setting, "true"], cancellationToken)
            .ConfigureAwait(false);
        if (answer is not { ExitCode: 0 })
        {
            return new(
                name,
                false,
                false,
                $"{command} failed"
                    + (answer is null ? "" : $" (exit {answer.ExitCode}): {(answer.Output + answer.Errors).Trim()}")
            );
        }

        return await ReadAsync(provider, cancellationToken).ConfigureAwait(false) is AutoIndexState.On
            ? new(name, true, true, $"Ran: {command}")
            : new(name, false, false, $"{command} ran, but {Setting} is not true afterwards");
    }

    internal sealed record Answer(int ExitCode, string Output, string Errors);

    /// <summary>Runs the executable for ten seconds at most; null when it cannot be started or took longer.</summary>
    internal static async Task<Answer?> RunAsync(
        string command,
        string[] arguments,
        CancellationToken cancellationToken
    )
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        var start = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return null;
            }

            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var errors = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return new(process.ExitCode, await output.ConfigureAwait(false), await errors.ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }
}
