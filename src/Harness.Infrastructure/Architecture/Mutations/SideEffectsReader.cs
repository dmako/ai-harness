using System.Globalization;
using Harness.Core.Architecture;
using Harness.Infrastructure.Configuration;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>
/// Potential side effects as findings and rows (TASK-0283): each member Roslyn-Backed-MCP's find_type_mutations
/// reported as changing state, with the level its mutation scopes are configured at ([architecture.mutations]); by
/// default only members writing outside the process (files, the network, other processes, a database) are findings.
/// A finding is keyed by the member's file and name (no line), so a mark stays on it when the file changes.
/// </summary>
public static class SideEffectsReader
{
    public const string Kind = "side-effect";

    /// <summary>The source tool of the findings.</summary>
    public const string Tool = "roslyn-backed-mcp/find_type_mutations";

    /// <summary>A member's place as its finding's evidence names it: path:line (Type.Member).</summary>
    public static string Place(MutatingMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return member.Path + ":" + member.Line.ToString(CultureInfo.InvariantCulture) + " (" + member.Qualified + ")";
    }

    /// <summary>The members in the order Side effects lists them: the highest level first, then the most called.</summary>
    public static IReadOnlyList<(MutatingMember Member, string? Level)> Rows(
        IReadOnlyList<MutatingMember> members,
        MutationsConfiguration levels
    )
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(levels);
        return members
            .Select(member => (Member: member, Level: levels.LevelOf(member.Scopes)))
            .OrderByDescending(row => Rank(row.Level))
            .ThenByDescending(row => row.Member.External)
            .ThenByDescending(row => row.Member.Callers)
            .ThenBy(row => row.Member.Path, StringComparer.Ordinal)
            .ThenBy(row => row.Member.Line)
            .ThenBy(row => row.Member.Name, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>The findings: one per member whose scopes have a level (not off).</summary>
    public static IReadOnlyList<ArchitectureFinding> Findings(
        IReadOnlyList<MutatingMember> members,
        MutationsConfiguration levels
    ) =>
        Rows(members, levels)
            .Where(row => row.Level is not null)
            .Select(row => Finding(row.Member, row.Level!))
            .ToArray();

    private static int Rank(string? level) =>
        level switch
        {
            "problem" => 3,
            "warn" => 2,
            "info" => 1,
            _ => 0,
        };

    private static ArchitectureFinding Finding(MutatingMember member, string level)
    {
        var reach = Reach(member.Scopes);
        var callers = member.Callers switch
        {
            0 => "Nothing outside its type calls it.",
            1 => "One place outside its type calls it.",
            _ => member.Callers.ToString(CultureInfo.InvariantCulture) + " places outside its type call it.",
        };
        return new()
        {
            Kind = Kind,
            Level = level,
            Key = ArchitectureAnalyzer.Key(Kind, member.Path + "#" + member.Qualified),
            Rank = member.Callers,
            Title = $"{member.Qualified} {reach}",
            Why =
                $"Calling it changes state beyond its result ({string.Join(", ", member.Scopes)}): a caller, a test"
                + $" or a refactoring has to know about it. {callers} Reported by Roslyn-Backed-MCP.",
            Fix = member.External
                ? "Keep the effect at the edge: move the I/O behind an interface its callers can replace, or return"
                    + " what to write and let one caller write it. Expected effects (a store's Save) can stay: mark it"
                    + " by design."
                : "Prefer returning a new value over changing the object's state, or make the state private to the"
                    + " type. Settable state a model needs can stay: mark it by design.",
            Project = Path.GetDirectoryName(member.Path)?.Replace('\\', '/') is { Length: > 0 } dir ? dir : ".",
            Evidence = [Place(member)],
            Language = "csharp",
            Basis = "fact",
            Source = ArchitectureAnalyzer.Harness(Tool),
        };
    }

    /// <summary>What a member's scopes say it writes to, in words.</summary>
    public static string Reach(IReadOnlyList<string> scopes)
    {
        ArgumentNullException.ThrowIfNull(scopes);
        var words = scopes
            .Select(scope =>
                scope switch
                {
                    MutationScopes.Field => "its type's fields",
                    MutationScopes.Collection => "a collection its type holds",
                    MutationScopes.IO => "files",
                    MutationScopes.Network => "the network",
                    MutationScopes.Process => "other processes",
                    MutationScopes.Database => "a database",
                    _ => scope,
                }
            )
            .ToArray();
        return words.Length switch
        {
            0 => "changes state",
            1 => "writes to " + words[0],
            _ => "writes to " + string.Join(", ", words[..^1]) + " and " + words[^1],
        };
    }
}
