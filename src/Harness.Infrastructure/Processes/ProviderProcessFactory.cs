using System.ComponentModel;
using System.Diagnostics;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes.Shared;

namespace Harness.Infrastructure.Processes;

/// <summary>
/// Starts provider processes; a shared server's options connect to its broker instead, through the given brokers or the
/// machine's (set when harness itself runs), else the process is started as an ordinary one.
/// </summary>
public sealed class ProviderProcessFactory(SharedServers? shared = null) : IProviderProcessFactory, ISharedServerProbe
{
    /// <summary>A broker for the key runs; false without brokers (no shared server can run then).</summary>
    public bool IsRunning(string key) =>
        (shared ?? SharedServers.Machine) is { } brokers
        && brokers.Files.Running().Any(record => string.Equals(record.Key, key, StringComparison.Ordinal));

    public bool Shares => (shared ?? SharedServers.Machine) is not null;

    public IProviderProcess Start(ProviderProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Shared is not null && (shared ?? SharedServers.Machine) is { } brokers)
        {
            return brokers.Connect(options);
        }

        var (executable, directory, environment) = Prepare(options);
        return OperatingSystem.IsWindows()
            ? WindowsProviderProcess.Start(
                executable,
                options.Arguments,
                directory,
                environment,
                options.AllowDetachedChildren
            )
            : UnixProviderProcess.Start(executable, options.Arguments, directory, environment);
    }

    internal static (string Executable, string Directory, Dictionary<string, string> Environment) Prepare(
        ProviderProcessOptions options
    ) => Prepare(options, CurrentEnvironment());

    /// <summary>
    /// Builds the child environment from <paramref name="current"/>; names that differ only by case (Windows) are kept
    /// once, the first one winning, then the options' overrides apply regardless of case.
    /// </summary>
    internal static (string Executable, string Directory, Dictionary<string, string> Environment) Prepare(
        ProviderProcessOptions options,
        IEnumerable<KeyValuePair<string, string>> current
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Command);
        if (
            options.Command.Contains('\0', StringComparison.Ordinal)
            || options.Arguments.Any(argument => argument.Contains('\0', StringComparison.Ordinal))
        )
        {
            throw new ArgumentException("Process arguments must not contain NUL.", nameof(options));
        }

        ArgumentNullException.ThrowIfNull(current);
        var environment = new Dictionary<string, string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal
        );
        foreach (var (name, value) in current)
        {
            environment.TryAdd(name, value);
        }

        foreach (var (key, value) in options.Environment)
        {
            if (
                key.Length is 0
                || key.Contains('=', StringComparison.Ordinal)
                || key.Contains('\0', StringComparison.Ordinal)
                || value?.Contains('\0', StringComparison.Ordinal) is true
            )
            {
                throw new ArgumentException("Invalid process environment entry.", nameof(options));
            }

            if (value is null)
            {
                environment.Remove(key);
            }
            else
            {
                environment[key] = value;
            }
        }
        var directory = options.WorkingDirectory.Length is 0
            ? System.Environment.CurrentDirectory
            : Path.GetFullPath(options.WorkingDirectory);
        var executable = ResolveExecutable(options.Command, environment);
        return (executable, directory, environment);
    }

    /// <summary>
    /// The harness process's environment. Windows can carry names that differ only by case (an MSYS shell passes both
    /// HOME and home), which the case-sensitive table keeps apart; each name is read back through
    /// <see cref="System.Environment.GetEnvironmentVariable(string)"/>, so the value is the one harness itself sees.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string>> CurrentEnvironment() =>
        System
            .Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Select(entry => new KeyValuePair<string, string>(
                (string)entry.Key,
                (OperatingSystem.IsWindows() ? System.Environment.GetEnvironmentVariable((string)entry.Key) : null)
                    ?? (string)entry.Value!
            ));

    private static string ResolveExecutable(string command, Dictionary<string, string> environment)
    {
        var extensions = Extensions(command, environment);
        if (
            command.Contains(Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || command.Contains(Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
        )
        {
            var full = Path.GetFullPath(command);
            return extensions.Select(extension => full + extension).FirstOrDefault(File.Exists) ?? full;
        }

        foreach (
            var directory in environment
                .GetValueOrDefault("PATH", "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        )
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, command + extension);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        throw new Win32Exception(2, "Provider executable was not found on PATH: " + command);
    }

    /// <summary>
    /// The extensions a command is looked up with. Windows finds a bare name as its shell does, by PATHEXT, limited
    /// to what it can start (.com, .exe, and .bat and .cmd through cmd.exe, as dnx.cmd and npx.cmd are), never as
    /// an extensionless file: the one beside npx.cmd is a POSIX shell script. A name with such an extension is taken
    /// as written.
    /// </summary>
    internal static string[] Extensions(string command, IReadOnlyDictionary<string, string> environment)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [""];
        }

        string[] startable = [".COM", ".EXE", ".BAT", ".CMD"];
        if (startable.Contains(Path.GetExtension(command), StringComparer.OrdinalIgnoreCase))
        {
            return [""];
        }

        var listed = environment
            .GetValueOrDefault("PATHEXT", "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(extension => startable.Contains(extension, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return listed.Length is 0 ? startable : listed;
    }
}
