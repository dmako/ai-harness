using System.Text.RegularExpressions;
using Harness.Core.Projects;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>
/// Which projects' code can use a file's types (TASK-0338): the project's own and those referencing it, directly or
/// through others. A file a project compiles from outside its folder is that project's too. Whatever the project files
/// leave open (a file in no project, a reference or a linked file that cannot be told) can use everything.
/// </summary>
internal sealed partial class ProjectReach
{
    [GeneratedRegex(
        @"<Compile\s[^>]*Include\s*=\s*[""'](?<files>[^""']*(\.\.|\$\(|@\()[^""']*)",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.ExplicitCapture,
        1000
    )]
    private static partial Regex Linked { get; }

    private const RegexOptions LinkOptions = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    private readonly bool _all;

    /// <summary>The projects of each folder that has one.</summary>
    private readonly Dictionary<string, List<string>> _folders = new(PathIdentity.Comparer);

    /// <summary>Each project and what it references, in the end; null when it may reference anything.</summary>
    private readonly Dictionary<string, HashSet<string>?> _references = new(PathIdentity.Comparer);

    private readonly Dictionary<string, IReadOnlyList<string>> _owners = new(PathIdentity.Comparer);

    /// <summary>The files projects compile from outside their folders.</summary>
    private readonly List<(string Project, Regex Files)> _links = [];

    private ProjectReach(bool all) => _all = all;

    public static ProjectReach Read(AnalysisRepository repository)
    {
        var files = repository.Files;
        var projects = files.Where(file => Is(file, ".csproj")).ToArray();
        List<(string Project, Regex Files)> links = [];
        var reach = new ProjectReach(
            files.Any(file => Is(file, ".projitems"))
                || files
                    .Where(file => Is(file, ".props") || Is(file, ".targets"))
                    .Any(file => Linked.IsMatch(repository.Read(file)))
                || projects.Any(project => !Links(project, repository.Read(project), links))
        );
        if (reach._all)
        {
            return reach;
        }

        reach._links.AddRange(links);
        var build = new StaticMsBuild(repository);
        Dictionary<string, string[]?> direct = new(PathIdentity.Comparer);
        foreach (var project in projects)
        {
            var folder = Folder(project);
            if (!reach._folders.TryGetValue(folder, out var own))
            {
                reach._folders[folder] = own = [];
            }

            own.Add(project);
            var references = build.Evaluate(project).References;
            direct[project] = references.Any(reference => reference.Unresolved)
                ? null
                : [.. references.Select(reference => reference.Path)];
        }

        foreach (var project in projects)
        {
            reach._references[project] = Closure(project, direct);
        }

        return reach;
    }

    /// <summary>Whether code in <paramref name="file"/> can use the types of <paramref name="declaring"/>.</summary>
    public bool Reaches(string file, string declaring)
    {
        if (_all)
        {
            return true;
        }

        var from = Owners(file);
        var to = Owners(declaring);
        return from.Count is 0
            || to.Count is 0
            || from.Any(project =>
                _references.GetValueOrDefault(project) is not { } reached || to.Any(reached.Contains)
            );
    }

    /// <summary>The projects of the nearest folder with one, and those that link the file.</summary>
    private IReadOnlyList<string> Owners(string file)
    {
        if (_owners.TryGetValue(file, out var known))
        {
            return known;
        }

        var folder = Folder(file);
        List<string>? found;
        while (!_folders.TryGetValue(folder, out found) && folder.Length > 0)
        {
            folder = Folder(folder);
        }

        found ??= [];
        if (found.Count > 0 && _links.Exists(link => link.Files.IsMatch(file)))
        {
            found = [.. found, .. _links.Where(link => link.Files.IsMatch(file)).Select(link => link.Project)];
        }

        _owners[file] = found;
        return found;
    }

    /// <summary>The files a project compiles from outside its folder; false when they cannot be told.</summary>
    private static bool Links(string project, string text, List<(string Project, Regex Files)> links)
    {
        foreach (
            var include in Linked
                .Matches(text)
                .SelectMany(match => match.Groups["files"].Value.Split(';', StringSplitOptions.TrimEntries))
                .Where(include => include.Length > 0)
        )
        {
            if (include.Contains("$(", StringComparison.Ordinal) || include.Contains("@(", StringComparison.Ordinal))
            {
                return false;
            }

            List<string> parts = [.. Folder(project).Split('/', StringSplitOptions.RemoveEmptyEntries)];
            foreach (var part in include.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part is not "..")
                {
                    parts.Add(part);
                }
                else if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
                else
                {
                    // outside the repository
                    return false;
                }
            }

            var pattern = Regex
                .Escape(string.Join('/', parts))
                .Replace(@"\*\*/", "(.*/)?", StringComparison.Ordinal)
                .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
                .Replace(@"\?", "[^/]", StringComparison.Ordinal);
            links.Add((project, new($"^{pattern}$", LinkOptions, TimeSpan.FromSeconds(1))));
        }

        return true;
    }

    private static HashSet<string>? Closure(string project, Dictionary<string, string[]?> direct)
    {
        HashSet<string> reached = new([project], PathIdentity.Comparer);
        Queue<string> left = new([project]);
        while (left.TryDequeue(out var next))
        {
            if (!direct.TryGetValue(next, out var references))
            {
                // a project outside the repository, or one that is missing
                continue;
            }

            if (references is null)
            {
                return null;
            }

            foreach (var reference in references.Where(reached.Add))
            {
                left.Enqueue(reference);
            }
        }

        return reached;
    }

    private static bool Is(string file, string extension) =>
        file.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>The folder of a path relative to the repository; empty for the repository's own.</summary>
    internal static string Folder(string path) =>
        path.LastIndexOf('/', StringComparison.Ordinal) is var at and >= 0 ? path[..at] : "";
}
