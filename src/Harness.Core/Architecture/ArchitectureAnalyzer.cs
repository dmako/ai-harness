namespace Harness.Core.Architecture;

/// <summary>Analyzes file references; names provide roles, never compiler facts.</summary>
public static class ArchitectureAnalyzer
{
    public static string Key(string kind, params string[] units) => kind + ":" + string.Join('|', units);

    public static FindingSource Harness(string? tool = null) => new("harness", tool);

    public static ArchitectureFinding Complete(ArchitectureFinding finding, FindingSource? source = null)
    {
        var confidence = finding.Kind switch
        {
            "layering" => 0.6,
            "chatty" => 0.7,
            "contract-unused" => 0.5,
            "shared-database" => 0.6,
            _ => 0,
        };
        var defaultBasis = confidence > 0 ? "heuristic" : "fact";
        var basis = finding.Basis.Length > 0 ? finding.Basis : defaultBasis;
        return finding with
        {
            Key = finding.Key.Length > 0 ? finding.Key : Key(finding.Kind, finding.Project ?? finding.Title),
            Measure = finding.Measure is 0 ? Math.Max(1, finding.Evidence?.Count ?? 0) : finding.Measure,
            Basis = basis,
            Confidence = basis is "heuristic" && finding.Confidence is 0 ? confidence : finding.Confidence,
            Source = finding.Source.Provider.Length > 0 ? finding.Source : source ?? Harness(),
        };
    }

    public static int Severity(string level) =>
        level switch
        {
            "problem" => 0,
            "warn" => 1,
            "info" => 2,
            _ => 0,
        };

    public static IReadOnlyList<string> At(BuildUnit unit, string target) =>
        [unit.ReferenceLocations?.GetValueOrDefault(target) ?? unit.Path];

    public static ProjectArchitecture Analyze(ProjectBuild build, Func<string, bool>? used = null)
    {
        var byPath = build.Projects.ToDictionary(unit => unit.Path, StringComparer.Ordinal);
        var (components, members) = Components(build.Projects, byPath);
        Dictionary<int, int> layers = [];
        int Visit(int component)
        {
            if (layers.TryGetValue(component, out var layer))
            {
                return layer;
            }

            layers[component] = 0;
            foreach (var path in members[component])
            {
                foreach (var reference in byPath[path].References)
                {
                    if (components.TryGetValue(reference, out var target) && target != component)
                    {
                        layer = Math.Max(layer, Visit(target) + 1);
                    }
                }
            }

            return layers[component] = layer;
        }
        var referencedBy = Incoming(build.Projects, unit => unit.References);
        // build-order-only references count only for the unused finding and the views
        var buildOrderBy = Incoming(build.Projects, unit => unit.BuildOrder ?? []);
        var projects = build
            .Projects.Select(unit => new LayeredUnit(unit)
            {
                Layer = Visit(components[unit.Path]),
                Role = RoleOf(build.Language, unit),
                ReferencedBy = referencedBy.GetValueOrDefault(unit.Path) ?? [],
                BuildOrderBy = buildOrderBy.GetValueOrDefault(unit.Path),
            })
            .ToArray();
        var findings = Findings(build, projects, byPath, members.Where(component => component.Count > 1), used);
        return new(
            build.Language,
            build.Noun,
            build.Solutions,
            projects,
            findings,
            projects.Length is 0 ? 0 : projects.Max(unit => unit.Layer) + 1
        );
    }

    /// <summary>For each unit, the units whose chosen references name it, in path order.</summary>
    private static Dictionary<string, IReadOnlyList<string>> Incoming(
        IReadOnlyList<BuildUnit> units,
        Func<BuildUnit, IEnumerable<string>> references
    ) =>
        units
            .SelectMany(unit => references(unit).Select(target => (target, unit.Path)))
            .GroupBy(pair => pair.target, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group.Select(pair => pair.Path).Order(StringComparer.Ordinal).ToArray(),
                StringComparer.Ordinal
            );

    /// <summary>
    /// What the finding rules read: the build, its units by path, their roles and the noun for a unit.
    /// </summary>
    private sealed record FindingInput(
        ProjectBuild Build,
        Dictionary<string, BuildUnit> ByPath,
        Dictionary<string, string?> RoleByPath,
        string Noun
    );

    private static ArchitectureFinding[] Findings(
        ProjectBuild build,
        LayeredUnit[] projects,
        Dictionary<string, BuildUnit> byPath,
        IEnumerable<List<string>> cycles,
        Func<string, bool>? used
    )
    {
        var input = new FindingInput(
            build,
            byPath,
            projects.ToDictionary(unit => unit.Path, unit => unit.Role, StringComparer.Ordinal),
            build.Noun.Length is 0 ? "project" : build.Noun
        );
        List<ArchitectureFinding> found = [.. cycles.Select(cycle => CycleFinding(input, cycle))];
        foreach (var unit in projects)
        {
            foreach (var reference in unit.References)
            {
                found.AddRange(ReferenceFindings(input, unit, reference));
            }

            foreach (var reference in (unit.BuildOrder ?? []).Where(reference => !byPath.ContainsKey(reference)))
            {
                found.Add(MissingFinding(input, unit, reference));
            }

            if (UnresolvedFinding(input, unit) is { } unresolved)
            {
                found.Add(unresolved);
            }

            if (UnusedFinding(input, unit, used) is { } unused)
            {
                found.Add(unused);
            }

            if (build.Solutions.Count > 0 && unit.Solutions.Count is 0)
            {
                found.Add(
                    new()
                    {
                        Kind = "no-solution",
                        Level = "warn",
                        Title = unit.Name + " is in no solution",
                        Why =
                            "Building or testing the solution skips it, and so do tools that load the solution (roslyn-backed-mcp).",
                        Fix = "Add it to the solution, or delete it if it is obsolete.",
                        Project = unit.Path,
                        Evidence = [unit.Path],
                    }
                );
            }
        }
        found.AddRange(SolutionFindings(input));
        var reader = build.Language switch
        {
            "dotnet" => "internal/dotnet",
            "go" => "internal/goarch",
            "typescript" => "internal/tsarch",
            "dart" => "internal/dartarch",
            _ => null,
        };
        return found
            .Concat(build.Extra)
            .Select(finding => Complete(finding, Harness(reader)))
            .OrderBy(finding => Severity(finding.Level))
            .ToArray();
    }

    /// <summary>A circle of units, with up to six references that close it.</summary>
    private static ArchitectureFinding CycleFinding(FindingInput input, List<string> cycle)
    {
        var byPath = input.ByPath;
        List<string> evidence = [];
        foreach (var path in cycle)
        {
            var target = byPath[path]
                .References.FirstOrDefault(reference => cycle.Contains(reference, StringComparer.Ordinal));
            if (target is not null && evidence.Count < 6)
            {
                evidence.Add(
                    At(byPath[path], target)[0] + " (" + byPath[path].Name + " → " + byPath[target].Name + ")"
                );
            }
        }
        return new()
        {
            Kind = "cycle",
            Level = "problem",
            Title =
                $"{cycle.Count} {input.Noun}s depend on each other in a circle: "
                + string.Join(", ", cycle.Select(path => byPath[path].Name)),
            Why = input.Build.Language is "dotnet"
                ? "MSBuild cannot build a circle of project references."
                : "Each of them reaches the others through its references, so none of them can be changed, tested or understood alone.",
            Fix =
                "Move what they share into a lower unit, or turn one reference around (the lower one owns an interface the higher one implements).",
            Project = cycle[0],
            Evidence = evidence,
            Key = Key("cycle", [.. cycle.Order(StringComparer.Ordinal)]),
            Measure = cycle.Count,
        };
    }

    /// <summary>A reference to a missing unit; otherwise one to a test unit, and one up the layers.</summary>
    private static List<ArchitectureFinding> ReferenceFindings(FindingInput input, LayeredUnit unit, string reference)
    {
        if (!input.ByPath.TryGetValue(reference, out var target))
        {
            return [MissingFinding(input, unit, reference)];
        }

        List<ArchitectureFinding> found = [];
        if (target.Kind is "test" && unit.Kind is not "test")
        {
            found.Add(
                new()
                {
                    Kind = "test-reference",
                    Level = "problem",
                    Title = unit.Name + " references the test " + input.Noun + " " + target.Name,
                    Why = "Production code that depends on tests ships test code and its test frameworks.",
                    Fix =
                        "Move what production needs out of the test project; shared test helpers go into a test-support project only tests reference.",
                    Project = unit.Path,
                    Evidence = At(unit, reference),
                    Key = Key("test-reference", unit.Path, reference),
                }
            );
        }

        if (LayeringFinding(input, unit, reference, target) is { } layering)
        {
            found.Add(layering);
        }

        return found;
    }

    private static ArchitectureFinding MissingFinding(FindingInput input, BuildUnit unit, string reference) =>
        new()
        {
            Kind = "missing-project",
            Level = "warn",
            Title = unit.Name + " references a " + input.Noun + " that is not there",
            Why = reference + " does not exist in the repository.",
            Fix = "Remove the stale reference, or restore what it points to.",
            Project = unit.Path,
            Evidence = At(unit, reference),
            Key = Key("missing-project", unit.Path, reference),
        };

    /// <summary>
    /// One finding for a unit's references that still hold @( or $( after the static read: what they
    /// name is unknown, so they are neither checked nor drawn.
    /// </summary>
    private static ArchitectureFinding? UnresolvedFinding(FindingInput input, BuildUnit unit)
    {
        if (unit.UnresolvedReferences is not { Count: > 0 } unresolved)
        {
            return null;
        }

        var expressions = unresolved.Keys.Order(StringComparer.Ordinal).ToArray();
        return new()
        {
            Kind = "unresolved-reference",
            Level = "info",
            Title = unit.Name + " has references harness cannot resolve: " + string.Join(", ", expressions),
            Why =
                "Reading the project files without running MSBuild, harness cannot tell which "
                + input.Noun
                + "s they name (an item list or property set in a target, an SDK or the command line), so they are"
                + " neither drawn nor checked.",
            Fix =
                "Nothing to fix if the build resolves them; to have them read, declare the item list or property in"
                + " the project or a file it imports.",
            Project = unit.Path,
            Evidence = expressions.Select(expression => unresolved[expression] + " (" + expression + ")").ToArray(),
            Key = Key("unresolved-reference", unit.Path),
        };
    }

    /// <summary>A library whose role ranks below the role of the unit it references.</summary>
    private static ArchitectureFinding? LayeringFinding(
        FindingInput input,
        LayeredUnit unit,
        string reference,
        BuildUnit target
    )
    {
        var language = input.Build.Language;
        var targetRole = input.RoleByPath[reference];
        var fromRank = Rank(language, unit.Role);
        var toRank = Rank(language, targetRole);
        if (unit.Kind is not "library" || fromRank < 0 || toRank < 0 || fromRank >= toRank)
        {
            return null;
        }

        return new()
        {
            Kind = "layering",
            Level = "warn",
            Title = $"{unit.Name} ({unit.Role}) references {target.Name} ({targetRole})",
            Why =
                $"A lower layer depends on a higher one: {unit.Role} should not know {targetRole}. Roles are read from the names.",
            Fix =
                "Move the used code down to a lower unit, or let the lower unit own an interface the higher one implements.",
            Project = unit.Path,
            Evidence = At(unit, reference),
            Key = Key("layering", unit.Path, reference),
        };
    }

    /// <summary>
    /// A library nothing but tests references: unused, or (with a package) unused by any workspace member
    /// as well.
    /// </summary>
    private static ArchitectureFinding? UnusedFinding(FindingInput input, LayeredUnit unit, Func<string, bool>? used)
    {
        if (
            unit.Kind is not "library"
            || unit.ReferencedBy.Concat(unit.BuildOrderBy ?? []).Any(path => input.ByPath[path].Kind is not "test")
        )
        {
            return null;
        }

        var onlyTests = unit.ReferencedBy.Count > 0 ? " except its tests" : "";
        if (unit.Package is null)
        {
            return new()
            {
                Kind = "unused",
                Level = "warn",
                Title = unit.Name + " is not used",
                Why = "No " + input.Noun + " references it" + onlyTests + ".",
                Fix = "Delete it, or use it where it was meant to be used.",
                Project = unit.Path,
                Evidence = [unit.Path],
            };
        }

        if (used is null || used(unit.Package))
        {
            return null;
        }

        return new()
        {
            Kind = "unused",
            Level = "info",
            Title = unit.Name + " is used by nothing here and no workspace member",
            Why =
                "Nothing in the repository references it"
                + onlyTests
                + " and no other member references its package "
                + unit.Package
                + "; it may still be used outside the workspace.",
            Fix = "Check whether anything outside the workspace uses its package; if nothing does, it can go.",
            Project = unit.Path,
            Evidence = [unit.Path],
        };
    }

    /// <summary>Projects a solution names that are missing, and projects only some of the solutions hold.</summary>
    private static List<ArchitectureFinding> SolutionFindings(FindingInput input)
    {
        var solutions = input.Build.Solutions;
        List<ArchitectureFinding> found = [];
        foreach (var solution in solutions)
        {
            foreach (var missing in solution.Missing ?? [])
            {
                found.Add(
                    new()
                    {
                        Kind = "missing-project",
                        Level = "warn",
                        Title = solution.Path.Split('/')[^1] + " names a " + input.Noun + " that is not there",
                        Why = missing + " does not exist; the solution does not load cleanly.",
                        Fix = "Remove the stale entry from the solution, or restore the project.",
                        Evidence = [solution.Path],
                        Key = Key("missing-project", solution.Path, missing),
                    }
                );
            }
        }

        if (solutions.Count <= 1)
        {
            return found;
        }

        var partial = solutions
            .SelectMany(solution => solution.Projects)
            .GroupBy(path => path, StringComparer.Ordinal)
            .Where(group => group.Count() < solutions.Count)
            .Select(group => input.ByPath.TryGetValue(group.Key, out var unit) ? unit.Name : "")
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (partial.Length > 0)
        {
            found.Add(
                new()
                {
                    Kind = "solutions-differ",
                    Level = "info",
                    Title = "The solutions hold different projects",
                    Why =
                        "Only some solutions include "
                        + string.Join(", ", partial)
                        + "; which solution is built decides what is checked.",
                    Fix =
                        "Decide which solution is the one that is built and checked, and keep the others in step (or say why they differ).",
                    Evidence = solutions.Select(solution => solution.Path).ToArray(),
                    Key = Key("solutions-differ"),
                    Measure = partial.Length,
                }
            );
        }

        return found;
    }

    private static (Dictionary<string, int> Components, List<List<string>> Members) Components(
        IReadOnlyList<BuildUnit> units,
        Dictionary<string, BuildUnit> byPath
    )
    {
        Dictionary<string, int> index = new(StringComparer.Ordinal),
            low = new(StringComparer.Ordinal),
            components = new(StringComparer.Ordinal);
        HashSet<string> on = new(StringComparer.Ordinal);
        Stack<string> stack = [];
        List<List<string>> members = [];
        var next = 0;
        void Strong(string path)
        {
            index[path] = low[path] = next++;
            stack.Push(path);
            on.Add(path);
            foreach (var target in byPath[path].References.Where(byPath.ContainsKey))
            {
                if (!index.TryGetValue(target, out var targetIndex))
                {
                    Strong(target);
                    low[path] = Math.Min(low[path], low[target]);
                }
                else if (on.Contains(target))
                {
                    low[path] = Math.Min(low[path], targetIndex);
                }
            }
            if (low[path] != index[path])
            {
                return;
            }

            List<string> component = [];
            string member;
            do
            {
                member = stack.Pop();
                on.Remove(member);
                components[member] = members.Count;
                component.Add(member);
            } while (member != path);
            component.Sort(StringComparer.Ordinal);
            members.Add(component);
        }
        foreach (var unit in units.Where(unit => !index.ContainsKey(unit.Path)))
        {
            Strong(unit.Path);
        }

        return (components, members);
    }

    private static readonly (string Name, string[] Words)[] DotnetRoles =
    [
        (
            "model",
            [
                "models",
                "model",
                "contracts",
                "contract",
                "domain",
                "entities",
                "entity",
                "dto",
                "dtos",
                "abstractions",
                "enums",
            ]
        ),
        (
            "data",
            [
                "dal",
                "data",
                "dataaccess",
                "persistence",
                "repositories",
                "repository",
                "infrastructure",
                "entityframeworkcore",
                "migrations",
            ]
        ),
        ("logic", ["bl", "bll", "business", "businesslogic", "services", "application", "logic"]),
        ("api", ["webapi", "api", "web", "host", "server", "worker", "functions"]),
    ];
    private static readonly (string Name, string[] Words)[] GoRoles =
    [
        (
            "base",
            ["util", "utils", "types", "model", "models", "errors", "log", "logging", "config", "buildinfo", "version"]
        ),
        ("data", ["storage", "store", "db", "database", "repository", "repo", "sqlite", "postgres", "cache"]),
        ("logic", ["service", "services", "domain", "core", "app", "usecase", "usecases"]),
        ("api", ["server", "api", "http", "handler", "handlers", "gui", "web", "cli", "grpc", "rest"]),
    ];
    private static readonly (string Name, string[] Words)[] TypeScriptRoles =
    [
        (
            "base",
            [
                "types",
                "typings",
                "models",
                "model",
                "constants",
                "utils",
                "util",
                "lib",
                "libs",
                "helpers",
                "config",
                "assets",
                "theme",
                "styles",
                "i18n",
                "locales",
                "core",
                "shared",
                "common",
            ]
        ),
        (
            "data",
            [
                "api",
                "apis",
                "services",
                "service",
                "store",
                "stores",
                "state",
                "queries",
                "actions",
                "context",
                "contexts",
                "providers",
                "redux",
                "slices",
                "clients",
                "client",
            ]
        ),
        ("hooks", ["hooks"]),
        ("ui", ["components", "component", "ui", "layouts", "layout", "widgets", "icons", "form", "forms"]),
        ("feature", ["features", "feature", "modules", "module", "containers", "domains"]),
        ("page", ["pages", "routes", "routing", "router", "views", "screens", "app"]),
    ];

    /// <summary>
    /// Flutter's usual folder names, for a layer-first app (data, sections, widgets) and a feature-first one (app,
    /// core, features). The app's shell, router and service locator have a role and no rank, see <see cref="Rank"/>.
    /// </summary>
    private static readonly (string Name, string[] Words)[] DartRoles =
    [
        (
            "base",
            [
                "core",
                "common",
                "shared",
                "foundation",
                "utils",
                "util",
                "utilities",
                "helpers",
                "helper",
                "extensions",
                "constants",
                "enums",
                "types",
                "models",
                "model",
                "entities",
                "entity",
                "dto",
                "dtos",
                "config",
                "theme",
                "themes",
                "styles",
                "assets",
                "resources",
                "l10n",
                "i18n",
                "localization",
                "localizations",
                "generated",
                "gen",
            ]
        ),
        ("domain", ["domain", "usecases", "usecase", "use_cases", "use_case", "interactors"]),
        (
            "data",
            [
                "data",
                "api",
                "network",
                "networking",
                "repositories",
                "repository",
                "services",
                "service",
                "datasources",
                "datasource",
                "data_sources",
                "data_source",
                "storage",
                "database",
                "db",
                "persistence",
                "cache",
                "client",
                "clients",
            ]
        ),
        (
            "state",
            [
                "bloc",
                "blocs",
                "cubit",
                "cubits",
                "state",
                "states",
                "store",
                "stores",
                "provider",
                "providers",
                "notifiers",
                "controllers",
                "viewmodels",
                "viewmodel",
                "view_models",
                "view_model",
            ]
        ),
        (
            "ui",
            [
                "widgets",
                "widget",
                "components",
                "component",
                "ui",
                "ui_kit",
                "design_system",
                "layouts",
                "dialogs",
                "icons",
            ]
        ),
        ("feature", ["sections", "section", "features", "feature", "modules", "module", "domains"]),
        ("page", ["screens", "screen", "pages", "page", "views", "view", "presentation"]),
        (
            "app",
            ["app", "router", "routers", "routes", "routing", "navigation", "navigator", "di", "injection", "locator"]
        ),
    ];

    private static (string Name, string[] Words)[] Roles(string language) =>
        language switch
        {
            "dotnet" => DotnetRoles,
            "go" => GoRoles,
            "typescript" => TypeScriptRoles,
            "dart" => DartRoles,
            _ => [],
        };

    private static int Rank(string language, string? role) =>
        (language, role) switch
        {
            // a Flutter app's router knows every screen and every screen navigates by it; its shell holds the theme
            ("dart", "app") => -1,
            // pages show features and features open pages
            ("dart", "page") => Rank(language, "feature"),
            _ => Array.FindIndex(Roles(language), item => item.Name == role),
        };

    private static string? RoleOf(string language, BuildUnit unit)
    {
        if (unit.Kind is "test")
        {
            return "test";
        }

        var words = language switch
        {
            "dotnet" => unit.Name.Split('.'),
            "go" => unit.Path.Split('/'),
            "typescript" => unit.Name.Split(['/', '@', '-', '.'], StringSplitOptions.RemoveEmptyEntries),
            "dart" => DartWords(unit.Name),
            _ => [],
        };
        foreach (var word in words.Reverse())
        {
            var role = Roles(language)
                .FirstOrDefault(role => role.Words.Contains(word, StringComparer.OrdinalIgnoreCase));
            if (role.Name is not null)
            {
                return role.Name;
            }
        }
        return null;
    }

    /// <summary>
    /// A Dart unit's words, the telling one last: each folder's words, then the folder's whole name (view_models).
    /// A folder below a container is a feature, whatever it is called (sections/settings, features/core).
    /// </summary>
    private static string[] DartWords(string name)
    {
        var parts = name.Split('/');
        var features = Array.Find(DartRoles, role => role.Name is "feature").Words;
        return parts.SkipLast(1).FirstOrDefault(features.Contains) is { } container
            ? [container]
            : parts.SelectMany(part => part.Split('_').Append(part)).ToArray();
    }
}
