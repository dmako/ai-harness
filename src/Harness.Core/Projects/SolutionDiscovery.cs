namespace Harness.Core.Projects;

/// <summary>What a C# tool loads for a repository: its root's solution, one below it, or a choice to make.</summary>
public sealed record SolutionInput(bool AtRoot = false, string Path = "", IReadOnlyList<string>? Candidates = null)
{
    public string Describe() =>
        (AtRoot, Path, Candidates?.Count ?? 0) switch
        {
            (true, _, _) => "solution at the repository root",
            (_, { Length: > 0 } path, _) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                ? "project " + path + " (no solution found)"
                : "solution " + path,
            (_, _, > 0) => "several solutions below the root (" + string.Join(", ", Candidates!) + "); none chosen",
            _ => "no .sln, .slnx or .csproj at the root or two folders below it",
        };

    /// <summary>True when there is something to load or to choose from.</summary>
    public bool Found => AtRoot || Path.Length > 0 || Candidates is { Count: > 0 };
}

/// <summary>
/// The .NET build inputs of a repository: the .sln, .slnx and .csproj files at its root, else the solutions (or, without
/// one, the projects) up to two folders below it, skipping hidden, build-output and dependency folders.
/// </summary>
public static class SolutionDiscovery
{
    private static readonly HashSet<string> Skipped = new(
        ["bin", "obj", "node_modules", "packages", "artifacts", "TestResults", "vendor"],
        StringComparer.Ordinal
    );

    /// <summary>The .sln, .slnx and .csproj files directly in <paramref name="root"/>, as full paths.</summary>
    public static IReadOnlyList<string> AtRoot(string root)
    {
        try
        {
            return Directory
                .EnumerateFiles(root)
                .Where(IsInput)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The solutions up to two folders below <paramref name="root"/> (a .sln beside its .slnx left out), or the projects
    /// when there is no solution; root-relative paths with '/', in ordinal order.
    /// </summary>
    public static IReadOnlyList<string> Below(string root)
    {
        List<string> solutions = [],
            projects = [];
        void Walk(string directory, int depth)
        {
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (Directory.Exists(entry))
                    {
                        if (depth < 2 && KeepDirectory(entry))
                        {
                            Walk(entry, depth + 1);
                        }
                    }
                    else if (IsSolution(entry))
                    {
                        solutions.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));
                    }
                    else if (IsProject(entry))
                    {
                        projects.Add(Path.GetRelativePath(root, entry).Replace('\\', '/'));
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* Unreadable folders are not input candidates. */
            }
        }
        try
        {
            foreach (var entry in Directory.EnumerateDirectories(root).Where(KeepDirectory))
            {
                Walk(entry, 1);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var both = solutions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        solutions.RemoveAll(path =>
            path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) && both.Contains(path + "x")
        );
        return (solutions.Count > 0 ? solutions : projects).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>The input at the root, the single one below it, or the candidates to choose from.</summary>
    public static SolutionInput Input(string root)
    {
        if (AtRoot(root).Count > 0)
        {
            return new(true);
        }

        var found = Below(root);
        return found.Count switch
        {
            0 => new(),
            1 => new(Path: found[0]),
            _ => new(Candidates: found),
        };
    }

    /// <summary>
    /// The one input to load, as a full path: at the root a single .slnx, else a single .sln, else a single .csproj;
    /// below it the single solution or project there is. Empty when there is none or the choice is not clear.
    /// </summary>
    public static string Find(string root)
    {
        var atRoot = AtRoot(root);
        if (atRoot.Count > 0)
        {
            foreach (var extension in new[] { ".slnx", ".sln", ".csproj" })
            {
                var found = atRoot
                    .Where(path => Path.GetExtension(path).Equals(extension, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (found.Length > 0)
                {
                    return found.Length is 1 ? found[0] : "";
                }
            }
        }

        return Below(root) is [var only] ? Path.GetFullPath(Path.Combine(root, only)) : "";
    }

    private static bool KeepDirectory(string path) =>
        !Path.GetFileName(path).StartsWith('.', StringComparison.Ordinal)
        && !Skipped.Contains(Path.GetFileName(path))
        && new DirectoryInfo(path).LinkTarget is null;

    private static bool IsSolution(string path) =>
        Path.GetExtension(path) is var extension
        && (
            extension.Equals(".sln", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase)
        );

    private static bool IsProject(string path) =>
        Path.GetExtension(path).Equals(".csproj", StringComparison.OrdinalIgnoreCase);

    private static bool IsInput(string path) => IsSolution(path) || IsProject(path);
}
