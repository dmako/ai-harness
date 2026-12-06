using System.Collections.Concurrent;

namespace Harness.Infrastructure.Git;

public sealed partial record GitRepository
{
    /// <summary>A file's identity for a cached answer: missing, or its size and last write.</summary>
    private readonly record struct FileStamp(string Path, bool Exists, long Length, long Written)
    {
        public static FileStamp Of(string path)
        {
            var file = new FileInfo(path);
            return file.Exists ? new(path, true, file.Length, file.LastWriteTimeUtc.Ticks) : new(path, false, 0, 0);
        }

        public bool Unchanged => Of(Path) == this;
    }

    /// <summary>The settings as git read them (the last value of each key), and what the answer depends on.</summary>
    private sealed record ConfigAnswer(
        IReadOnlyDictionary<string, string> Values,
        FileStamp[] Files,
        string Environment
    );

    private static readonly ConcurrentDictionary<string, ConfigAnswer> Configs = new(PathComparer);

    /// <summary>The environment variables that change which configuration git reads.</summary>
    private static readonly string[] ConfigVariables =
    [
        "GIT_CONFIG_GLOBAL",
        "GIT_CONFIG_SYSTEM",
        "GIT_CONFIG_NOSYSTEM",
        "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG_COUNT",
        "HOME",
        "XDG_CONFIG_HOME",
        "USERPROFILE",
    ];

    /// <summary>
    /// <c>core.hooksPath</c> as <c>git config --get core.hooksPath</c> gives it, "" when unset or unreadable
    /// (TASK-0101). git answers once; the answer is kept while every configuration file git read (system, global,
    /// local, worktree and included ones), the files it would read if they appeared, HEAD (for onbranch includes)
    /// and the configuration environment stay as they were.
    /// </summary>
    public async Task<string> HooksPathAsync(CancellationToken token = default) =>
        (await ConfigAsync(token).ConfigureAwait(false)).GetValueOrDefault("core.hookspath", "");

    /// <summary>
    /// <c>user.email</c> and <c>user.name</c> as <c>git config --get</c> gives them in this repository (local,
    /// worktree, global, system and included files, conditional includes too), "" when unset or unreadable. Read
    /// with core.hooksPath in one cached git call (TASK-0233).
    /// </summary>
    public async Task<(string Email, string Name)> UserAsync(CancellationToken token = default)
    {
        var values = await ConfigAsync(token).ConfigureAwait(false);
        return (values.GetValueOrDefault("user.email", "").Trim(), values.GetValueOrDefault("user.name", "").Trim());
    }

    /// <summary>
    /// The repository's configuration as <c>git config --list</c> gives it, the last value of each key (keys in
    /// lower case as git writes them; empty when git cannot be read). git answers once; the answer is kept while every
    /// configuration file git read (system, global, local, worktree and included ones), the files it would read if
    /// they appeared, HEAD (for onbranch includes) and the configuration environment stay as they were.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken token)
    {
        var environment = ConfigEnvironment();
        if (
            Configs.TryGetValue(GitDir, out var known)
            && known.Environment == environment
            && known.Files.All(file => file.Unchanged)
        )
        {
            return known.Values;
        }

        // stamped before git reads them, so a change made meanwhile is seen on the next call
        var candidates = ConfigCandidates().Select(FileStamp.Of).ToArray();
        (int Code, string Output, string Error) result;
        try
        {
            result = await RunAsync(Root, ["config", "--list", "--show-origin", "-z"], token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return EmptyConfig;
        }

        if (result.Code is not 0)
        {
            return EmptyConfig;
        }

        var (values, origins) = ParseConfigEntries(result.Output);
        var read = origins
            .Select(path => Path.GetFullPath(path, Root))
            .Where(path => !candidates.Any(stamp => PathComparer.Equals(stamp.Path, path)))
            .Distinct(PathComparer)
            .Select(FileStamp.Of);
        Configs[GitDir] = new(values, [.. candidates, .. read], environment);
        return values;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyConfig = new Dictionary<string, string>();

    /// <summary>
    /// The last value of <paramref name="key"/> in <c>git config --list --show-origin -z</c> output (what
    /// <c>--get</c> answers), and the files the entries came from.
    /// </summary>
    internal static (string Value, IReadOnlyList<string> Files) ParseConfigList(string output, string key)
    {
        var (values, files) = ParseConfigEntries(output);
        return (values.GetValueOrDefault(key, ""), files);
    }

    /// <summary>
    /// Every key's last value in <c>git config --list --show-origin -z</c> output (keys compared ignoring case), and
    /// the files the entries came from.
    /// </summary>
    private static (Dictionary<string, string> Values, IReadOnlyList<string> Files) ParseConfigEntries(string output)
    {
        Dictionary<string, string> values = new(StringComparer.OrdinalIgnoreCase);
        List<string> files = [];
        var fields = output.Split('\0');
        for (var i = 0; i + 1 < fields.Length; i += 2)
        {
            if (fields[i].StartsWith("file:", StringComparison.Ordinal))
            {
                files.Add(fields[i]["file:".Length..]);
            }

            var entry = fields[i + 1];
            var feed = entry.IndexOf('\n', StringComparison.Ordinal);
            values[feed < 0 ? entry : entry[..feed]] = feed < 0 ? "" : entry[(feed + 1)..];
        }

        return (values, files);
    }

    /// <summary>The configuration files git reads for this repository, whether or not they exist yet.</summary>
    private IEnumerable<string> ConfigCandidates()
    {
        yield return Path.Combine(CommonDir, "config");
        yield return Path.Combine(GitDir, "config.worktree");
        yield return Path.Combine(GitDir, "HEAD");
        if (Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL") is { Length: > 0 } global)
        {
            yield return global;
        }
        else
        {
            var home = Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } set
                ? set
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config
                ? config
                : Path.Combine(home, ".config");
            yield return Path.Combine(xdg, "git", "config");
            yield return Path.Combine(home, ".gitconfig");
        }

        if (Environment.GetEnvironmentVariable("GIT_CONFIG_SYSTEM") is { Length: > 0 } system)
        {
            yield return system;
        }
        else if (!OperatingSystem.IsWindows())
        {
            yield return "/etc/gitconfig";
        }
    }

    private static string ConfigEnvironment() =>
        string.Join(
            '\0',
            ConfigVariables
                .Select(Environment.GetEnvironmentVariable)
                .Concat(
                    Enumerable
                        .Range(
                            0,
                            int.TryParse(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), out var n) ? n : 0
                        )
                        .SelectMany(i =>
                            new[]
                            {
                                Environment.GetEnvironmentVariable($"GIT_CONFIG_KEY_{i}"),
                                Environment.GetEnvironmentVariable($"GIT_CONFIG_VALUE_{i}"),
                            }
                        )
                )
                .Select(value => value ?? "")
        );
}
