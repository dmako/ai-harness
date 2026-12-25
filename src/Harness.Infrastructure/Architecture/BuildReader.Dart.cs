using System.Globalization;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Workspaces;

namespace Harness.Infrastructure.Architecture;

public sealed partial class BuildReader
{
    /// <summary>Folders below lib whose own folders are units: sections/home.</summary>
    private static readonly HashSet<string> DartContainers = new(
        ["sections", "section", "features", "feature", "modules", "domains"],
        StringComparer.Ordinal
    );
    private static readonly HashSet<string> DartTestDirectories = new(
        ["test", "integration_test", "test_driver"],
        StringComparer.Ordinal
    );

    /// <summary>A folder or package named for tests: testing, app_test, shared_test_utils.</summary>
    [GeneratedRegex(
        "(?:^|_)(?:tests?|testing|test_(?:driver|utils?|helpers?|support|kit|fixtures?))$",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex DartTestName { get; }

    /// <summary>A Dart package: its pubspec.yaml, its folder ("" for the root) and whether it is an app.</summary>
    private sealed record DartPackage(string Path, string Folder, Pubspec Pubspec, bool App)
    {
        internal string At(string relative) => Folder.Length is 0 ? relative : Folder + "/" + relative;

        internal string Relative(string file) => Folder.Length is 0 ? file : file[(Folder.Length + 1)..];
    }

    private sealed record DartUnit(BuildUnit Build, DartPackage Package)
    {
        internal HashSet<string> Pub { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// The packages read (one of them by its folders, when <see cref="Main"/> is set), their code files with the
    /// package each is in, and the units found.
    /// </summary>
    private sealed record DartGraph(
        DartPackage? Main,
        IReadOnlyList<DartPackage> Packages,
        Dictionary<string, DartPackage> Files
    )
    {
        internal Dictionary<string, DartPackage> ByName { get; } =
            Packages
                .GroupBy(package => package.Pubspec.Name, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);

        internal Dictionary<string, DartUnit> Units { get; } = new(StringComparer.Ordinal);

        /// <summary>The unit of each code file that is in one.</summary>
        internal Dictionary<string, DartUnit> UnitOf { get; } = new(StringComparer.Ordinal);

        internal DartUnit Unit(string path, DartPackage package, Func<BuildUnit> create)
        {
            if (!Units.TryGetValue(path, out var unit))
            {
                unit = new(create(), package);
                Units.Add(path, unit);
            }
            return unit;
        }

        internal IEnumerable<DartUnit> UnitsOf(DartPackage package) =>
            Units.Values.Where(unit => unit.Package == package);

        /// <summary>
        /// The unit standing for a whole package: its own, or the main package's lib (else its first unit).
        /// </summary>
        internal DartUnit? Whole(DartPackage package) =>
            Units.GetValueOrDefault(package.Path)
            ?? Units.GetValueOrDefault(package.At("lib"))
            ?? UnitsOf(package).FirstOrDefault(unit => unit.Build.Kind is not "test");
    }

    /// <summary>
    /// The units of a Dart repository, read without a Dart SDK. In a pub workspace (a pubspec.yaml with
    /// <c>workspace:</c>) they are its packages. Otherwise the package at the root, when it has code, or the only
    /// one is read by its folders below lib, with each further package as one unit beside them; several packages
    /// below a root without code (as melos has them) are the units.
    /// </summary>
    public ProjectBuild Dart()
    {
        var graph = DartGraphOf(DartPackages());
        Dictionary<string, IReadOnlyList<DartDirective>> directives = new(StringComparer.Ordinal);
        foreach (var file in graph.Files.Keys.Where(file => !DartGenerated(file)))
        {
            directives.Add(file, DartDirective.Read(repository.Read(file)));
        }

        AddDartUnits(graph, DartLibraries(graph, directives));
        foreach (var (file, found) in directives)
        {
            if (
                graph.UnitOf.TryGetValue(file, out var unit)
                && (unit.Build.Kind is "test" || !DartTest(graph.Files[file].Relative(file)))
            )
            {
                ReadDartImports(graph, unit, file, found);
            }
        }
        foreach (var package in graph.Packages)
        {
            ReadPubDependencies(graph, package);
        }
        foreach (var unit in graph.Units.Values)
        {
            FinishDartUnit(unit);
        }
        return new(
            "dart",
            graph.Main is null ? "package" : "folder",
            [],
            graph
                .Units.Values.Select(unit => unit.Build)
                .OrderBy(unit => unit.Path, WorkspaceNameComparer.Instance)
                .ToArray()
        );
    }

    private List<DartPackage> DartPackages()
    {
        List<DartPackage> packages = [];
        foreach (
            var file in repository.Files.Where(file => Path.GetFileName(file) is "pubspec.yaml" && !DartSkipped(file))
        )
        {
            var pubspec = ecosystem.Pubspec(file);
            if (pubspec.Name.Length > 0)
            {
                var folder = Directory(file);
                packages.Add(new(file, folder is "." ? "" : folder, pubspec, ecosystem.DartApp(file)));
            }
        }
        return packages;
    }

    /// <summary>Which packages are read, and whether one of them is read by its folders.</summary>
    private DartGraph DartGraphOf(List<DartPackage> packages)
    {
        var byFolder = packages.ToDictionary(package => package.Folder, StringComparer.Ordinal);
        Dictionary<string, DartPackage> files = new(StringComparer.Ordinal);
        foreach (var file in repository.Files.Where(file => Path.GetExtension(file) is ".dart" && !DartSkipped(file)))
        {
            // the nearest pubspec.yaml above it
            var folder = Directory(file);
            while (folder is not "." && !byFolder.ContainsKey(folder))
            {
                folder = Directory(folder);
            }

            if (byFolder.TryGetValue(folder is "." ? "" : folder, out var package))
            {
                files.Add(file, package);
            }
        }

        var withCode = files
            .Where(pair => pair.Value.Relative(pair.Key).Split('/')[0] is "lib" or "bin")
            .Select(pair => pair.Value)
            .ToHashSet();
        var root = packages.Find(package => package.Folder.Length is 0);
        DartPackage? main = null;
        var chosen = packages;
        if (
            packages
                .Where(package => package.Pubspec.Workspace.Count > 0)
                .OrderBy(package => package.Folder.Length)
                .FirstOrDefault() is
            { } workspace
        )
        {
            chosen = PubWorkspace(workspace, packages);
        }
        else if (packages.Count is 1)
        {
            main = packages[0];
        }
        else if (root is not null && withCode.Contains(root))
        {
            main = root;
        }

        // a root that only holds the others together is no unit
        chosen = chosen
            .Where(package => package == main || package.Folder.Length > 0 || withCode.Contains(package))
            .ToList();
        var kept = chosen.ToHashSet();
        return new(
            main,
            chosen,
            files
                .Where(pair => kept.Contains(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
        );
    }

    /// <summary>
    /// The workspace's root and the packages its paths and globs list, and theirs where a member has a workspace
    /// of its own.
    /// </summary>
    private static List<DartPackage> PubWorkspace(DartPackage root, List<DartPackage> packages)
    {
        List<DartPackage> members = [root];
        for (var index = 0; index < members.Count; index++)
        {
            var parent = members[index];
            members.AddRange(
                packages
                    .Where(package =>
                        !members.Contains(package)
                        && (
                            parent.Folder.Length is 0
                            || package.Folder.StartsWith(parent.Folder + "/", StringComparison.Ordinal)
                        )
                        && parent.Pubspec.Workspace.Any(glob => Glob(glob, parent.Relative(package.Folder)))
                    )
                    .ToArray()
            );
        }
        return members;
    }

    /// <summary>
    /// The library each part file belongs to, as the library's <c>part</c> or the part's own <c>part of</c> says.
    /// </summary>
    private static Dictionary<string, string> DartLibraries(
        DartGraph graph,
        Dictionary<string, IReadOnlyList<DartDirective>> directives
    )
    {
        Dictionary<string, string> libraries = new(StringComparer.Ordinal);
        foreach (var kind in new[] { DartDirectiveKind.Part, DartDirectiveKind.PartOf })
        {
            foreach (var (file, found) in directives)
            {
                foreach (var uri in found.Where(directive => directive.Kind == kind).SelectMany(item => item.Uris))
                {
                    var target = DartTarget(graph, graph.Files[file], file, uri).File;
                    if (target != file && graph.Files.ContainsKey(target))
                    {
                        _ =
                            kind is DartDirectiveKind.Part
                                ? libraries.TryAdd(target, file)
                                : libraries.TryAdd(file, target);
                    }
                }
            }
        }
        return libraries;
    }

    /// <summary>Puts every code file in its unit, a part file in its library's.</summary>
    private void AddDartUnits(DartGraph graph, Dictionary<string, string> libraries)
    {
        // a package is a unit without code as well: shared lint rules are only a yaml file
        foreach (var package in graph.Packages.Where(package => package != graph.Main))
        {
            graph.Unit(package.Path, package, () => DartPackageUnit(graph, package));
        }

        foreach (var file in graph.Files.Keys)
        {
            var library = file;
            HashSet<string> seen = new([file], StringComparer.Ordinal);
            while (libraries.TryGetValue(library, out var next) && seen.Add(next))
            {
                library = next;
            }

            var package = graph.Files[library];
            var unit =
                package == graph.Main
                    ? DartFolderUnit(graph, package, library)
                    : graph.Units.GetValueOrDefault(package.Path);
            if (unit is not null)
            {
                graph.UnitOf.Add(file, unit);
            }
        }
    }

    private static BuildUnit DartPackageUnit(DartGraph graph, DartPackage package)
    {
        var folder = Path.GetFileName(package.Folder);
        var kind = "library";
        if (DartTestDirectories.Contains(folder))
        {
            kind = "test";
        }
        else if (
            package.App
            || graph.Files.Any(pair =>
                pair.Value == package && package.Relative(pair.Key).StartsWith("bin/", StringComparison.Ordinal)
            )
        )
        {
            kind = "entry";
        }
        else if (DartTestName.IsMatch(package.Pubspec.Name))
        {
            kind = "test";
        }

        return new()
        {
            Name = package.Pubspec.Name,
            Path = package.Path,
            Kind = kind,
            Package = package.App ? null : package.Pubspec.Name,
            Version = package.App ? null : Empty(package.Pubspec.Version),
        };
    }

    /// <summary>
    /// The main package's unit holding the file: lib itself or a folder below it, a test folder, bin or tool;
    /// null for code elsewhere. A folder with a main() function is an entry, as nothing has to import it.
    /// </summary>
    private DartUnit? DartFolderUnit(DartGraph graph, DartPackage package, string file)
    {
        var parts = package.Relative(file).Split('/');
        var top = parts[0];
        if (parts.Length < 2 || top is not ("lib" or "bin" or "tool") && !DartTestDirectories.Contains(top))
        {
            return null;
        }

        var folder = top is "lib" ? DartLibFolder(parts[1..]) : "";
        var path = package.At(folder.Length is 0 ? top : top + "/" + folder);
        var name = folder.Length is 0 ? top : folder;
        // what lies below lib is the package's public API, except lib/src
        var published = top is "lib" && !package.App && folder.Split('/')[0] is not "src" ? package.Pubspec.Name : null;
        var unit = graph.Unit(
            path,
            package,
            () =>
                new()
                {
                    Name = name,
                    Path = path,
                    Kind = DartTestName.IsMatch(Path.GetFileName(name)) ? "test" : "library",
                    Package = published,
                    Version = published is null ? null : Empty(package.Pubspec.Version),
                }
        );
        if (
            unit.Build.Kind is "library"
            && (top is "bin" or "tool" || Directory(file) == path && ecosystem.DartMain(file))
        )
        {
            unit.Build.Kind = "entry";
        }

        return unit;
    }

    /// <summary>
    /// The folder below lib a file's unit is: its first one, or a feature's own (sections/home, and
    /// presentation/features/home one folder deeper); "" for a file directly in lib. The folders of src and app are
    /// taken apart in the same way: app holds both the router, which knows every feature, and the theme and
    /// texts every feature uses, so as one unit it would be in a circle with each of them.
    /// </summary>
    private static string DartLibFolder(string[] parts)
    {
        var folders = parts.Length - 1;
        var start = parts[0] is "src" or "app" && folders > 1 ? 1 : 0;
        for (var index = start; index <= start + 1 && index + 1 < folders; index++)
        {
            if (DartContainers.Contains(parts[index]))
            {
                return string.Join('/', parts[..(index + 2)]);
            }
        }
        return string.Join('/', parts[..Math.Min(folders, start + 1)]);
    }

    private static void ReadDartImports(
        DartGraph graph,
        DartUnit from,
        string file,
        IReadOnlyList<DartDirective> directives
    )
    {
        foreach (
            var directive in directives.Where(item => item.Kind is DartDirectiveKind.Import or DartDirectiveKind.Export)
        )
        {
            var at = file + ":" + directive.Line.ToString(CultureInfo.InvariantCulture);
            foreach (var uri in directive.Uris)
            {
                var (target, name) = DartTarget(graph, graph.Files[file], file, uri);
                // a package that is here but not the file, which is generated and not committed: the package's unit
                var to =
                    graph.UnitOf.GetValueOrDefault(target)
                    ?? (
                        graph.ByName.TryGetValue(name, out var package) && package != graph.Main
                            ? graph.Units.GetValueOrDefault(package.Path)
                            : null
                    );
                if (to is null)
                {
                    if (name.Length > 0 && !graph.ByName.ContainsKey(name) && name != from.Package.Pubspec.Name)
                    {
                        from.Pub.Add(name);
                    }
                }
                else if (to != from)
                {
                    Reference(from.Build, to.Build.Path, at);
                }
            }
        }
    }

    /// <summary>
    /// The repository path an URI names ("" when it is outside) and, for a <c>package:</c> URI, its package.
    /// </summary>
    private static (string File, string Package) DartTarget(DartGraph graph, DartPackage from, string file, string uri)
    {
        if (!uri.StartsWith("package:", StringComparison.Ordinal))
        {
            // dart: names the SDK's libraries
            return (uri.Contains(':', StringComparison.Ordinal) ? "" : DartPath(Directory(file), uri), "");
        }

        var slash = uri.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? uri[8..] : uri[8..slash];
        var package = name == from.Pubspec.Name ? from : graph.ByName.GetValueOrDefault(name);
        return (slash < 0 || package is null ? "" : DartPath(package.At("lib"), uri[(slash + 1)..]), name);
    }

    private static string DartPath(string folder, string uri)
    {
        List<string> parts = [];
        foreach (var part in folder.Split('/').Concat(uri.Split('/')).Where(part => part is not ("" or ".")))
        {
            if (part is not "..")
            {
                parts.Add(part);
            }
            else if (parts.Count is 0)
            {
                return "";
            }
            else
            {
                parts.RemoveAt(parts.Count - 1);
            }
        }
        return string.Join('/', parts);
    }

    /// <summary>
    /// What the pubspec declares and no import showed. A dependency on another package here is a reference; a dev
    /// dependency counts as a build-order one, as only tests and tools use it: packages may depend on each other
    /// in a circle that way. Other packages are listed at the package's unit, the SDK's own ones left out.
    /// </summary>
    private static void ReadPubDependencies(DartGraph graph, DartPackage package)
    {
        if (graph.Whole(package) is not { } holder)
        {
            return;
        }

        foreach (var dependency in package.Pubspec.Dependencies)
        {
            if (!graph.ByName.TryGetValue(dependency.Name, out var other))
            {
                if (
                    dependency.Source is not "sdk"
                    && (package != graph.Main || !dependency.Dev)
                    && !graph.UnitsOf(package).Any(unit => unit.Pub.Contains(dependency.Name))
                )
                {
                    holder.Pub.Add(dependency.Name);
                }
                continue;
            }

            if (
                other == package
                || graph.Whole(other) is not { } target
                || graph
                    .UnitsOf(package)
                    .Any(unit => unit.Build.References.Contains(target.Build.Path, StringComparer.Ordinal))
            )
            {
                continue;
            }

            var at = package.Path + ":" + dependency.Line.ToString(CultureInfo.InvariantCulture);
            if (!dependency.Dev)
            {
                Reference(holder.Build, target.Build.Path, at);
            }
            else if (holder.Build.BuildOrder?.Contains(target.Build.Path, StringComparer.Ordinal) is not true)
            {
                (holder.Build.BuildOrder ??= []).Add(target.Build.Path);
                (holder.Build.ReferenceLocations ??= new(StringComparer.Ordinal))[target.Build.Path] = at;
            }
        }
    }

    private static void FinishDartUnit(DartUnit unit)
    {
        var declared = unit
            .Package.Pubspec.Dependencies.GroupBy(dependency => dependency.Name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        unit.Build.Packages.AddRange(
            unit.Pub.Where(name => declared.GetValueOrDefault(name)?.Source is not "sdk")
                .Order(WorkspaceNameComparer.Instance)
                .Select(name => new BuildPackage(name, Empty(declared.GetValueOrDefault(name)?.Version ?? "")))
        );
        unit.Build.References.Sort(WorkspaceNameComparer.Instance);
    }

    /// <summary>A build_runner output, whose imports are its generator's. By name alone: bin holds source in Dart.</summary>
    internal static bool DartGenerated(string file) => ChangeCoupling.Generated(Path.GetFileName(file));

    /// <summary>
    /// Hidden and build folders, and example apps, which show a package's use and are not the repository's own.
    /// </summary>
    internal static bool DartSkipped(string file) =>
        file.Split('/')
            .SkipLast(1)
            .TakeWhile(part => part is not "lib")
            .Any(part =>
                part.StartsWith('.', StringComparison.Ordinal)
                || part is "build" or "ephemeral" or "node_modules" or "example" or "examples"
            );

    /// <summary>In a test folder of a package anywhere in the repository; test_driver holds a test's app.</summary>
    internal static bool DartTestFolder(string file) =>
        file.Split('/').SkipLast(1).TakeWhile(part => part is not "lib").Any(DartTestDirectories.Contains);

    private static bool DartTest(string file) =>
        DartTestDirectories.Contains(file.Split('/')[0]) || file.EndsWith("_test.dart", StringComparison.Ordinal);
}
