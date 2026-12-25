using System.Globalization;
using Harness.Core.Architecture;
using Harness.Core.Projects;
using Harness.Infrastructure.Architecture.Clones;

namespace Harness.Infrastructure.Architecture.Complexity;

/// <summary>Cyclomatic complexity findings from the members the clone extractor already tokenized.</summary>
public sealed class ComplexityReader(CloneExtractor extractor)
{
    /// <summary>The source tool of findings whose value Roslyn-Backed-MCP measured (TASK-0245).</summary>
    public const string Measured = "roslyn-backed-mcp/get_complexity_metrics";

    /// <summary>
    /// Findings for the enabled languages (csharp, go, typescript, dart), each with its own thresholds. Exact C# values,
    /// when given (measured by the complexity provider), replace the count of the same C# member; members only the
    /// provider reports (properties, members the count missed) are added.
    /// </summary>
    public IReadOnlyList<ArchitectureFinding> Read(
        IReadOnlyDictionary<string, ComplexityThresholds> languages,
        IReadOnlyList<MeasuredMember>? exact = null
    )
    {
        ArgumentNullException.ThrowIfNull(languages);
        var counted = extractor.Complexity().Where(member => languages.ContainsKey(member.Language)).ToArray();
        // Overloads share a name: their parameter count tells them apart, whichever of them is reported.
        var overloaded = counted
            .GroupBy(member => member.Id, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        var members =
            languages.ContainsKey("csharp") && exact is { Count: > 0 }
                ? WithExact(counted, exact)
                : counted.Select(member => (Member: member, Measured: (MeasuredMember?)null)).ToArray();
        return members
            .Select(pair =>
                (pair.Member, pair.Measured, Level: languages[pair.Member.Language].Level(pair.Member.Complexity))
            )
            .Where(item => item.Level is not null)
            .OrderByDescending(item => item.Member.Complexity)
            .ThenBy(item => item.Member.Path, StringComparer.Ordinal)
            .ThenBy(item => item.Member.Line)
            .Select(item => Finding(item.Member, item.Level!, overloaded.Contains(item.Member.Id), item.Measured))
            .ToArray();
    }

    /// <summary>Every member of the enabled languages with its value, reported or not: the distribution to read.</summary>
    public IReadOnlyList<(ComplexityMember Member, bool Measured)> Values(
        IReadOnlyDictionary<string, ComplexityThresholds> languages,
        IReadOnlyList<MeasuredMember>? exact = null
    )
    {
        ArgumentNullException.ThrowIfNull(languages);
        var counted = extractor.Complexity().Where(member => languages.ContainsKey(member.Language)).ToArray();
        return (
            languages.ContainsKey("csharp") && exact is { Count: > 0 }
                ? WithExact(counted, exact)
                : counted.Select(member => (Member: member, Measured: (MeasuredMember?)null)).ToArray()
        )
            .Select(pair => (pair.Member, pair.Measured is not null))
            .ToArray();
    }

    private static (ComplexityMember Member, MeasuredMember? Measured)[] WithExact(
        IReadOnlyList<ComplexityMember> counted,
        IReadOnlyList<MeasuredMember> exact
    )
    {
        // The provider gives the line a declaration starts on (its attributes included), the count the line of its
        // name: a counted member is the measured one of its file and name that starts closest at or before it.
        var byFile = exact
            .GroupBy(member => member.Path, PathIdentity.Comparer)
            .ToDictionary(group => group.Key, group => group.ToArray(), PathIdentity.Comparer);
        HashSet<MeasuredMember> used = new(ReferenceEqualityComparer.Instance);
        List<(ComplexityMember, MeasuredMember?)> output = [];
        foreach (var member in counted)
        {
            var measured =
                member.Language is "csharp" && byFile.TryGetValue(member.Path, out var candidates)
                    ? candidates
                        .Where(candidate =>
                            !used.Contains(candidate)
                            && candidate.Line <= member.Line
                            && member.Line - candidate.Line <= Reach
                            && Short(candidate.Name) == Short(member.Name)
                        )
                        .MaxBy(candidate => candidate.Line)
                    : null;
            if (measured is not null)
            {
                used.Add(measured);
                output.Add((member with { Complexity = measured.Complexity }, measured));
            }
            else
            {
                output.Add((member, null));
            }
        }
        // Generated, test and vendored files stay out, as they do for the count from source.
        foreach (var measured in exact.Where(member => !used.Contains(member) && CloneExtractor.Reads(member.Path)))
        {
            output.Add(
                (new(measured.Path, measured.Name, measured.Line, 0, measured.Complexity, 0, "csharp"), measured)
            );
        }
        return output.ToArray();
    }

    /// <summary>How many lines of attributes and signature may lie between a declaration's start and its name.</summary>
    private const int Reach = 60;

    /// <summary>A member's finding evidence, "path:line (name)": how the complexity view finds a function's finding.</summary>
    public static string Place(ComplexityMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return $"{member.Path}:{member.Line.ToString(CultureInfo.InvariantCulture)} ({member.Name})";
    }

    private static string Short(string name) => name[(name.LastIndexOf('.', StringComparison.Ordinal) + 1)..];

    private static ArchitectureFinding Finding(
        ComplexityMember member,
        string level,
        bool overloaded,
        MeasuredMember? measured
    )
    {
        var complexity = member.Complexity.ToString(CultureInfo.InvariantCulture);
        var id = overloaded ? member.Id + "/" + member.Parameters.ToString(CultureInfo.InvariantCulture) : member.Id;
        var risk = level switch
        {
            "problem" => "too many to test: a hotspot that needs breaking down",
            "warn" => "hard to test exhaustively: a strong refactoring candidate",
            _ => "still manageable, but worth a second look in review",
        };
        var how = measured is null
            ? Counted(member.Language)
            : "Measured by Roslyn-Backed-MCP (maintainability index "
                + measured.Maintainability.ToString(CultureInfo.InvariantCulture)
                + ").";
        return new()
        {
            Kind = "complexity",
            Level = level,
            Key = ArchitectureAnalyzer.Key("complexity", id),
            Measure = member.Complexity,
            Rank = member.Complexity,
            Title = $"{member.Name} has cyclomatic complexity {complexity}",
            Why = $"{complexity} independent paths run through it, {risk}. " + how,
            Fix =
                2 * member.Cases >= member.Complexity
                    ? "Most paths are switch cases: a lookup table or one type per case (polymorphism) keeps each"
                        + " case small. A flat switch that only maps values can stay: mark it by design."
                    : "Extract its separate steps into methods of their own, and return early with guard clauses"
                        + " instead of nesting conditions.",
            Project = Path.GetDirectoryName(member.Path)?.Replace('\\', '/') is { Length: > 0 } dir ? dir : ".",
            Evidence = [Place(member)],
            Language = member.Language,
            Basis = "fact",
            Source = ArchitectureAnalyzer.Harness(measured is null ? "internal/complexity" : Measured),
        };
    }

    private static string Counted(string language) =>
        language switch
        {
            "go" => "Counted from its source as gocyclo counts it (if, for, case clauses and &&/||, with its"
                + " closures).",
            "typescript" => "Counted from its source as ESLint's complexity rule counts it (branches, loops, case,"
                + " catch, ?:, ?., ?? and &&/||, with the arrows and functions inside it).",
            "dart" => "Counted from its source as ESLint's complexity rule counts JavaScript (branches and loops, in"
                + " collections too, case, switch arms, catch, ?:, null-aware operators and &&/||, with its closures and"
                + " local functions).",
            _ => "Counted from its source as Roslyn-Backed-MCP counts it (branches, loops, case labels, switch"
                + " arms, catch, ?:, ?? and &&/||, with its lambdas and local functions); the compiler's value can"
                + " differ by one or two.",
        };
}
