using System.Globalization;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// Unused C# symbols (TASK-0274): what a provider's arch.dead_code answers (roslyn-backed-mcp's find_unused_symbols,
/// public symbols left out) as one dead-code finding per symbol, keyed by its file and name so marks stay. Known false
/// positives are dropped: generated files, entry points, members markup binds (code-behind of .axaml, .xaml, .razor,
/// .cshtml), members a source generator implements (partial) and members or types with an attribute that lets a
/// framework find them (MCP tools, tests, module initializers, commands). Each project lists at most
/// <see cref="PerProject"/>, types first; a finding says how many more there are, and another when the provider's
/// answer itself was cut. A marked finding is always kept and not counted.
/// </summary>
public static class DeadCodeReader
{
    public const string Kind = "dead-code";

    /// <summary>The most dead-code findings listed per project.</summary>
    public const int PerProject = 50;

    /// <summary>The most unused symbols asked of a provider in one sync.</summary>
    public const int Asked = 1000;

    /// <summary>Attributes that say nothing about how a member is reached: a member with only these stays.</summary>
    private static readonly HashSet<string> Neutral = new(StringComparer.Ordinal)
    {
        "CLSCompliant",
        "Description",
        "DebuggerBrowsable",
        "DebuggerDisplay",
        "DebuggerHidden",
        "DebuggerNonUserCode",
        "DebuggerStepThrough",
        "DoesNotReturn",
        "EditorBrowsable",
        "ExcludeFromCodeCoverage",
        "Experimental",
        "MemberNotNull",
        "MemberNotNullWhen",
        "MethodImpl",
        "Obsolete",
        "Pure",
        "RequiresDynamicCode",
        "RequiresUnreferencedCode",
        "SetsRequiredMembers",
        "SkipLocalsInit",
        "StackTraceHidden",
        "SuppressMessage",
        "UnconditionalSuppressMessage",
    };

    private static readonly string[] CodeBehind = [".axaml.cs", ".xaml.cs", ".razor.cs", ".cshtml.cs"];

    /// <summary>
    /// Asks the providers now: a program without a background measurer, whose sync asks by itself (else
    /// <see cref="DeadCode.DeadCodeReadings"/>).
    /// </summary>
    public static async Task<ProviderArchitectureRead> ProviderDeadCodeAsync(
        IProviderRegistry? registry,
        string root,
        IReadOnlyList<Finding> stored,
        CancellationToken token
    )
    {
        if (registry is null || root.Length is 0)
        {
            return new([], false, []);
        }

        var marked = Marked(stored);
        List<ArchitectureFinding> found = [];
        List<string> notes = [];
        var answered = false;
        foreach (
            var result in await registry
                .CallAsync(new(Capabilities.ArchDeadCode, Limit: Asked), cancellationToken: token)
                .ConfigureAwait(false)
        )
        {
            if (result.Error is not null)
            {
                notes.Add(result.Provider + ": " + result.Error.Message.Split('\n')[0]);
                continue;
            }

            answered = true;
            found.AddRange(Findings(result.Items, result.Truncated, root, marked));
        }
        return new(found, answered, notes);
    }

    /// <summary>The marked findings' keys: they are always kept.</summary>
    internal static HashSet<string> Marked(IReadOnlyList<Finding> stored) =>
        stored.Where(f => f.Kind is Kind && f.Mark is not null).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// The findings for one provider's answer: the symbols kept, at most <see cref="PerProject"/> unmarked ones per
    /// project, plus a finding per project for the rest and one when the answer was cut.
    /// </summary>
    public static IReadOnlyList<ArchitectureFinding> Findings(
        IReadOnlyList<ProviderItem> items,
        bool truncated,
        string root,
        IReadOnlySet<string>? marked = null
    )
    {
        var sources = new SourceFiles(root);
        var projects = new Dictionary<string, string>(StringComparer.Ordinal);
        Dictionary<string, (ArchitectureFinding Finding, int Order)> byKey = new(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (
                item.Path is not { Length: > 0 } path
                || item.Name is not { Length: > 0 } name
                || Excluded(item, sources.Lines(path))
            )
            {
                continue;
            }

            var type = item.Related?.Name ?? "";
            var subject = type.Length > 0 ? type + "." + name : name;
            var key = ArchitectureAnalyzer.Key(Kind, path + "#" + subject);
            var place = $"{path}:{item.StartLine.ToString(CultureInfo.InvariantCulture)} ({subject})";
            if (byKey.TryGetValue(key, out var known))
            {
                // Overloads: one finding, each place its evidence.
                byKey[key] = known with
                {
                    Finding = known.Finding with { Evidence = [.. known.Finding.Evidence ?? [], place] },
                };
                continue;
            }

            byKey[key] = (
                SymbolFinding(item, key, subject, place, ProjectFor(projects, root, path)),
                KindOrder(item.Label ?? "")
            );
        }

        var found = Capped(byKey.Values, marked);
        if (truncated && items.Count > 0)
        {
            found.Add(Cut(items[0]));
        }

        return found;
    }

    private static string ProjectFor(Dictionary<string, string> projects, string root, string path)
    {
        var directory = Path.GetDirectoryName(path) ?? "";
        if (!projects.TryGetValue(directory, out var project))
        {
            project = ProjectOf(root, path);
            projects[directory] = project;
        }

        return project;
    }

    private static ArchitectureFinding SymbolFinding(
        ProviderItem item,
        string key,
        string subject,
        string place,
        string project
    )
    {
        var noun = Noun(item.Label ?? "");
        return new()
        {
            Kind = Kind,
            Level = "info",
            Key = key,
            Measure = 1,
            Title = $"{subject} is not used",
            Why =
                $"Nothing in the solution references this {noun} ({item.Provider} finds no reference to it, "
                + "compiler-exact). Code outside the solution, reflection and markup are not seen, and public "
                + "symbols are not asked.",
            Fix =
                "Delete it, or use it where it was meant to be used. If something the compiler cannot see "
                + "reaches it (reflection, markup, a source generator), mark it by design.",
            Project = project.Length > 0 ? project : null,
            Language = "csharp",
            Evidence = [place],
            Basis = "fact",
            Source = new(item.Provider, item.Tool.Length is 0 ? null : item.Tool),
        };
    }

    /// <summary>Per project the marked findings and at most <see cref="PerProject"/> unmarked ones, plus a finding for the rest.</summary>
    private static List<ArchitectureFinding> Capped(
        IEnumerable<(ArchitectureFinding Finding, int Order)> findings,
        IReadOnlySet<string>? marked
    )
    {
        List<ArchitectureFinding> found = [];
        foreach (var group in findings.GroupBy(pair => pair.Finding.Project ?? "", StringComparer.Ordinal))
        {
            var ordered = group
                .OrderBy(pair => pair.Order)
                .ThenBy(pair => pair.Finding.Key, StringComparer.Ordinal)
                .Select(pair => pair.Finding)
                .ToArray();
            found.AddRange(ordered.Where(f => marked?.Contains(f.Key) is true));
            var unmarked = ordered.Where(f => marked?.Contains(f.Key) is not true).ToArray();
            found.AddRange(unmarked.Take(PerProject));
            if (unmarked.Length > PerProject)
            {
                found.Add(More(group.Key, unmarked.Length - PerProject, ordered[0].Source));
            }
        }

        return found;
    }

    /// <summary>
    /// Harness's own and the provider's findings merged: a project harness finds unused as a whole needs no finding
    /// per symbol in it.
    /// </summary>
    public static IEnumerable<ArchitectureFinding> WithoutUnusedProjects(IReadOnlyList<ArchitectureFinding> found)
    {
        var unused = found
            .Where(f => f.Kind is "unused" && f.Project is { Length: > 0 })
            .Select(f => f.Project ?? "")
            .ToHashSet(StringComparer.Ordinal);
        return unused.Count is 0 ? found : found.Where(f => !(f.Kind is Kind && unused.Contains(f.Project ?? "")));
    }

    /// <summary>
    /// Whether a symbol is a known false positive, from its kind, name, file and the source around its declaration
    /// (<paramref name="lines"/>, empty when the file cannot be read).
    /// </summary>
    public static bool Excluded(ProviderItem item, IReadOnlyList<string> lines)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(lines);
        var path = item.Path ?? "";
        if (
            ChangeCoupling.Generated(path)
            || lines.Take(5).Any(line => line.Contains("<auto-generated", StringComparison.OrdinalIgnoreCase))
        )
        {
            return true;
        }

        // Entry points: Main and the Program class holding it (or the top-level statements).
        if (item.Label is "Method" && item.Name is "Main" || item.Label is "NamedType" && item.Name is "Program")
        {
            return true;
        }

        if (
            item.Label is not "NamedType"
            && CodeBehind.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        )
        {
            return true;
        }

        if (item.StartLine < 1 || item.StartLine > lines.Count)
        {
            return false;
        }

        var declaration = lines[item.StartLine - 1];
        return Partial(declaration, item.Name ?? "")
            || Attributes(lines, item.StartLine - 1).Any(name => !Neutral.Contains(name));
    }

    /// <summary>
    /// A partial member a source generator implements (GeneratedRegex, LoggerMessage, ObservableProperty).
    /// </summary>
    private static bool Partial(string declaration, string name)
    {
        var at = declaration.IndexOf(name, StringComparison.Ordinal);
        var head = at < 0 ? declaration : declaration[..at];
        return head.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Contains("partial", StringComparer.Ordinal);
    }

    /// <summary>
    /// The names of the attributes on the declaration at <paramref name="index"/>: those leading its own line and those
    /// on the lines above it, up to a blank line, a comment or the end of the code before it.
    /// </summary>
    private static List<string> Attributes(IReadOnlyList<string> lines, int index)
    {
        List<string> names = [];
        Leading(lines[index].TrimStart(), names);
        for (var i = index - 1; i >= 0 && i >= index - 40; i--)
        {
            var line = lines[i].Trim();
            if (
                line.Length is 0
                || line.StartsWith("//", StringComparison.Ordinal)
                || line.StartsWith("/*", StringComparison.Ordinal)
                || line.StartsWith('*', StringComparison.Ordinal)
                || line.EndsWith(';', StringComparison.Ordinal)
                || line.EndsWith('{', StringComparison.Ordinal)
                || line.EndsWith('}', StringComparison.Ordinal)
            )
            {
                break;
            }

            Leading(line, names);
        }
        return names;
    }

    /// <summary>The attribute names a line starts with: [A], [A, B(…)] or [method: A].</summary>
    private static void Leading(string line, List<string> names)
    {
        while (line.StartsWith('[', StringComparison.Ordinal))
        {
            var close = line.IndexOf(']', StringComparison.Ordinal);
            var section = close < 0 ? line[1..] : line[1..close];
            var colon = section.IndexOf(':', StringComparison.Ordinal);
            var paren = section.IndexOf('(', StringComparison.Ordinal);
            if (colon >= 0 && (paren < 0 || colon < paren))
            {
                section = section[(colon + 1)..];
            }

            foreach (var part in TopLevel(section))
            {
                var name = part.Split('(')[0].Trim();
                name = name[(name.LastIndexOf('.', StringComparison.Ordinal) + 1)..];
                if (name.EndsWith("Attribute", StringComparison.Ordinal) && name.Length > "Attribute".Length)
                {
                    name = name[..^"Attribute".Length];
                }

                if (name.Length > 0)
                {
                    names.Add(name);
                }
            }

            if (close < 0)
            {
                return;
            }

            line = line[(close + 1)..].TrimStart();
        }
    }

    /// <summary>The comma-separated parts of an attribute section, commas inside parentheses left alone.</summary>
    private static IEnumerable<string> TopLevel(string section)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < section.Length; i++)
        {
            switch (section[i])
            {
                case '(':
                    depth++;
                    break;
                case ')':
                    depth--;
                    break;
                case ',' when depth is 0:
                    yield return section[start..i];
                    start = i + 1;
                    break;
            }
        }
        yield return section[start..];
    }

    /// <summary>The .csproj nearest above a file, relative to the root; empty when none is.</summary>
    private static string ProjectOf(string root, string path)
    {
        var directory = Path.GetDirectoryName(path.Replace('/', Path.DirectorySeparatorChar)) ?? "";
        while (true)
        {
            try
            {
                var project = Directory
                    .EnumerateFiles(Path.Combine(root, directory), "*.csproj")
                    .Order(StringComparer.Ordinal)
                    .FirstOrDefault();
                if (project is not null)
                {
                    return Path.GetRelativePath(root, project).Replace('\\', '/');
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { /* A folder that cannot be listed holds no project. */
            }

            if (directory.Length is 0)
            {
                return "";
            }

            directory = Path.GetDirectoryName(directory) ?? "";
        }
    }

    private static ArchitectureFinding More(string project, int count, FindingSource source) =>
        new()
        {
            Kind = Kind,
            Level = "info",
            Key = ArchitectureAnalyzer.Key(Kind, project + "#more"),
            Measure = count,
            Title =
                $"{count.ToString(CultureInfo.InvariantCulture)} more unused symbols in {Name(project)} are not listed",
            Why =
                $"Harness lists at most {PerProject.ToString(CultureInfo.InvariantCulture)} unused symbols per "
                + "project, types first; the rest are counted here.",
            Fix = "Remove the listed ones first; the next sync lists more.",
            Project = project.Length > 0 ? project : null,
            Language = "csharp",
            Basis = "fact",
            Source = source,
        };

    private static ArchitectureFinding Cut(ProviderItem item) =>
        new()
        {
            Kind = Kind,
            Level = "info",
            Key = ArchitectureAnalyzer.Key(Kind, item.Provider + "#cut"),
            Measure = Asked,
            Title =
                $"Unused symbols: {item.Provider} answered only its first "
                + Asked.ToString(CultureInfo.InvariantCulture),
            Why = "The answer was cut at the number harness asks for, so some unused symbols are not listed anywhere.",
            Fix = "Remove the listed ones first; the next sync asks again.",
            Language = "csharp",
            Basis = "fact",
            Source = new(item.Provider, item.Tool.Length is 0 ? null : item.Tool),
        };

    private static string Name(string project) =>
        project.Length is 0 ? "files in no project" : Path.GetFileNameWithoutExtension(project);

    private static string Noun(string label) =>
        label switch
        {
            "NamedType" => "type",
            "Method" => "method",
            "Property" => "property",
            "Field" => "field",
            "Event" => "event",
            _ => "symbol",
        };

    private static int KindOrder(string label) =>
        label switch
        {
            "NamedType" => 0,
            "Method" => 1,
            "Property" => 2,
            "Field" => 3,
            _ => 4,
        };

    /// <summary>Source files read once per answer; a file that cannot be read has no lines.</summary>
    private sealed class SourceFiles(string root)
    {
        private readonly Dictionary<string, string[]> _read = new(StringComparer.Ordinal);

        public string[] Lines(string path)
        {
            if (_read.TryGetValue(path, out var lines))
            {
                return lines;
            }

            try
            {
                lines = File.ReadAllLines(Path.Combine(root, path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                lines = [];
            }

            _read[path] = lines;
            return lines;
        }
    }
}
