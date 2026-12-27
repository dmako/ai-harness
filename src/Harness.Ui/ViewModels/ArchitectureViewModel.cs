using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>A workspace package this project uses: the versions it uses and the one its member declares.</summary>
public sealed record UseRow(StackUse Use)
{
    private bool Behind => Use.Declared is { } d && Use.Versions.Any(v => Versions.Compare(v, d) < 0);
    private bool Ahead => Use.Declared is { } d && Use.Versions.Any(v => Versions.Compare(v, d) > 0);
    public string Used => Use.Versions.Count > 0 ? string.Join(", ", Use.Versions) : "—";
    public string Declared => Use.Declared ?? "—";

    public string? Flag
    {
        get
        {
            if (Behind)
            {
                return "behind";
            }
            return Ahead ? "used is newer: is this declaration stale?" : null;
        }
    }

    public bool HasFlag => Flag is not null;
    public string Href => Route.ProjectHref(Use.MemberId, "architecture");
}

/// <summary>Versions compared part by part (app.js cmpVer): "1.4.0-alpha.29" comes before "1.4.0-alpha.42".</summary>
public static class Versions
{
    public static int Compare(string a, string b)
    {
        var pa = a.Split('.', '-', '+');
        var pb = b.Split('.', '-', '+');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            var x = i < pa.Length ? pa[i] : "";
            var y = i < pb.Length ? pb[i] : "";
            var c =
                int.TryParse(x, CultureInfo.InvariantCulture, out var nx)
                && int.TryParse(y, CultureInfo.InvariantCulture, out var ny)
                    ? nx.CompareTo(ny)
                    : string.CompareOrdinal(x, y);
            if (c != 0)
            {
                return c;
            }
        }
        return 0;
    }
}

/// <summary>A package in the side panel, with its marks: a newer stable version, known vulnerabilities.</summary>
public sealed record PackageRow(string Name, string? Version, string? Newer, string? Vulnerable, bool Severe)
{
    public bool HasNewer => Newer is not null;
    public bool HasVulnerable => Vulnerable is not null;
    public string Line => Version is { Length: > 0 } v ? $"{Name} {v}" : Name;
    public string NewerLabel => $"{Name}: {Newer}";
    public string VulnerableLabel => $"{Name}: {Vulnerable}";
}

/// <summary>A related unit in the side panel: its short name, and its path to select it by.</summary>
public sealed record RelatedRow(string Path, string Name);

/// <summary>A workspace member using the selected unit's package, and its projects that do.</summary>
public sealed record UserRow(string Member, string Projects);

/// <summary>
/// A project's Architecture (app.js "architecture"): Structure, Layers, Packages, Complexity, Change coupling or Side
/// effects by the address. Structure, Layers and Packages share what they read; Complexity loads on its own; Change
/// coupling (which may start providers), Side effects and the deployment only once they are shown. Side effects are
/// listed only for a project with C# code, the deployment (titled by what is deployed: Helm Chart or Deployment) for one with a
/// chart, applications or manifests.
/// </summary>
public sealed partial class ArchitectureViewModel : ObservableObject, IDisposable
{
    private readonly UiServices _services;
    private readonly string _id;
    private bool _couplingStarted;
    private bool _sideEffectsStarted;
    private bool _deploymentStarted;
    private Route _route;

    public ArchitectureViewModel(UiServices services, string projectId, Route route)
    {
        _services = services;
        _id = projectId;
        _route = route;
        Structure = new StructureSection(services, projectId);
        Complexity = new ComplexitySection(services, projectId);
        Coupling = new CouplingSection(services, projectId);
        SideEffects = new SideEffectsSection(services, projectId);
        Deployment = new DeploymentSection(services, projectId);
        Deployment.Hold(); // until it is shown
        Structure.PropertyChanged += StructureChanged;
        Show(route);
    }

    public StructureSection Structure { get; }
    public ComplexitySection Complexity { get; }
    public CouplingSection Coupling { get; }
    public SideEffectsSection SideEffects { get; }
    public DeploymentSection Deployment { get; }
    public ObservableCollection<TabItem> Sections { get; } = [];

    /// <summary>structure, layers, packages, complexity, coupling, side-effects or deployment.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowsStructure),
        nameof(ShowsStructureRead),
        nameof(ShowsLayers),
        nameof(ShowsPackages),
        nameof(ShowsComplexity),
        nameof(ShowsCoupling),
        nameof(ShowsSideEffects),
        nameof(ShowsDeployment)
    )]
    public partial string Section { get; private set; } = "structure";

    public bool ShowsStructure => Section is "structure";

    /// <summary>Structure, Layers or Packages: the sections drawn from the structure read.</summary>
    public bool ShowsStructureRead => Section is "structure" or "layers" or "packages";

    public bool ShowsLayers => Section is "layers";
    public bool ShowsPackages => Section is "packages";
    public bool ShowsComplexity => Section is "complexity";
    public bool ShowsCoupling => Section is "coupling";
    public bool ShowsSideEffects => Section is "side-effects";
    public bool ShowsDeployment => Section is "deployment";

    public void Start()
    {
        Structure.Follow(_services.Live);
        Complexity.Follow(_services.Live);
        _ = Structure.LoadAsync();
        _ = Complexity.LoadAsync();
        StartCoupling();
        StartSideEffects();
    }

    public void Show(Route route)
    {
        _route = route;
        Arrange();
        if (ShowsDeployment)
        {
            Deployment.Show(route);
        }
    }

    /// <summary>
    /// The structure read says whether there is C# code (null: it does not say); false until it or its failure is
    /// here.
    /// </summary>
    private bool CsharpAnswered => Structure.HasCsharp is not null || Structure.HasContent || Structure.HasError;

    /// <summary>What is deployed is all there is: no code, so the sections about code have nothing to show.</summary>
    private bool OnlyDeploys => Structure is { Deployment.Length: > 0, HasCode: false };

    /// <summary>
    /// Which sections are listed, and which is shown for the address. Side effects are about C# code (TASK-0302) and
    /// the deployment about what is deployed (TASK-0306): without any, not listed, and an address of theirs leads to the first
    /// section. Until that is known they are listed only when addressed, so their tab does not come and go; where it
    /// cannot be known (a failed read, an older server) Side effects are listed. A repository that only deploys has its
    /// deployment first and Structure for its smells.
    /// </summary>
    private void Arrange()
    {
        var asked = Asked(_route.Item);
        if (asked.Length > 0 && !Exists(asked))
        {
            asked = "";
            // after this turn: the shell may be in the middle of showing the address
            Dispatcher.UIThread.Post(LeaveMissingSection);
        }
        var first = OnlyDeploys ? "deployment" : "structure";
        Section = asked.Length > 0 ? asked : first;
        var sideEffects = Structure.HasCsharp ?? (ShowsSideEffects || CsharpAnswered);
        var deploys = Structure.Deployment is { } what ? what.Length > 0 : ShowsDeployment;
        (string Key, string Label)[] all =
        [
            ("structure", "Structure"),
            ("layers", "Layers"),
            ("packages", "Packages"),
            ("complexity", "Complexity"),
            ("coupling", "Change coupling"),
            ("side-effects", "Side effects"),
            ("deployment", TitleOf(Structure.Deployment)),
        ];
        var sections = OnlyDeploys
            ? [all[^1], all[0]]
            : all.Where(s => (sideEffects || s.Key is not "side-effects") && (deploys || s.Key is not "deployment"));
        Lists.Sync(
            Sections,
            sections.Select(s => new TabItem(
                s.Key,
                s.Label,
                // the plain address opens the first section, which is not Structure where only something is deployed
                Route.ProjectHref(_id, "architecture", s.Key is "structure" && !OnlyDeploys ? null : s.Key),
                0,
                s.Key == Section
            ))
        );
        StartCoupling();
        StartSideEffects();
        StartDeployment();
    }

    private static string Asked(string item) =>
        item is "structure" or "layers" or "packages" or "complexity" or "coupling" or "side-effects" or "deployment"
            ? item
            : "";

    /// <summary>The section can be shown, or it is not known yet that it cannot.</summary>
    private bool Exists(string section) =>
        section switch
        {
            "structure" => true,
            "deployment" => Structure.Deployment is not "",
            "side-effects" => Structure.HasCsharp is not false,
            _ => !OnlyDeploys,
        };

    /// <summary>
    /// What the deployment's section is called, by what the server says is deployed; a chart, or only
    /// applications and manifests. A chart is what an address leads to before it has said so.
    /// </summary>
    private static string TitleOf(string? deployment) => deployment is null or "helm" ? "Helm Chart" : "Deployment";

    /// <summary>
    /// The address follows what is shown, so that applying it again (a reload of the shell's lists) does not bring a
    /// missing section up once there is something for it, while its tab still leads there.
    /// </summary>
    private void LeaveMissingSection()
    {
        var navigation = _services.Host.Navigation;
        if (
            navigation.Current is { Page: "project", View: "architecture" } route
            && route.Id == _id
            && Asked(route.Item) is { Length: > 0 } section
            && !Exists(section)
        )
        {
            navigation.Replace(Route.ProjectHref(_id, "architecture"));
        }
    }

    private void StructureChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (
            e.PropertyName
            is nameof(StructureSection.HasCsharp)
                or nameof(StructureSection.Deployment)
                or nameof(StructureSection.HasContent)
                or nameof(StructureSection.Error)
        )
        {
            Arrange();
        }
    }

    public void Dispose()
    {
        Structure.PropertyChanged -= StructureChanged; // a late answer starts nothing
        Structure.Dispose();
        Complexity.Dispose();
        Coupling.Dispose();
        SideEffects.Dispose();
        Deployment.Dispose();
    }

    /// <summary>Change coupling reads the history and may start providers: only once it is shown.</summary>
    private void StartCoupling()
    {
        if (!ShowsCoupling || _couplingStarted || Structure.ProjectId is null)
        {
            return;
        }
        _couplingStarted = true;
        Coupling.Follow(_services.Live);
        _ = Coupling.LoadAsync();
    }

    /// <summary>
    /// Side effects: only once it is shown and there may be C# code, then it follows live updates until there is none.
    /// </summary>
    private void StartSideEffects()
    {
        if (Structure.HasCsharp is false && _sideEffectsStarted)
        {
            _sideEffectsStarted = false;
            SideEffects.Dispose();
        }
        if (!ShowsSideEffects || _sideEffectsStarted || Structure.ProjectId is null)
        {
            return;
        }
        if (!CsharpAnswered)
        {
            SideEffects.Expect();
            return;
        }
        _sideEffectsStarted = true;
        SideEffects.Follow(_services.Live);
        _ = SideEffects.LoadAsync();
    }

    private bool _deploymentShown;

    /// <summary>
    /// The deployment: rendering a chart takes a while, so only once it is shown and the server has said that there is
    /// one; left for another section, it ends its requests and waits.
    /// </summary>
    private void StartDeployment()
    {
        if (Structure.Deployment is "" && _deploymentStarted)
        {
            _deploymentStarted = false;
            Deployment.Dispose();
        }
        if (_deploymentShown != ShowsDeployment)
        {
            _deploymentShown = ShowsDeployment;
            if (_deploymentShown)
            {
                Deployment.Release();
            }
            else
            {
                Deployment.Hold();
            }
        }
        if (!ShowsDeployment || _deploymentStarted || Structure.ProjectId is null)
        {
            return;
        }
        if (Structure.Deployment is null && !Structure.HasContent && !Structure.HasError)
        {
            Deployment.Expect();
            return;
        }
        _deploymentStarted = true;
        Deployment.Follow(_services.Live);
        _ = Deployment.LoadAsync();
    }
}

/// <summary>
/// Structure, Layers and Packages (app.js viewArchitecture): what the project is built on, its units in layers and its
/// findings with their triage; the layer graph with selection and the selected unit beside it; the direct packages in
/// one table with their update task. The packages' marks (NuGet, npm, pub) come after the rest is drawn.
/// </summary>
public sealed partial class StructureSection : SectionViewModel
{
    private readonly UiServices _services;
    private StructureAnswer? _structure;
    private PackageMarks? _marks;

    /// <summary>Counts what may change the marks, so an answer that something newer overtook is dropped.</summary>
    private int _marksAsked;

    /// <summary>The page was reloaded while a check ran: its marks are read once the check has ended.</summary>
    private bool _marksDue;
    private int _common;

    public StructureSection(UiServices services, string projectId)
        : base("", projectId, ["sync", "findings", "knowledge"])
    {
        _services = services;
        Board = new FindingsBoard(
            services,
            (action, body, token) => services.Api.FindingAsync(projectId, action, body, token),
            new KnowledgeActions(services, projectId, [])
        )
        {
            Section = this,
        };
        Dependencies = new PackagesTable(services, projectId, this, CheckPackagesAsync);
    }

    /// <summary>The findings and their triage.</summary>
    public FindingsBoard Board { get; }

    /// <summary>Architecture › Packages: the direct packages once each, with their marks and update task.</summary>
    public PackagesTable Dependencies { get; }

    public ObservableCollection<StackPart> Parts { get; } = [];
    public ObservableCollection<UseRow> Uses { get; } = [];
    public ObservableCollection<RelatedRow> References { get; } = [];
    public ObservableCollection<RelatedRow> ReferencedBy { get; } = [];
    public ObservableCollection<RelatedRow> BuildsBefore { get; } = [];
    public ObservableCollection<UserRow> Users { get; } = [];
    public ObservableCollection<PackageRow> Packages { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBuiltOn))]
    [NotifyPropertyChangedFor(nameof(ShowSmells))]
    [NotifyPropertyChangedFor(nameof(ShowUnknown))]
    public partial bool Known { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LanguageMark))]
    public partial string? Language { get; private set; }

    /// <summary>Whether there is C# code whose side effects are measured; null while the server has not said.</summary>
    [ObservableProperty]
    public partial bool? HasCsharp { get; private set; }

    /// <summary>What the repository deploys ("helm": it has a chart), empty for nothing; null while not said.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSmells))]
    [NotifyPropertyChangedFor(nameof(ShowUnknown))]
    public partial string? Deployment { get; private set; }

    /// <summary>Whether there is code beside what is deployed; null while the server has not said.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUnknown))]
    public partial bool? HasCode { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial string Detail { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<GraphRow> Rows { get; private set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<GraphEdge> Edges { get; private set; } = [];

    [ObservableProperty]
    public partial bool Big { get; private set; }

    [ObservableProperty]
    public partial bool Matrix { get; set; }

    [ObservableProperty]
    public partial string LayersHint { get; private set; } = "";

    /// <summary>The selected unit's path in the layer graph.</summary>
    [ObservableProperty]
    public partial string? Selected { get; set; }

    [ObservableProperty]
    public partial ArchProject? Unit { get; private set; }

    [ObservableProperty]
    public partial string SideHint { get; private set; } = "";

    [ObservableProperty]
    public partial string? PackageNotes { get; private set; }

    public bool HasUnit => Unit is not null;
    public bool HasStack => Parts.Count > 0 || Language is not null;
    public bool ShowBuiltOn => Known || HasStack;

    /// <summary>What a repository deploys has smells too, with or without code whose structure is read.</summary>
    public bool ShowSmells => Known || Deployment is { Length: > 0 };

    /// <summary>Whether to say that there is no structure: not where nothing but a chart was to be expected.</summary>
    public bool ShowUnknown => !Known && (!ShowSmells || HasCode is true);
    public string LanguageMark => ProjectStack.LanguageMark(Language);
    public bool HasUses => Uses.Count > 0;
    public bool HasBuildsBefore => BuildsBefore.Count > 0;
    public string UnitLine { get; private set; } = "";
    public string? Publishes => Unit?.Package is { Length: > 0 } p ? "publishes " + p : null;
    public bool HasPublishes => Publishes is not null;
    public bool InNoSolution => Unit is { Solutions.Count: 0 } && _structure?.Architecture?.Language is "dotnet";
    public string RefWord => Imports ? "Imports" : "References";
    public string RefByWord => Imports ? "Imported by" : "Referenced by";
    public string PackagesHead => $"{PackageNoun} ({Unit?.Packages.Count ?? 0})";
    public string UsersNote => _structure?.Workspaces > 0 ? "by no other member" : "not in a workspace";
    public bool HasUsers => Users.Count > 0;
    public bool ShowsUsers => Unit?.Package is { Length: > 0 };

    /// <summary>What a dashed line stands for: a project only built first, or a Dart package's dev dependency.</summary>
    public string BuildsBeforeHead => IsDart ? "Dev dependencies" : "Builds first";
    public string DashedWord => IsDart ? "only needs for development" : "builds first";
    public string MatrixHint =>
        $"Rows reference numbered columns. Select a name or column for details; hollow marks {(IsDart ? "are dev dependencies" : "build first")}, red marks reach up a layer or form a cycle.";

    private bool IsDart => _structure?.Architecture?.Language is "dart";
    private bool Imports => _structure?.Architecture?.Language is "typescript" or "go" or "dart";

    private string PackageNoun =>
        _structure?.Architecture?.Language switch
        {
            "go" => "Modules",
            "typescript" => "npm packages",
            "dart" => "pub packages",
            _ => "Packages",
        };

    partial void OnSelectedChanged(string? value) => DrawSide();

    [RelayCommand]
    private void ShowMap() => Matrix = false;

    [RelayCommand]
    private void ShowMatrix() => Matrix = true;

    partial void OnMatrixChanged(bool value) => DrawSide();

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var structure = _services.Api.StructureAsync(ProjectId!, token);
        StackAnswer? stack;
        try
        {
            stack = await _services.Api.StackAsync(ProjectId!, token);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            stack = null;
        }
        _structure = await structure;
        Draw(stack);
        _ = MarksAsync();
    }

    [RelayCommand]
    private void Pick(RelatedRow row) => Selected = row.Path;

    private void Draw(StackAnswer? stack)
    {
        var s = _structure!;
        ShowBuiltWith(s, stack);
        if (!Known)
        {
            DrawWithoutStructure(s);
            return;
        }
        DrawStructure(s, s.Architecture!);
    }

    /// <summary>What the repository deploys, is written in and built on, and whether its structure is known.</summary>
    private void ShowBuiltWith(StructureAnswer s, StackAnswer? stack)
    {
        HasCode = s.HasCode; // before what is deployed: the two together decide the sections
        Deployment = s.Deployment;
        HasCsharp = s.HasCsharp;
        Language = stack?.Stack?.Language;
        var st = stack?.Stack;
        Lists.Sync(Parts, new[] { st?.Runtime }.OfType<StackPart>().Concat(st?.Frameworks ?? []));
        Lists.Sync(Uses, (stack?.Uses ?? []).Select(u => new UseRow(u)));
        Known = s.Known && s.Architecture is not null;
        OnPropertyChanged(nameof(HasStack));
        OnPropertyChanged(nameof(ShowBuiltOn));
        OnPropertyChanged(nameof(HasUses));
    }

    /// <summary>Only the problems of what is deployed, where no structure of code is read.</summary>
    private void DrawWithoutStructure(StructureAnswer s)
    {
        Board.Okay = NothingFoundNote(s);
        Board.Show(ShowSmells ? s.Findings ?? [] : [], s.Snapshot, ShowSmells && s.Findings is not null);
        Dependencies.Show(null, null, null, null);
    }

    private static string NothingFoundNote(StructureAnswer s) =>
        (s.Snapshot, s.Deployment) switch
        {
            (null, "kubernetes") => "The problems of applications and manifests are found by a sync.",
            (null, _) => "The problems of charts are found by a sync.",
            (_, "kubernetes") =>
                "✓ No problems found in the applications and manifests: they name nothing that is missing, and no value looks like a plain credential.",
            _ =>
                "✓ No problems found in the charts: what renders names nothing that is missing, and no value looks like a plain credential.",
        };

    private void DrawStructure(StructureAnswer s, RepositoryArchitecture a)
    {
        var noun = a.Noun;
        _common = CommonNameParts(a.Projects);
        Summary = SummaryOf(a.Projects, noun);
        Detail = DetailOf(a, noun, s);
        Board.Okay =
            $"✓ No structural smells: no circles, no lower layer references a higher one, no production code depends on tests, every {noun} is used.";
        Board.Show(s.Findings ?? a.Smells, s.Snapshot, s.Findings is not null);
        DrawGraph(a);
        DrawSide();
        Dependencies.Show(a, s.Inventory, s.PackageTasks, _marks);
    }

    /// <summary>How many leading parts of their names all units share, keeping one part of each.</summary>
    private static int CommonNameParts(IReadOnlyList<ArchProject> all)
    {
        var parts = all.Select(x => x.Name.Split('.')).ToArray();
        var common = 0;
        while (parts.Length > 0 && parts.All(q => q.Length > common + 1 && q[common] == parts[0][common]))
        {
            common++;
        }
        return common;
    }

    /// <summary>How many units in how many layers, and the test units beside them.</summary>
    private static string SummaryOf(IReadOnlyList<ArchProject> all, string noun)
    {
        var production = all.Where(x => x.Kind is not "test").ToArray();
        var layers = production.Select(x => x.Layer).Distinct().Count();
        var tests = all.Count - production.Length;
        return $"{production.Length} {(production.Length is 1 ? noun : noun + "s")} in {layers} layer{(layers is 1 ? "" : "s")}"
            + (tests > 0 ? $" · {tests} test {noun}s" : "");
    }

    /// <summary>What the units and their references stand for in this language.</summary>
    private static string DetailOf(RepositoryArchitecture a, string noun, StructureAnswer s) =>
        a.Language switch
        {
            "dotnet" => Solutions(a) + $" · C# tools load: {s.Input}",
            "go" =>
                "Go module: its packages; references are imports within the module (other modules are dependencies).",
            "dart" when noun is "folder" =>
                "Dart: the folders below lib, each section or feature a unit of its own; references are imports and exports (package: and relative), a part file counts as its library.",
            "dart" =>
                "Dart packages of this repository; references are their dependencies on each other and imports of them.",
            _ when noun is "folder" =>
                "TypeScript: the folders below the source root, each feature a unit of its own; references are imports (relative, tsconfig paths, Vite aliases).",
            _ =>
                "TypeScript monorepo: the workspace packages; references are their dependencies on each other and imports of them.",
        };

    private static string Solutions(RepositoryArchitecture a)
    {
        if (a.Solutions.Count is 0)
        {
            return "no solution";
        }
        var word = a.Solutions.Count is 1 ? "solution" : "solutions";
        return $"{word}: {string.Join(", ", a.Solutions.Select(x => x.Path))}";
    }

    private string Short(ArchProject x)
    {
        var name = string.Join('.', x.Name.Split('.').Skip(_common));
        return name.Length > 0 ? name : x.Name;
    }

    /// <summary>The layer map: tests on top, then the layers from the highest down, the less used first in a row.</summary>
    private void DrawGraph(RepositoryArchitecture a)
    {
        var all = a.Projects;
        var users = _structure!.PackageUsers;
        int MemberCount(ArchProject x) =>
            x.Package is { } p && users.TryGetValue(p, out var us) ? us.Select(u => u.MemberId).Distinct().Count() : 0;
        GraphNode Node(ArchProject x)
        {
            var n = MemberCount(x);
            var meta = x.Role ?? (x.Kind is "entry" ? "entry" : null);
            return new GraphNode(
                x.Path,
                Short(x),
                meta,
                n > 0 ? $"↗ {n}" : null,
                x.Name,
                x.Role ?? (x.Kind is "test" ? "test" : null)
            );
        }
        var rows = new List<GraphRow>();
        var tests = all.Where(x => x.Kind is "test").ToArray();
        if (tests.Length > 0)
        {
            rows.Add(new GraphRow("tests", [.. tests.Select(Node)]));
        }
        for (var l = a.Layers - 1; l >= 0; l--)
        {
            var layer = all.Where(x => x.Kind is not "test" && x.Layer == l)
                .OrderBy(x => x.ReferencedBy.Count)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (layer.Length > 0)
            {
                rows.Add(new GraphRow($"layer {l}", [.. layer.Select(Node)]));
            }
        }
        Rows = [.. rows.Select((row, index) => row with { Highlight = index % 2 is 0 })];
        Edges =
        [
            .. all.SelectMany(x =>
                x.References.Select(r => new GraphEdge(x.Path, r, false, x.Kind is "test"))
                    .Concat(x.BuildOrder.Select(r => new GraphEdge(x.Path, r, true, x.Kind is "test")))
            ),
        ];
        Big = all.Count > 24;
        if (!Big)
        {
            Matrix = false;
        }
        var noun = a.Noun;
        var verb = Imports ? "import" : "reference";
        LayersHint =
            $"{char.ToUpperInvariant(noun[0])}{noun[1..]}s by what they {verb}: layer 0 {verb}s no other {noun} here, each layer above {verb}s the ones below; {noun}s in a circle share a layer. Tests sit on top.";
    }

    /// <summary>The selected unit: what it references and what references it, its packages with their marks, who uses it.</summary>
    private void DrawSide()
    {
        var a = _structure?.Architecture;
        var all = a?.Projects ?? [];
        var byPath = all.ToDictionary(x => x.Path, StringComparer.Ordinal);
        Unit = Selected is { } path ? byPath.GetValueOrDefault(path) : null;
        SideHint = SideHintOf(a?.Noun ?? "project", all.Any(x => x.BuildOrder.Count > 0));
        SyncRelated(byPath);
        Lists.Sync(Users, UsersOf(Unit));
        ShowUnit();
        NotifySide();
    }

    /// <summary>The selected unit's packages with their notes, and its kind, role and layer in a line.</summary>
    private void ShowUnit()
    {
        Lists.Sync(Packages, (Unit?.Packages ?? []).Select(Package));
        if (Unit is { } u)
        {
            UnitLine = UnitLineOf(u);
        }
        PackageNotes =
            Unit is { Packages.Count: > 0 } && _marks is { } m && m.Problems.Count + m.Notes.Count > 0
                ? string.Join(
                    "; ",
                    m.Problems.Select(p => $"{p.Title}: {p.Reason} (Packages says how to fix it)").Concat(m.Notes)
                )
                : null;
    }

    /// <summary>How to use the side panel: select a row or column of the matrix, or a node of the graph.</summary>
    private string SideHintOf(string noun, bool buildOrder)
    {
        var verb = Imports ? "imports" : "references";
        if (Matrix)
        {
            return $"Select a row or column to see what the {noun} {verb}, what {verb} it, its packages and who uses it.";
        }
        var opening = Big ? $"Point at a {noun} to see its lines; select" : "Select";
        var dashed = IsDart ? "a package only its tests and tools use" : "a project it only builds first";
        var buildHint = buildOrder ? $"; a dashed one to {dashed}." : ".";
        return $"{opening} a {noun} to see what it {verb}, what {verb} it, its packages and who uses it. Lines point from a {noun} to the {noun}s it {verb}"
            + buildHint;
    }

    /// <summary>The units the selected one references, is referenced by and builds after.</summary>
    private void SyncRelated(Dictionary<string, ArchProject> byPath)
    {
        RelatedRow Related(string p) => new(p, byPath.TryGetValue(p, out var x) ? Short(x) : p);
        Lists.Sync(References, (Unit?.References ?? []).Select(Related));
        Lists.Sync(ReferencedBy, (Unit?.ReferencedBy ?? []).Select(Related));
        Lists.Sync(BuildsBefore, (Unit?.BuildOrder ?? []).Select(Related));
    }

    /// <summary>The workspace members that use the unit's package, with their projects.</summary>
    private IEnumerable<UserRow> UsersOf(ArchProject? unit)
    {
        if (unit?.Package is not { } package || !_structure!.PackageUsers.TryGetValue(package, out var users))
        {
            return [];
        }
        return users
            .GroupBy(u => u.Member)
            .Select(g => new UserRow(
                g.Key,
                string.Join(", ", g.Select(u => Path.GetFileNameWithoutExtension(u.Project.Split('/')[^1])))
            ));
    }

    private static string UnitLineOf(ArchProject u)
    {
        var role = u.Role is { Length: > 0 } r && r is not "test" ? $"{r} (from its name)" : null;
        return string.Join(" · ", new[] { u.Kind, role, $"layer {u.Layer}" }.Where(x => x is { Length: > 0 }));
    }

    private void NotifySide()
    {
        foreach (
            var name in new[]
            {
                nameof(HasUnit),
                nameof(UnitLine),
                nameof(Publishes),
                nameof(HasPublishes),
                nameof(InNoSolution),
                nameof(RefWord),
                nameof(RefByWord),
                nameof(PackagesHead),
                nameof(UsersNote),
                nameof(HasUsers),
                nameof(ShowsUsers),
                nameof(HasBuildsBefore),
                nameof(BuildsBeforeHead),
                nameof(DashedWord),
                nameof(MatrixHint),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>A package with its marks, once they have arrived (app.js pkgInfo, pkgMarks).</summary>
    private PackageRow Package(PackageReference p)
    {
        var mark = _marks is { } marks ? PackagesTable.MarkOf(marks, p) : null;
        var newer = mark?.Latest is { Length: > 0 } latest
            ? $"Newer stable version {latest} available (you use {p.Version})"
            : null;
        var vulns = mark?.Vulnerabilities ?? [];
        var vulnerable =
            vulns.Count > 0
                ? string.Join(
                    "\n",
                    vulns.Select(v =>
                        $"Known {v.Severity} vulnerability in {mark!.Version}: {v.Advisory} (affects {v.Versions})"
                        + (v.Fixed is { Length: > 0 } f ? $"; fixed in {f}" : "")
                    )
                )
                : null;
        return new PackageRow(p.Name, p.Version, newer, vulnerable, vulns.Any(v => v.Severity is "high" or "critical"));
    }

    /// <summary>
    /// The packages' marks (NuGet, npm and pub), asked once the view is drawn: the view never waits for the package sources.
    /// </summary>
    private async Task MarksAsync()
    {
        if (_structure?.Architecture is null)
        {
            return;
        }
        var wanted = PackagesTable.Wanted(_structure.Architecture, _structure.Inventory);
        if (wanted.Count is 0)
        {
            return;
        }
        if (Dependencies.Checking)
        {
            _marksDue = true; // the check's answer is newer; what it does not cover is read after it
            return;
        }
        var asked = ++_marksAsked;
        PackageMarks marks;
        try
        {
            marks = await _services.Api.PackageMarksAsync(ProjectId!, wanted, CancellationToken.None);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            // what the page already shows stays, and with it Check now
            marks = new PackageMarks
            {
                Packages = _marks?.Packages ?? new Dictionary<string, PackageMark>(),
                Problems = _marks?.Problems ?? [],
                Notes = ["the package sources could not be asked: " + exception.Message],
                CheckedAt = _marks?.CheckedAt,
                CanCheck = _marks?.CanCheck ?? false,
            };
        }
        if (asked == _marksAsked)
        {
            ShowMarks(marks);
        }
    }

    private void ShowMarks(PackageMarks marks)
    {
        _marks = marks;
        DrawSide();
        Dependencies.Show(_structure?.Architecture, _structure?.Inventory, _structure?.PackageTasks, _marks);
    }

    /// <summary>
    /// Check now: the package sources asked again for the packages shown. What fails leaves the marks and their time
    /// as they were; marks asked for before it are dropped when they arrive after it.
    /// </summary>
    private async Task CheckPackagesAsync()
    {
        Dependencies.Checking = true;
        try
        {
            var answer = await CheckAnswerAsync();
            _marksAsked++;
            // no source answered and nothing was cached: what the page has is still the best known
            var shown =
                answer is { CheckedAt: null, CanCheck: true } && _marks?.CheckedAt is not null ? _marks : answer;
            Dependencies.CheckEnded(answer, shown);
            ShowMarks(shown);
        }
        finally
        {
            Dependencies.Checking = false;
        }
        if (_marksDue)
        {
            _marksDue = false;
            await MarksAsync(); // from the cache the check filled
        }
    }

    private async Task<PackageMarks> CheckAnswerAsync()
    {
        var wanted = PackagesTable.Wanted(_structure?.Architecture, _structure?.Inventory);
        try
        {
            return await _services.Api.PackageMarksAsync(ProjectId!, wanted, CancellationToken.None, refresh: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            return new PackageMarks
            {
                Notes = _marks?.Notes ?? [],
                CanCheck = true,
                CheckError = "The packages could not be checked: " + exception.Message,
            };
        }
    }
}

/// <summary>
/// A function among the most complex: its complexity's level, name and place, and its complexity finding's task (as
/// Structure › Smells shows it) or the offer to make one.
/// </summary>
public sealed record ComplexRow(ComplexFunction Function, string Level)
{
    /// <summary>Equal when the function reads the same, its finding and mark too, so a reload keeps the row.</summary>
    public bool Equals(ComplexRow? other) =>
        other is not null
        && Level == other.Level
        && Lists.Same(Function, other.Function, UiJsonContext.Default.ComplexFunction);

    public override int GetHashCode() => HashCode.Combine(Function.Path, Function.Line, Level);

    public string Place => $"{Function.Path}:{Function.Line}";
    public bool IsProblem => Level is "problem";
    public bool IsWarn => Level is "warn";
    public bool IsNote => Level is "info";

    /// <summary>The function's finding as Smells lists it, for its triage (make a task, unlink); null below the thresholds.</summary>
    public FindingRow? Finding { get; } = Function.Finding is { } finding ? new FindingRow(finding, false) : null;

    /// <summary>The task the finding is linked to.</summary>
    public string? TaskId => Function.Finding?.Mark is { State: "task", TaskId: { Length: > 0 } id } ? id : null;

    public string? TaskProject => Function.Finding?.Mark?.TaskProject is { Length: > 0 } project ? project : null;
    public bool HasTask => TaskId is not null;
    public string TaskName => $"Open task {TaskId}";
    public bool CanTask => Finding?.CanTask ?? false;
    public string TaskLabel => Finding?.TaskLabel ?? "";
    public bool CanUnlink => HasTask && (Finding?.CanUnmark ?? false);
}

/// <summary>
/// A language's complexity (app.js complexityChart): the chart, the most complex functions by level, the table, and
/// the next five functions on request.
/// </summary>
public sealed partial class LanguageCx : ObservableObject
{
    /// <summary>The functions shown at first, and added by each Load more.</summary>
    public const int PageSize = 5;

    private static readonly (string Level, string Label)[] LevelLabels =
    [
        ("problem", "problems"),
        ("warn", "warnings"),
        ("info", "notes"),
        ("low", "below the thresholds"),
    ];

    private readonly Func<string, int, int, Task<LanguageComplexity?>>? _page;
    private IReadOnlyList<ComplexRow> _top = [];
    private readonly HashSet<string> _levels = ["problem", "warn", "info", "low"];
    private bool _taking;

    /// <param name="page">Asks a page of the language's functions (language, offset, limit); null offers no more.</param>
    public LanguageCx(
        LanguageComplexity l,
        int binWidth,
        Func<string, int, int, Task<LanguageComplexity?>>? page = null
    )
    {
        _page = page;
        Language = l;
        BinWidth = binWidth;
        Take(l);
    }

    /// <summary>
    /// A reload's figures for the language (as many functions as were loaded): the chips keep the levels hidden,
    /// unchanged rows stay.
    /// </summary>
    public void Update(LanguageComplexity l, int binWidth)
    {
        Language = l;
        BinWidth = binWidth;
        Take(l);
        foreach (
            var name in new[]
            {
                nameof(Language),
                nameof(BinWidth),
                nameof(Bars),
                nameof(HasChips),
                nameof(HasTop),
                nameof(Title),
                nameof(Line),
                nameof(Name),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }

    private void Take(LanguageComplexity l)
    {
        Bars = [.. l.Bins.Select(b => new ComplexityBar(b.From, b.To, b.Count))];
        More = l.More && _page is not null;
        Show([.. l.Top.Select(f => new ComplexRow(f, LevelOf(f.Complexity, l.Thresholds)))]);
    }

    /// <summary>The loaded functions, filtered by the chips: a chip per level present among them.</summary>
    private void Show(IReadOnlyList<ComplexRow> rows)
    {
        _top = rows;
        var top = _top;
        var present = LevelLabels.Where(x => top.Any(t => t.Level == x.Level)).ToArray();
        _taking = true;
        Lists.Sync(
            Chips,
            present.Length < 2 ? [] : present,
            x => x.Level,
            c => c.Key,
            x => new FilterChip(x.Level, Label(x), 0, Toggled) { On = _levels.Contains(x.Level) },
            (c, x) => c.Label = Label(x)
        );
        _taking = false;
        Lists.Sync(Top, Chips.Count > 0 ? _top.Where(t => _levels.Contains(t.Level)) : _top);
        OnPropertyChanged(nameof(HasChips));
        OnPropertyChanged(nameof(HasTop));

        string Label((string Level, string Label) x) => $"{top.Count(t => t.Level == x.Level)} {x.Label}";
    }

    public LanguageComplexity Language { get; private set; }
    public int BinWidth { get; private set; }
    public IReadOnlyList<ComplexityBar> Bars { get; private set; } = [];

    /// <summary>A chip per level present; a reload keeps them and which are off.</summary>
    public ObservableCollection<FilterChip> Chips { get; } = [];
    public bool HasChips => Chips.Count > 0;
    public ObservableCollection<ComplexRow> Top { get; } = [];
    public bool HasTop => _top.Count > 0;

    /// <summary>How many functions are loaded (shown or hidden by a chip): a reload asks as many again.</summary>
    public int Loaded => _top.Count;

    /// <summary>Whether more functions follow the loaded ones: Load more shows.</summary>
    [ObservableProperty]
    public partial bool More { get; private set; }

    /// <summary>The next <see cref="PageSize"/> functions by complexity, added below the loaded ones.</summary>
    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (_page is null || await _page(Language.Language, _top.Count, PageSize) is not { } page)
        {
            return;
        }
        var known = _top.Select(t => (t.Function.Path, t.Function.Line, t.Function.Name)).ToHashSet();
        var added = page
            .Top.Where(f => !known.Contains((f.Path, f.Line, f.Name)))
            .Select(f => new ComplexRow(f, LevelOf(f.Complexity, Language.Thresholds)));
        More = page.More;
        Show([.. _top, .. added]);
    }

    public string Title =>
        Language.Language switch
        {
            "csharp" => "C#",
            "go" => "Go",
            "typescript" => "TypeScript and JavaScript",
            "dart" => "Dart",
            _ => Language.Language,
        };

    public string Line => $"{Language.Functions} functions, the most complex at {Language.Max}";
    public string Name => $"{Title}: {Line}";
    public string LoadMoreName => $"Load {PageSize} more {Title} functions";

    public static string LevelOf(int complexity, ComplexityThresholds t)
    {
        if (complexity >= t.Problem)
        {
            return "problem";
        }
        if (complexity >= t.Warn)
        {
            return "warn";
        }
        return complexity >= t.Note ? "info" : "low";
    }

    private void Toggled(FilterChip chip)
    {
        if (_taking)
        {
            return;
        }
        if (chip.On)
        {
            _levels.Add(chip.Key);
        }
        else if (Chips.Any(c => c.On))
        {
            _levels.Remove(chip.Key);
        }
        else
        {
            chip.On = true;
        }
        Lists.Sync(Top, _top.Where(t => _levels.Contains(t.Level)));
    }
}

/// <summary>
/// Complexity (app.js complexitySection): every function by cyclomatic complexity, per language reported; the most
/// complex with their findings' tasks, made and unlinked as Structure › Smells does.
/// </summary>
public sealed partial class ComplexitySection : SectionViewModel
{
    private readonly UiServices _services;

    public ComplexitySection(UiServices services, string projectId)
        : base("Complexity distribution", projectId, ["sync", "findings", "measuring"])
    {
        _services = services;
        Board = new FindingsBoard(
            services,
            (action, body, token) => services.Api.FindingAsync(projectId, action, body, token),
            new KnowledgeActions(services, projectId, [])
        )
        {
            Section = this,
        };
    }

    /// <summary>The findings' triage, as Structure › Smells has it: a row's task is made and unlinked through it.</summary>
    public FindingsBoard Board { get; }

    public ObservableCollection<LanguageCx> Languages { get; } = [];
    public bool IsEmpty => Languages.Count is 0;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var d = await _services.Api.ComplexityAsync(ProjectId!, token);
        // a language keeps the functions it loaded: asked again as many, so its rows stay
        var loaded = Languages
            .Where(cx => cx.Loaded > LanguageCx.PageSize)
            .ToDictionary(cx => cx.Language.Language, cx => cx.Loaded);
        List<LanguageComplexity> languages = [];
        foreach (var l in d.Languages)
        {
            languages.Add(
                loaded.TryGetValue(l.Language, out var count)
                    ? (
                        await _services.Api.ComplexityAsync(ProjectId!, l.Language, 0, count, token)
                    ).Languages.FirstOrDefault(x => x.Language == l.Language) ?? l
                    : l
            );
        }
        // a language keeps its view model (its chips, its rows' controls) across reloads
        Lists.Sync(
            Languages,
            languages,
            l => l.Language,
            cx => cx.Language.Language,
            l => new LanguageCx(l, d.BinWidth, PageAsync),
            (cx, l) => cx.Update(l, d.BinWidth)
        );
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>A page of a language's functions for Load more; a failure is told, and nothing is added.</summary>
    private async Task<LanguageComplexity?> PageAsync(string language, int offset, int limit)
    {
        try
        {
            var page = await _services.Api.ComplexityAsync(ProjectId!, language, offset, limit, CancellationToken.None);
            return page.Languages.FirstOrDefault(l => l.Language == language);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            _services.Toasts.Fail(exception.Message);
            return null;
        }
    }

    /// <summary>A row's task id: the task's dialog, as Work › Tasks opens it, in the project the task belongs to.</summary>
    [RelayCommand]
    private async Task OpenTaskAsync(ComplexRow row)
    {
        if (row.TaskId is not { } id)
        {
            return;
        }
        await _services.Dialogs.ShowAsync(
            new TaskDialog(_services, row.TaskProject ?? ProjectId!, id)
            {
                Title = id,
                Sub = row.Function.Name,
                Wide = true,
                HasCancel = false,
                AcceptLabel = "Close",
            }
        );
    }
}

/// <summary>A file that often changes with a hotspot, shown as a badge with its full details.</summary>
public sealed record PartnerBadge(Partner Partner)
{
    public string Name => Partner.Path.Split('/')[^1];
    public string Percentage => Overview.Pct(Partner.Share);
    public string Label => $"{Name} {Percentage}";
    public string Detail =>
        $"{Partner.Path}: {Partner.Together} commits together, {Overview.Pct(Partner.Share)} of its commits";
}

/// <summary>A file in Change coupling: how often it changed, its most complex function, what changes with it.</summary>
public sealed record HotspotRow(Hotspot Hotspot, double Ratio, int? Complexity, string Level)
{
    /// <summary>Equal when the file's figures read the same, so a reload keeps the row.</summary>
    public bool Equals(HotspotRow? other) =>
        other is not null
        && Math.Abs(Ratio - other.Ratio) < 1e-9
        && Complexity == other.Complexity
        && Level == other.Level
        && Lists.Same(Hotspot, other.Hotspot, UiJsonContext.Default.Hotspot);

    public override int GetHashCode() => HashCode.Combine(Hotspot.Path, Complexity, Level);

    public string Name => Hotspot.Path.Split('/')[^1];
    public string Folder => Hotspot.Path.Length > Name.Length ? Hotspot.Path[..^Name.Length] : "";
    public string ComplexityText => Complexity?.ToString(CultureInfo.InvariantCulture) ?? "–";
    public bool IsProblem => Level is "problem";
    public bool IsWarn => Level is "warn";
    public IReadOnlyList<PartnerBadge> Partners => [.. Hotspot.Partners.Select(p => new PartnerBadge(p))];
    public bool HasPartners => Hotspot.Partners.Count > 0;
}

/// <summary>
/// Change coupling (app.js couplingSection): the code files changed most in 180 days, the files that change with
/// them, and the usual partners an uncommitted change leaves out; with the files' complexity, the hotspot chart.
/// </summary>
public sealed partial class CouplingSection(UiServices services, string projectId)
    : SectionViewModel("Change coupling", projectId, ["sync"])
{
    public ObservableCollection<HotspotRow> Rows { get; } = [];
    public ObservableCollection<string> Missing { get; } = [];

    [ObservableProperty]
    public partial string? MissingHead { get; private set; }

    [ObservableProperty]
    public partial string? AllPresent { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<HotspotPoint> Points { get; private set; } = [];

    [ObservableProperty]
    public partial ComplexityThresholds Thresholds { get; private set; } = new();

    [ObservableProperty]
    public partial string? Errors { get; private set; }

    public bool HasChart => Points.Count >= 3;
    public bool IsEmpty => Rows.Count is 0;
    public bool HasMissing => Missing.Count > 0;

    public string ChartName =>
        $"Changing files by commits and complexity; the worst: {string.Join(", ", Points.Where(p => p.Named).Select(p => p.Name))}";

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var coupling = services.Api.CouplingAsync(ProjectId!, token);
        ComplexityAnswer? cx;
        try
        {
            cx = await services.Api.ComplexityAsync(ProjectId!, token);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            cx = null;
        }
        var c = await coupling;
        var files = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (path, value) in (cx?.Languages ?? []).SelectMany(l => l.Files))
        {
            files[path] = value;
        }
        Thresholds = cx is { Languages.Count: > 0 } ? cx.Languages[0].Thresholds : new ComplexityThresholds();
        var most = Math.Max(1, c.Hotspots.Count > 0 ? c.Hotspots.Max(h => h.Commits) : 1);
        Lists.Sync(
            Rows,
            c.Hotspots.Select(h =>
            {
                int? k = files.TryGetValue(h.Path, out var v) ? v : null;
                return new HotspotRow(
                    h,
                    h.Commits / (double)most,
                    k,
                    k is { } x ? LanguageCx.LevelOf(x, Thresholds) : "low"
                );
            })
        );
        var points = c.Hotspots.Where(h => files.ContainsKey(h.Path)).Select(h => (h, k: files[h.Path])).ToArray();
        var cmax = Math.Max(1, points.Length > 0 ? points.Max(p => p.h.Commits) : 1);
        var kmax = Math.Max(Thresholds.Problem + 5, points.Length > 0 ? points.Max(p => p.k) : 1);
        var named = points
            .OrderByDescending(p => p.h.Commits / (double)cmax * (p.k / (double)kmax))
            .Take(4)
            .Select(p => p.h.Path)
            .ToHashSet(StringComparer.Ordinal);
        Points =
        [
            .. points.Select(p => new HotspotPoint(
                p.h.Path.Split('/')[^1],
                p.h.Commits,
                p.k,
                named.Contains(p.h.Path)
            )),
        ];
        Lists.Sync(
            Missing,
            c.Missing.Select(m =>
                $"{m.Partner.Path} usually changes with {m.Changed} ({m.Partner.Together} commits together, {Overview.Pct(m.Partner.Share)} of its commits)"
            )
        );
        MissingHead =
            c.Missing.Count > 0
                ? $"Your uncommitted change leaves out {Shell.Plural(c.Missing.Count, "file")} that usually change with it (a reminder, not a rule)"
                : null;
        AllPresent =
            c.Changed is { } changed && c.Missing.Count is 0
                ? $"✓ Your uncommitted change ({Shell.Plural(changed.Count, "file")}) leaves out none of their usual partners."
                : null;
        Errors = c.Errors.Count > 0 ? string.Join("; ", c.Errors) : null;
        foreach (var name in new[] { nameof(HasChart), nameof(IsEmpty), nameof(HasMissing), nameof(ChartName) })
        {
            OnPropertyChanged(name);
        }
    }
}
