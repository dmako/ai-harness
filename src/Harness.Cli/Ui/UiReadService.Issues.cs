using System.Text.Json.Nodes;
using Harness.Core.Retrieval;
using Harness.Core.Serialization;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Workspaces;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    private static readonly string[] ToolingPackagenames =
    [
        "test",
        "nunit",
        "xunit",
        "tunit",
        "mstest",
        "fluentassertions",
        "awesome1ssertions",
        "shouldly",
        "coverlet",
        "moq",
        "nsubstitute",
        "fakeiteasy",
        "bogus",
        "autofixture",
        "analyzer",
        "sonar",
        "stylecop",
        "benchmark",
        "jest",
        "vitest",
        "mocha",
        "eslint",
        "prettier",
    ];

    private static JsonObject Issue(
        string kind,
        string level,
        string subject,
        string summary,
        string title,
        string why,
        IEnumerable<string> projects,
        IEnumerable<JsonObject> evidence
    ) =>
        new()
        {
            ["kind"] = kind,
            ["level"] = level,
            ["subject"] = subject,
            ["summary"] = summary,
            ["title"] = title,
            ["why"] = why,
            ["projects"] = UiJson.Node(projects.ToArray()),
            ["evidence"] = UiJson.Node(evidence.ToArray()),
        };

    private static JsonObject Evidence(string project, string path = "", int line = 0, string note = "")
    {
        JsonObject result = new() { ["project"] = project };
        if (path.Length > 0)
        {
            result["path"] = path;
        }
        if (line > 0)
        {
            result["line"] = line;
        }
        if (note.Length > 0)
        {
            result["note"] = note;
        }
        return result;
    }

    private static async Task<JsonNode?> IssuesAsync(
        IReadOnlyList<WorkspaceMember> members,
        WorkspaceEvidenceReader reader,
        CancellationToken token
    )
    {
        var graph = await reader.DependenciesAsync(token);
        var names = graph.Nodes.ToDictionary(n => n.ProjectId, n => n.Project, StringComparer.Ordinal);
        var edges = graph.Edges.ToDictionary(e => (e.From, e.To));
        var ids = members.ToDictionary(m => m.Name, m => m.Id, StringComparer.Ordinal);
        List<JsonObject> issues = [.. CycleIssues(graph, names, edges)];
        var duplicates = await new WorkspaceDuplicateReader(members, reader).ReadAsync(token);
        issues.AddRange(
            duplicates
                .Groups.Where(g => g.Verdict is not ("extends" or "same name only"))
                .SelectMany(group => DuplicateIssues(group, edges, ids))
        );
        issues.AddRange(await VersionDriftAsync(members, reader, token));
        issues.AddRange(HubIssues(graph, members.Count, names));
        return UiJson.Node(
            new JsonObjectMap
            {
                ["issues"] = issues.OrderBy(i => IssueRank(i["level"]!.GetValue<string>())).ToArray(),
                ["notes"] = new[]
                {
                    "read from the members' files: manifests, declarations and code; evidence for you to judge",
                },
            }
        );
    }

    private static int IssueRank(string level) =>
        level switch
        {
            "problem" => 0,
            "warn" => 1,
            _ => 2,
        };

    private static IEnumerable<JsonObject> CycleIssues(
        WorkspaceDependencyGraph graph,
        Dictionary<string, string> names,
        Dictionary<(string From, string To), WorkspaceDependencyEdge> edges
    )
    {
        foreach (var cycle in Cycles(graph))
        {
            var projects = cycle.Select(id => names[id]).Order(StringComparer.Ordinal).ToArray();
            var evidence = cycle.SelectMany(a =>
                cycle
                    .Where(b => edges.ContainsKey((a, b)))
                    .Select(b =>
                        Evidence(
                            names[a],
                            note: "uses " + names[b] + " (" + string.Join(", ", edges[(a, b)].Packages) + ")"
                        )
                    )
            );
            var subject = string.Join(" ⇄ ", projects);
            yield return Issue(
                "cycle",
                "problem",
                subject,
                "use each other's packages",
                "Cycle: " + subject,
                "These projects use each other's packages, so none of them can be changed, versioned or released on its own; one of the dependencies usually belongs in a shared library or should become an event or API call.",
                projects,
                evidence
            );
        }
    }

    // A copy kept by a project that uses the one it copies; otherwise a plain duplicate, when it is close enough.
    private static List<JsonObject> DuplicateIssues(
        WorkspaceDuplicateGroup group,
        Dictionary<(string From, string To), WorkspaceDependencyEdge> edges,
        Dictionary<string, string> ids
    )
    {
        var holders = group.Copies.Where(c => !c.Extends).ToDictionary(c => c.Project, StringComparer.Ordinal);
        var issues = LocalCopyIssues(group, holders, edges, ids);
        if (issues.Count > 0 || group.Verdict is not ("identical" or "near copy"))
        {
            return issues;
        }
        var what = group.Names?.Count > 0 ? group.Name + " (" + string.Join(", ", group.Names) + ")" : group.Name;
        var action = group.Verdict is "identical" ? "copied" : "nearly copied";
        issues.Add(
            Issue(
                "duplicate",
                "warn",
                what,
                $"{action} in {holders.Count} projects",
                $"{what} is {action} in {holders.Count} projects",
                "The same code in several services has to be fixed and changed in each; if it is a shared concern it belongs in a library, if not the copies will drift apart.",
                holders.Keys,
                holders.Values.Select(c => Evidence(c.Project, c.Path, c.Line))
            )
        );
        return issues;
    }

    private static List<JsonObject> LocalCopyIssues(
        WorkspaceDuplicateGroup group,
        Dictionary<string, WorkspaceCopy> holders,
        Dictionary<(string From, string To), WorkspaceDependencyEdge> edges,
        Dictionary<string, string> ids
    )
    {
        List<JsonObject> issues = [];
        var sources = holders
            .Keys.Where(p => !holders.Keys.Any(q => q != p && edges.ContainsKey((ids[p], ids[q]))))
            .Order(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            var copies = holders
                .Keys.Where(p => p != source && edges.ContainsKey((ids[p], ids[source])))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (copies.Length is 0)
            {
                continue;
            }
            var evidence = new[]
            {
                Evidence(source, holders[source].Path, holders[source].Line, "the one it provides"),
            }.Concat(copies.Select(p => Evidence(p, holders[p].Path, holders[p].Line, "own copy")));
            var many = copies.Length > 1;
            var who = many ? copies.Length + " projects" : copies[0];
            issues.Add(
                Issue(
                    "local-copy",
                    "warn",
                    group.Name,
                    $"{who} keep{(many ? "" : "s")} a copy of {source}'s · {group.Verdict}",
                    $"{group.Name}: {who} {(many ? "each keep" : "keeps")} its own although {(many ? "each" : "it")} uses {source}, which has one ({group.Verdict})",
                    "A project carrying a copy of what a project it already depends on provides drifts from it: fixes land in one place and not the other. Use the provided one, or extend it.",
                    new[] { source }.Concat(copies),
                    evidence
                )
            );
        }
        return issues;
    }

    // A member used by 30–60 % of at least four projects (three or more): a shared library in disguise.
    private static IEnumerable<JsonObject> HubIssues(
        WorkspaceDependencyGraph graph,
        int memberCount,
        Dictionary<string, string> names
    )
    {
        if (memberCount < 4)
        {
            yield break;
        }
        foreach (var node in graph.Nodes)
        {
            var used = graph.Edges.Where(e => e.To == node.ProjectId).ToArray();
            if (used.Length >= 0.6 * memberCount || used.Length < 0.3 * memberCount || used.Length < 3)
            {
                continue;
            }
            yield return Issue(
                "hub",
                "info",
                node.Project,
                $"used by {used.Length} of {memberCount} projects",
                $"{node.Project} is used by {used.Length} of {memberCount} projects",
                "A service many others depend on directly is a shared library in disguise: its changes ripple into each of them, and it can no longer evolve on its own. Worth a deliberate decision.",
                [node.Project],
                used.Select(e => Evidence(names[e.From], note: "uses " + string.Join(", ", e.Packages)))
            );
        }
    }

    internal sealed record PackageUse(string Package, string Version, string Project, string Path, int Line, bool Test);

    internal static async Task<List<JsonObject>> VersionDriftAsync(
        IReadOnlyList<WorkspaceMember> members,
        WorkspaceEvidenceReader reader,
        CancellationToken token
    )
    {
        var uses = await PackageUsesAsync(members, reader, token);
        // a pub package is another one than an npm package of its name (intl, path, http)
        var issues = uses.GroupBy(u => (u.Package, Pub: EcosystemReader.Of(u.Path) is "pub"))
            .Select(DriftIssue)
            .OfType<JsonObject>();
        return [.. issues.OrderBy(i => i["title"]!.GetValue<string>(), StringComparer.Ordinal)];
    }

    private static async Task<HashSet<PackageUse>> PackageUsesAsync(
        IReadOnlyList<WorkspaceMember> members,
        WorkspaceEvidenceReader reader,
        CancellationToken token
    )
    {
        HashSet<PackageUse> uses = [];
        foreach (var member in members)
        {
            try
            {
                var (repo, ecosystem) = await reader.RepositoryAsync(member, token);
                AddPackageUses(uses, member.Name, repo, ecosystem);
            }
            catch (Exception exception) when (ReadError(exception))
            { /* Other members can still provide evidence. */
            }
        }
        return uses;
    }

    // Only a version a manifest states can be compared: unresolved ones and MSBuild properties are left out.
    private static void AddPackageUses(
        HashSet<PackageUse> uses,
        string project,
        AnalysisRepository repository,
        EcosystemReader ecosystem
    )
    {
        foreach (
            var file in repository.Files.Where(p => EcosystemReader.Of(p).Length > 0 && !EcosystemReader.Vendored(p))
        )
        {
            foreach (
                var dependency in ecosystem
                    .Dependencies(file)
                    .Where(d =>
                        !d.Unresolved && d.Version.Length > 0 && !d.Version.StartsWith("$(", StringComparison.Ordinal)
                    )
            )
            {
                uses.Add(
                    new(
                        dependency.Name,
                        dependency.Version,
                        project,
                        dependency.Path,
                        dependency.Line,
                        TaskParsing.IsTestFile(file)
                            || file.EndsWith(".csproj", StringComparison.Ordinal) && ecosystem.DotnetTest(file)
                    )
                );
            }
        }
    }

    // Null unless the package is used at two or more versions by two or more projects.
    private static JsonObject? DriftIssue(IGrouping<(string Package, bool Pub), PackageUse> package)
    {
        var versions = package
            .GroupBy(u => u.Version, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToArray();
        var projects = package
            .Select(u => u.Project)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (versions.Length < 2 || projects.Length < 2)
        {
            return null;
        }
        var majors = versions
            .Select(g => g.Key.Split('.')[0].TrimStart('~', '^', 'v'))
            .Distinct(StringComparer.Ordinal)
            .Count();
        var tooling =
            package.All(u => u.Test)
            || ToolingPackagenames.Contains(package.Key.Package, StringComparer.OrdinalIgnoreCase);
        return Issue(
            "version-drift",
            !tooling && majors > 1 ? "warn" : "info",
            package.Key.Package,
            $"{versions.Length} versions across {projects.Length} projects" + (majors > 1 ? " · different majors" : ""),
            $"{package.Key.Package} at {versions.Length} versions: "
                + string.Join(
                    ", ",
                    versions.Select(g =>
                        g.Key + " (" + g.Select(u => u.Project).Distinct(StringComparer.Ordinal).Count() + ")"
                    )
                ),
            DriftReason(tooling, majors > 1),
            projects,
            versions.SelectMany(g =>
                g.DistinctBy(u => u.Project, StringComparer.Ordinal)
                    .OrderBy(u => u.Project, StringComparer.Ordinal)
                    .Select(u => Evidence(u.Project, u.Path, u.Line, g.Key))
            )
        );
    }

    private static string DriftReason(bool tooling, bool differentMajors) =>
        (tooling, differentMajors) switch
        {
            (true, _) =>
                "Build and test tooling: the projects' builds and tests run on different versions, so they behave differently from one project to the next. Worth aligning, not urgent.",
            (_, true) =>
                "The projects use different major versions of the same package: they may behave differently and data or contracts passed between them can break.",
            _ =>
                "The projects build against different versions of the same package; behaviour can differ between them.",
        };

    private static List<List<string>> Cycles(WorkspaceDependencyGraph graph)
    {
        Dictionary<string, int> index = new(StringComparer.Ordinal),
            low = new(StringComparer.Ordinal);
        HashSet<string> on = new(StringComparer.Ordinal);
        Stack<string> stack = new();
        List<List<string>> result = [];
        var next = 0;
        void Visit(string id)
        {
            index[id] = low[id] = next++;
            stack.Push(id);
            on.Add(id);
            foreach (var target in graph.Edges.Where(e => e.From == id).Select(e => e.To))
            {
                if (!index.TryGetValue(target, out var targetIndex))
                {
                    Visit(target);
                    low[id] = Math.Min(low[id], low[target]);
                }
                else if (on.Contains(target))
                {
                    low[id] = Math.Min(low[id], targetIndex);
                }
            }
            if (low[id] != index[id])
            {
                return;
            }
            List<string> component = [];
            string member;
            do
            {
                member = stack.Pop();
                on.Remove(member);
                component.Add(member);
            } while (member != id);
            if (component.Count > 1)
            {
                result.Add(component);
            }
        }
        foreach (var node in graph.Nodes.Where(n => !index.ContainsKey(n.ProjectId)))
        {
            Visit(node.ProjectId);
        }
        return result;
    }
}
