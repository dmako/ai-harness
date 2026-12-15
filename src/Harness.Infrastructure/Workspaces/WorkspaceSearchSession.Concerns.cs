using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Harness.Core.Memory;
using Harness.Core.Providers;
using Harness.Core.Retrieval;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Memory;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Workspaces;

public sealed partial class WorkspaceSearchSession
{
    [GeneratedRegex("[A-Za-z][A-Za-z0-9]*", EcosystemReader.RxOptions, 1000)]
    private static partial Regex ConcernWord { get; }

    private static readonly HashSet<string> ConcernStop = new(
        "the and for with how any all our from into that this are its use using handling logic code implementation support".Split(
            ' '
        ),
        StringComparer.Ordinal
    );

    public Task<LibraryAdoption> AdoptionAsync(string library, CancellationToken cancellationToken) =>
        new WorkspaceEvidenceReader(Members).AdoptionAsync(library, cancellationToken);

    public async Task<SimilarConcerns> ConcernAsync(string concern, bool deep, CancellationToken cancellationToken)
    {
        var words = ConcernWords(concern);
        var stems = words.Select(Stem).ToArray();
        List<string> notes = [];
        var code = await ConcernCodeAsync(concern, words, stems, deep, notes, cancellationToken).ConfigureAwait(false);
        var reader = new WorkspaceEvidenceReader(Members);
        List<ConcernMember> output = [];
        foreach (var member in Members)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dependencies = await ConcernDependenciesAsync(reader, member, stems, notes, cancellationToken)
                .ConfigureAwait(false);
            output.Add(
                new(
                    member.Name,
                    code[member.Id]
                        .OrderByDescending(item => item.MatchedWords)
                        .ThenBy(item => TaskParsing.IsTestFile(item.Path))
                        .Take(10)
                        .ToArray(),
                    ConcernDecisions(member, words, stems, cancellationToken),
                    dependencies
                )
            );
        }
        notes.Add(
            "evidence for comparison: names and words matched, not behaviour; harness makes no merge or extraction recommendation"
        );
        return new(concern, words.Length is 0 ? null : words, output, notes);
    }

    // Up to five distinct lowercase words of the concern, without stop words.
    private static string[] ConcernWords(string concern) =>
        ConcernWord
            .Matches(concern)
            .Select(match => Lower(match.Value))
            .Where(word => word.Length >= 3 && !ConcernStop.Contains(word))
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToArray();

    // How many of the concern's stems a name or text contains.
    private static int Matched(string[] stems, string name) =>
        stems.Count(stem => name.Contains(stem, StringComparison.OrdinalIgnoreCase));

    private static void AddNote(List<string> notes, string note)
    {
        if (!notes.Contains(note, StringComparer.Ordinal))
        {
            notes.Add(note);
        }
    }

    /// <summary>Each member's symbols named like the concern, from symbol searches for its symbols, phrases and words.</summary>
    private async Task<Dictionary<string, List<ConcernCode>>> ConcernCodeAsync(
        string concern,
        string[] words,
        string[] stems,
        bool deep,
        List<string> notes,
        CancellationToken cancellationToken
    )
    {
        var code = Members.ToDictionary(member => member.Id, _ => new List<ConcernCode>(), StringComparer.Ordinal);
        HashSet<(string Member, string? Path, string Name)> seen = [];
        var queries = TaskParsing
            .Symbols(concern)
            .Concat(TaskParsing.Phrases(concern))
            .Concat(words)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            var answer = await QueryAsync(new(Capabilities.SymbolSearch, query, Limit: 10), deep, "", cancellationToken)
                .ConfigureAwait(false);
            foreach (var note in answer.Notes.Concat(answer.Errors))
            {
                AddNote(notes, note);
            }

            foreach (var member in Members.Where(member => !answer.Calls.Any(call => call.Project == member.Name)))
            {
                AddNote(
                    notes,
                    member.Name + ": no provider offers symbol search; absence of code is not a negative finding"
                );
            }
            foreach (var hit in answer.Hits)
            {
                if (hit.Item.Name is not { Length: > 0 } name || !seen.Add((hit.Member.Id, hit.Item.Path, name)))
                {
                    continue;
                }

                var matched = Matched(stems, WorkspaceReferences.LastSegment(name));
                if (matched > 0)
                {
                    code[hit.Member.Id]
                        .Add(
                            new(
                                name,
                                string.IsNullOrEmpty(hit.Item.Label) ? null : hit.Item.Label,
                                hit.Item.Path ?? "",
                                hit.Item.StartLine,
                                hit.Item.Provider,
                                matched
                            )
                        );
                }
            }
        }
        return code;
    }

    /// <summary>The member's declared dependencies named like the concern, each package once.</summary>
    private static async Task<List<ConcernDependency>> ConcernDependenciesAsync(
        WorkspaceEvidenceReader reader,
        WorkspaceMember member,
        string[] stems,
        List<string> notes,
        CancellationToken cancellationToken
    )
    {
        List<ConcernDependency> dependencies = [];
        try
        {
            var (repository, ecosystem) = await reader.RepositoryAsync(member, cancellationToken).ConfigureAwait(false);
            foreach (
                var file in repository.Files.Where(file =>
                    EcosystemReader.Of(file).Length > 0 && !EcosystemReader.Vendored(file)
                )
            )
            {
                foreach (
                    var dependency in ecosystem
                        .Dependencies(file)
                        .Where(dependency =>
                            Matched(stems, dependency.Name) > 0
                            && !dependencies.Any(item => item.Package == dependency.Name)
                        )
                )
                {
                    dependencies.Add(new(dependency.Name, dependency.Path, dependency.Line));
                }
            }

            notes.AddRange(repository.Notes.Select(note => member.Name + ": " + note));
        }
        catch (Exception error) when (WorkspaceEvidenceReader.ReadError(error))
        {
            notes.Add(member.Name + ": " + error.Message.Split('\n')[0]);
        }
        return dependencies;
    }

    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The using declaration owns the read-only database; MemoryStore borrows it and the resulting memory dictionaries own no database resources."
    )]
    private static List<Dictionary<string, object?>> ConcernDecisions(
        WorkspaceMember member,
        string[] words,
        string[] stems,
        CancellationToken cancellationToken
    )
    {
        List<Dictionary<string, object?>> decisions = [];
        if (words.Length is 0)
        {
            return decisions;
        }
        try
        {
            using var database = HarnessDatabase.OpenReadOnly(member.DatabasePath);
            var store = new MemoryStore(database);
            var memories = store.Search(
                new()
                {
                    Text = string.Join(' ', words),
                    Types = ["decision", "convention", "constraint", "warning"],
                    Limit = 20,
                },
                cancellationToken
            );
            decisions.AddRange(
                memories
                    .Where(memory => Matched(stems, memory.Content) >= Math.Min(2, words.Length))
                    .Take(5)
                    .Select(MemoryViews.Memory)
            );
        }
        catch (Exception error) when (KnowledgeLevels.IsStorageError(error))
        { /* Optional local knowledge is read-only and never initialized. */
        }
        return decisions;
    }

    [SuppressMessage(
        "Globalization",
        "CA1308:Normalize strings to uppercase",
        Justification = "Concern parsing exposes lowercase words and stems."
    )]
    private static string Lower(string value) => value.ToLowerInvariant();

    private static string Stem(string value) =>
        value.Length switch
        {
            > 7 => value[..^3],
            > 4 when value.EndsWith('s', StringComparison.Ordinal) => value[..^1],
            _ => value,
        };
}
