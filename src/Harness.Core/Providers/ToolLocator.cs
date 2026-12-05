namespace Harness.Core.Providers;

/// <summary>
/// Finds an executable the way a shell would: a configured path or name, else the first of the names on PATH;
/// Windows tries the executable extensions (.exe, .cmd, .bat, .com) when the name has none.
/// </summary>
public sealed class ToolLocator
{
    private readonly string[] _directories;
    private readonly char _separator;
    private readonly string[] _extensions;
    private readonly Func<string, bool> _exists;

    public ToolLocator(string? path = null, bool? windows = null, Func<string, bool>? exists = null)
    {
        var onWindows = windows ?? OperatingSystem.IsWindows();
        _directories = (path ?? Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(onWindows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
        _separator = onWindows ? '\\' : '/';
        _extensions = onWindows ? [".exe", ".cmd", ".bat", ".com"] : [""];
        _exists = exists ?? File.Exists;
    }

    /// <summary>
    /// The full path of <paramref name="configured"/> when given (a path, or a name looked up on PATH), else of
    /// the first of <paramref name="names"/> on PATH; empty when none is found.
    /// </summary>
    public string Find(string configured, params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        return ((configured ?? "").Length > 0 ? [configured!] : names)
                .Select(Locate)
                .FirstOrDefault(found => found is not null)
            ?? "";
    }

    private string? Locate(string name)
    {
        var explicitPath =
            name.Contains('/', StringComparison.Ordinal) || name.Contains('\\', StringComparison.Ordinal);
        var candidates = explicitPath
            ? [name]
            : _directories.Select(directory => directory.TrimEnd('/', '\\') + _separator + name);
        return candidates
            .SelectMany(candidate =>
                Path.GetExtension(candidate).Length > 0
                    ? [candidate]
                    : _extensions.Select(extension => candidate + extension)
            )
            .FirstOrDefault(_exists);
    }
}
