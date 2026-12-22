using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Git;
using Harness.Infrastructure.Processes.Shared;

namespace Harness.Infrastructure.Projects;

/// <summary>What 'harness doctor --fix roslyn-config' changed or would change, and the servers to restart for it.</summary>
public sealed record RoslynConfigurationFix(
    ConfigurationFix File,
    string Provider,
    IReadOnlyList<RoslynFinding> Applied,
    IReadOnlyList<SharedServerRecord> Running
);

/// <summary>
/// The roslyn-config check (<see cref="RoslynProviderCheck"/>) for a project, and its fix: the proposed values
/// written into the provider's table in the config file it came from (the project's when it has the table, else the
/// global one), its other lines and comments kept. Server settings go into the table's env, next to the ones the
/// table already sets; the pack's env still applies to the others.
/// </summary>
public static class RoslynProviderFix
{
    private const char Bom = '\uFEFF';

    /// <summary>The check for a worktree with its loaded configuration; null without an enabled roslyn provider.</summary>
    public static RoslynCheck? Check(
        LoadedConfiguration loaded,
        string root,
        string globalConfigurationPath,
        IReadOnlyList<string>? worktrees = null
    )
    {
        ArgumentNullException.ThrowIfNull(loaded);
        if (RoslynProviderCheck.Find(loaded.Value.Providers) is not { } found)
        {
            return null;
        }

        var (name, provider) = found;
        var full = Path.GetFullPath(root);
        var running = Running(globalConfigurationPath, name, full);
        var context = new RoslynContext
        {
            Root = full,
            Worktrees = worktrees is { Count: > 0 } ? worktrees : [full],
            Projects = RoslynProviderCheck.ProjectCount(RoslynProviderCheck.Solution(provider, full)),
            Observed = new ProviderObservations(ProviderObservations.DirectoryFor(globalConfigurationPath)).Read(
                name,
                full
            ),
            PeakMemoryBytes = running.Select(record => record.PeakMemoryBytes).DefaultIfEmpty(0).Max(),
            Restarts = running.Sum(record => record.Restarts),
            Since = new[] { globalConfigurationPath, ConfigurationPaths.ProjectPath(full) }
                .Where(File.Exists)
                .Select(path => new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero))
                .DefaultIfEmpty(DateTimeOffset.MinValue)
                .Max(),
        };
        return RoslynProviderCheck.Evaluate(name, provider, context);
    }

    public static HealthCheck Health(RoslynCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new(RoslynProviderCheck.Name, check.Level, check.Detail, check.Fix);
    }

    /// <summary>The provider's running shared servers for the worktree (every worktree when root is empty).</summary>
    public static IReadOnlyList<SharedServerRecord> Running(
        string globalConfigurationPath,
        string provider,
        string root
    )
    {
        try
        {
            return new SharedServerFiles(
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "shared-servers")
            )
                .Running()
                .Where(record =>
                    record.Provider == provider
                    && (
                        root.Length is 0
                        || string.Equals(
                            Path.GetFullPath(record.Root).TrimEnd(Path.DirectorySeparatorChar),
                            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
                            Core.Projects.PathIdentity.Comparison
                        )
                    )
                )
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Writes every proposed value into the provider's table (only shows it with <paramref name="dryRun"/>). Nothing
    /// to propose changes nothing.
    /// </summary>
    public static async Task<RoslynConfigurationFix> ApplyAsync(
        string directory,
        string globalConfigurationPath,
        bool dryRun,
        CancellationToken cancellationToken = default
    )
    {
        var repository = await GitRepository.DiscoverAsync(directory, cancellationToken).ConfigureAwait(false);
        var root = repository.Root;
        var project = ConfigurationPaths.ProjectPath(root);
        var loaded = ConfigurationLoader.LoadFiles(globalConfigurationPath, project);
        if (Check(loaded, root, globalConfigurationPath) is not { } check)
        {
            return Unchanged(project, "", "no enabled roslyn-backed-mcp provider is configured: nothing to fix", true);
        }

        var proposed = check.Findings.Where(finding => finding.Proposed.Length > 0).ToArray();
        if (proposed.Length is 0)
        {
            return Unchanged(
                project,
                check.Provider,
                $"{RoslynProviderCheck.Name}: nothing to fix ({check.Detail})",
                true
            );
        }

        var path = await LayerAsync(project, check.Table, cancellationToken).ConfigureAwait(false)
            ? project
            : globalConfigurationPath;
        var before = File.Exists(path)
            ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)
            : "";
        var bom = before.StartsWith(Bom, StringComparison.Ordinal) ? Bom.ToString() : "";
        var text = before[bom.Length..];
        var update = Write(
            text.Length is 0 && path == project ? ConfigurationExample.ProjectHeader : text,
            check.Table,
            proposed
        );
        if (update.Problem.Length > 0)
        {
            return Unchanged(path, check.Provider, $"{path} {update.Problem}", false);
        }

        if (!update.Changed)
        {
            return Unchanged(path, check.Provider, $"{path} already sets these [providers.{check.Table}] values", true);
        }

        try
        {
            ConfigurationLoader.LoadFiles(
                globalConfigurationPath,
                project,
                new Dictionary<string, string> { [path] = update.Text }
            );
        }
        catch (InvalidDataException error)
        {
            return Unchanged(path, check.Provider, "the change would not load: " + error.Message, false);
        }

        var lines = proposed.Select(finding => finding.Change).ToArray();
        var running = Running(globalConfigurationPath, check.Provider, "");
        if (dryRun)
        {
            return new(
                new(path, true, lines, $"Would set in [providers.{check.Table}] of {path}:", true),
                check.Provider,
                proposed,
                running
            );
        }

        await ProjectLifecycle
            .WriteConfigurationAsync(path, bom + update.Text, cancellationToken)
            .ConfigureAwait(false);
        return new(
            new(path, true, lines, $"Set in [providers.{check.Table}] of {path}:", true),
            check.Provider,
            proposed,
            running
        );
    }

    private static RoslynConfigurationFix Unchanged(string path, string provider, string message, bool ok) =>
        new(new(path, false, [], message, ok), provider, [], []);

    /// <summary>Whether the project's config has the provider's table: it then replaces the global one whole.</summary>
    private static async Task<bool> LayerAsync(string project, string table, CancellationToken cancellationToken) =>
        File.Exists(project)
        && ConfigurationLoader.ProviderTable(
            await File.ReadAllTextAsync(project, cancellationToken).ConfigureAwait(false),
            table
        )
            is not null;

    /// <summary>
    /// The proposed values set in the table: server settings in its env (a [providers.x.env] table the file has,
    /// else the table's env with the values it already sets), the others as keys of the table.
    /// </summary>
    internal static ConfigurationUpdate Write(string text, string table, IReadOnlyList<RoslynFinding> proposed)
    {
        ArgumentNullException.ThrowIfNull(proposed);
        var header = $"providers.{table}";
        var keys = proposed.Where(finding => !finding.Env).Select(finding => (finding.Key, finding.Proposed)).ToList();
        var env = proposed.Where(finding => finding.Env).ToArray();
        if (env.Length > 0 && HasTable(text, header + ".env"))
        {
            var update = ConfigurationExample.SetTable(
                text,
                header + ".env",
                env.Select(finding => (finding.Key, TomlValues.Toml(finding.Proposed))).ToArray()
            );
            return keys.Count is 0 || update.Problem.Length > 0 ? update : Merge(update, header, keys);
        }

        if (env.Length > 0)
        {
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            if (ConfigurationLoader.ProviderTable(text, table)?["env"] is JsonObject written)
            {
                foreach (var (key, value) in written)
                {
                    values[key] = value is JsonValue scalar && scalar.TryGetValue<string>(out var given) ? given : "";
                }
            }

            foreach (var finding in env)
            {
                values[finding.Key] = finding.Proposed;
            }

            keys.Add(
                (
                    "env",
                    "{ "
                        + string.Join(", ", values.Select(pair => $"{pair.Key} = {TomlValues.Toml(pair.Value)}"))
                        + " }"
                )
            );
        }

        return ConfigurationExample.SetTable(text, header, keys);
    }

    private static ConfigurationUpdate Merge(ConfigurationUpdate first, string header, List<(string, string)> keys)
    {
        var second = ConfigurationExample.SetTable(first.Text, header, keys);
        return second.Problem.Length > 0 ? second : second with { Added = [.. first.Added, .. second.Added] };
    }

    private static bool HasTable(string text, string header) =>
        text.ReplaceLineEndings("\n").Split('\n').Any(line => line.Trim().Split('#')[0].Trim() == "[" + header + "]");

    /// <summary>What the fix said, as harness doctor prints it: the changes, then how to restart.</summary>
    public static IEnumerable<string> Report(RoslynConfigurationFix fix)
    {
        ArgumentNullException.ThrowIfNull(fix);
        return Lines(fix);
    }

    private static IEnumerable<string> Lines(RoslynConfigurationFix fix)
    {
        yield return fix.File.Message;
        foreach (var line in fix.File.Lines)
        {
            yield return "  " + line;
        }

        if (fix.File.Changed && fix.Running.Count > 0)
        {
            var ids = string.Join(" ", fix.Running.Select(record => record.Key[..8]));
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"{fix.Running.Count} running shared server(s) of {fix.Provider} keep the old values until restarted: harness providers sessions restart {ids}"
            );
        }
    }
}
