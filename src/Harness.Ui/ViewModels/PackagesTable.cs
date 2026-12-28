using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>A known advisory of a package: its severity and id (the advisory link's last part), high and critical standing out.</summary>
public sealed record AdvisoryChip(string Severity, string? Link, string? Versions, string? Fixed)
{
    public bool Severe => Severity is "high" or "critical";
    public string Id => Link is { Length: > 0 } link ? link.TrimEnd('/').Split('/')[^1] : "advisory";
    public string Label => $"{Severity} {Id}";
    public bool HasLink => Link is { Length: > 0 };

    public string Detail =>
        $"Known {Severity} vulnerability: {Link ?? Id} (affects {Versions ?? "some versions"})"
        + (Fixed is { Length: > 0 } f ? $"; fixed in {f}" : "");

    /// <summary>The badge's tooltip and name: the detail, and that pressing one with a link copies it.</summary>
    public string Tip => HasLink ? $"{Detail}. Click to copy the link" : Detail;
}

/// <summary>
/// A direct package in Architecture › Packages: its ecosystem (named when the repository has more than one), the
/// versions its manifests use (else the ranges they declare, with the reason it is not looked up), whether a newer
/// stable version is published (pending until the package sources answer; unknown when they could not tell), its
/// deprecation and known advisories, and the update task it is linked to.
/// </summary>
public sealed record PackageDependency(
    string Name,
    string Version,
    string Units,
    string State,
    string? Latest,
    IReadOnlyList<AdvisoryChip> Advisories,
    string? TaskId,
    string? TaskProject
)
{
    /// <summary>The id the server knows it by: a NuGet package's name, another's npm:name or pub:name.</summary>
    public string Id { get; init; } = Name;

    /// <summary>NuGet, npm or pub (empty when not known).</summary>
    public string Ecosystem { get; init; } = "";

    /// <summary>The repository has packages of more than one ecosystem: each row names its own.</summary>
    public bool ShowsEcosystem { get; init; }

    /// <summary>Why it has no marks: no version in use (no lock file, a floating version) or its source.</summary>
    public string? Reason { get; init; }

    /// <summary>What the registry says of the deprecated versions in use (npm) or a discontinued package (pub).</summary>
    public string? Deprecation { get; init; }

    /// <summary>The versions in use its publisher retracted (pub).</summary>
    public string? Retracted { get; init; }

    /// <summary>Equal when it reads the same, its advisories too, so a reload keeps the row.</summary>
    public bool Equals(PackageDependency? other) =>
        other is not null
        && (Name, Version, Units, State, Latest, TaskId, TaskProject)
            == (other.Name, other.Version, other.Units, other.State, other.Latest, other.TaskId, other.TaskProject)
        && (Id, Ecosystem, ShowsEcosystem, Reason, Deprecation, Retracted)
            == (other.Id, other.Ecosystem, other.ShowsEcosystem, other.Reason, other.Deprecation, other.Retracted)
        && Advisories.SequenceEqual(other.Advisories);

    public override int GetHashCode() => HashCode.Combine(Id, Version, State, Latest, TaskId);

    public string UsedBy => $"{Name} {Version}, referenced by {Units}";

    /// <summary>The newest stable version is the one used.</summary>
    public bool IsCurrent => State is "current";

    /// <summary>A newer stable version is published: <see cref="Latest"/>.</summary>
    public bool IsNewer => State is "newer";

    public bool IsKnown => IsCurrent || IsNewer;

    public bool HasReason => Reason is not null;

    /// <summary>What the Latest column says before or without an answer: looking it up, or not known.</summary>
    public string LatestText => State is "pending" ? "…" : "—";

    public string LatestName =>
        State switch
        {
            "current" => $"{Name}: {Version} is the newest stable version",
            "newer" => $"{Name}: newer stable version {Latest} (you use {Version})",
            "pending" => $"{Name}: looking up the newest stable version",
            _ when IsRetracted => $"{Name}: no stable version newer than the retracted {Retracted}",
            _ when Reason is not null => $"{Name}: not looked up, {Reason}",
            _ => $"{Name}: the newest stable version is not known",
        };

    public bool IsDeprecated => Deprecation is not null;
    public string DeprecationName => $"{Name}: deprecated: {Deprecation}";

    public bool IsRetracted => Retracted is not null;
    public string RetractedName => $"{Name}: {Retracted} was retracted by its publisher, use another version";

    public bool HasAdvisories => Advisories.Count > 0;
    public string AdvisoriesName =>
        HasAdvisories
            ? $"{Name}: {string.Join("; ", Advisories.Select(a => a.Detail))}"
            : $"{Name}: no known vulnerability";

    /// <summary>Outdated or vulnerable: worth an update task.</summary>
    public bool Due => IsNewer || HasAdvisories;

    public bool HasTask => TaskId is not null;
    public bool CanTask => Due && !HasTask;
    public string TaskName => $"Open task {TaskId}";
    public string CreateName => $"Create a task to update {Name}" + (ShowsEcosystem ? $" ({Ecosystem})" : "");
}

/// <summary>
/// Architecture › Packages (TASK-0278, npm in TASK-0288, pub in TASK-0314): the repository's direct packages of every manifest (.csproj
/// NuGet, package.json npm, pubspec.yaml pub) once each per ecosystem, drawn at once from the structure read; the newest stable
/// versions, deprecations and known vulnerabilities fill in when the package sources answer (the marks Structure asks
/// for after drawing). A Create task makes one task to update the outdated or vulnerable ones, linked to them as a
/// finding links its task; a linked package shows the task's id, which opens it. The marks come with the time of the
/// oldest answer behind them, and Check now has the sources asked again (TASK-0327).
/// </summary>
/// <param name="check">Asks the package sources again and shows what they said.</param>
public sealed partial class PackagesTable(UiServices services, string projectId, ILiveSection section, Func<Task> check)
    : ObservableObject
{
    private FailedCheck? _failed;

    public ObservableCollection<PackageDependency> Rows { get; } = [];

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>The sources that could not be read (or packages without one), each with why and how to fix it.</summary>
    public ObservableCollection<PackageSourceFailure> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    /// <summary>Why some other marks are missing: lookups turned off, offline mode, a manifest without a lock file.</summary>
    [ObservableProperty]
    public partial string? Notes { get; private set; }

    /// <summary>"Last checked 6 h ago", or that no source has answered; null while that is not known.</summary>
    [ObservableProperty]
    public partial string? CheckedText { get; private set; }

    /// <summary>The time itself, local: what the words are about.</summary>
    [ObservableProperty]
    public partial string? CheckedTip { get; private set; }

    /// <summary>Lookups are on and the server can check: Check now is there, also while it runs.</summary>
    [ObservableProperty]
    public partial bool ShowsCheck { get; private set; }

    /// <summary>A check runs: the button says so and is off, the marks stay.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckLabel))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    public partial bool Checking { get; internal set; }

    public string CheckLabel => Checking ? "Checking…" : "Check now";

    /// <summary>Why the last check did not end well, beside the sources in the problems.</summary>
    [ObservableProperty]
    public partial string? CheckError { get; private set; }

    [ObservableProperty]
    public partial string EmptyText { get; private set; } = "";

    public bool IsEmpty => Rows.Count is 0;

    /// <summary>The outdated or vulnerable packages not linked to a task yet.</summary>
    public int Open => Rows.Count(row => row.CanTask);

    public bool CanTaskAll => Open > 1;
    public string TaskAllLabel => $"Create task for all {Open}";

    /// <summary>
    /// Draws the packages of <paramref name="inventory"/> (else of <paramref name="architecture"/>'s units, NuGet
    /// for .NET alone) with their links and, once they have arrived, <paramref name="marks"/>.
    /// </summary>
    public void Show(
        RepositoryArchitecture? architecture,
        PackageInventory? inventory,
        IReadOnlyDictionary<string, FindingMark>? links,
        PackageMarks? marks
    )
    {
        var uses = Uses(architecture, inventory);
        var lookedUp = uses.Any(use => use.Rules is not null);
        Lists.Sync(Rows, RowsOf(uses, links ?? new Dictionary<string, FindingMark>(), lookedUp ? marks : null));
        EmptyText =
            architecture is null && inventory is null
                ? "No structure here, so no packages to list."
                : "The project references no package directly.";
        var newer = Rows.Count(row => row.IsNewer);
        var vulnerable = Rows.Count(row => row.HasAdvisories);
        var deprecated = Rows.Count(row => row.IsDeprecated);
        var retracted = Rows.Count(row => row.IsRetracted);
        var ecosystems = Rows.GroupBy(row => row.Ecosystem).ToArray();
        Summary =
            Shell.Plural(Rows.Count, "direct package")
            + (
                ecosystems.Length > 1
                    ? " (" + string.Join(", ", ecosystems.Select(group => $"{group.Count()} {group.Key}")) + ")"
                    : ""
            )
            + (
                lookedUp && marks is not null
                    ? $" · {newer} with a newer stable version · {vulnerable} with known vulnerabilities"
                    : ""
            )
            + (deprecated > 0 ? $" · {deprecated} deprecated" : "")
            + (retracted > 0 ? $" · {retracted} retracted" : "");
        List<string> notes = [];
        if (uses.Count > 0 && uses.All(use => use.Rules is null))
        {
            notes.Add("Newer versions and vulnerabilities are looked up for NuGet packages only.");
        }
        notes.AddRange((inventory?.Manifests ?? []).SelectMany(manifest => manifest.Notes ?? []));
        if (lookedUp && marks is { Notes.Count: > 0 })
        {
            notes.AddRange(marks.Notes);
        }
        ShowCheck(lookedUp ? marks : null);
        notes = [.. notes.Distinct(StringComparer.Ordinal)];
        Notes = notes.Count > 0 ? string.Join("; ", notes) : null;
        foreach (
            var name in new[]
            {
                nameof(IsEmpty),
                nameof(HasProblems),
                nameof(Open),
                nameof(CanTaskAll),
                nameof(TaskAllLabel),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>When the marks were checked, whether they can be again, and what went wrong.</summary>
    private void ShowCheck(PackageMarks? marks)
    {
        if (marks is null)
        {
            ShowsCheck = false;
            CheckedText = CheckedTip = CheckError = null;
            Problems.Clear();
            return;
        }
        if (_failed is { } failed && failed.IsOvertakenBy(marks))
        {
            _failed = null;
        }
        ShowsCheck = marks.CanCheck;
        (CheckedText, CheckedTip) = marks switch
        {
            { CanCheck: true, CheckedAt: { } at } => (
                "Last checked " + Shell.Ago(at.ToString("O", CultureInfo.InvariantCulture)),
                "The oldest answer shown is of "
                    + at.ToLocalTime().ToString("d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)
            ),
            { CanCheck: true } => ("No successful check yet", null),
            _ => ((string?)null, (string?)null),
        };
        CheckError = _failed?.Error;
        Lists.Sync(Problems, marks.Problems.Concat(_failed?.Problems ?? []).DistinctBy(p => (p.Source, p.Kind)));
    }

    /// <summary>
    /// A check ended with <paramref name="answer"/>, after which the page shows <paramref name="shown"/>: what failed
    /// stays to be read, also over a reload from the cache, until something newer is known.
    /// </summary>
    internal void CheckEnded(PackageMarks answer, PackageMarks shown) =>
        _failed =
            answer.CheckError is not null || answer.Problems.Count > 0
                ? new(answer.CheckError, answer.Problems, shown)
                : null;

    private sealed record FailedCheck(string? Error, IReadOnlyList<PackageSourceFailure> Problems, PackageMarks Shown)
    {
        public bool IsOvertakenBy(PackageMarks marks) =>
            marks.CheckedAt > (Shown.CheckedAt ?? DateTimeOffset.MinValue)
            || marks.Packages.Keys.Except(Shown.Packages.Keys, StringComparer.Ordinal).Any();
    }

    /// <summary>Check now: the package sources are asked again, once at a time.</summary>
    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync() => ShowsCheck && CanCheck ? check() : Task.CompletedTask;

    private bool CanCheck => !Checking;

    /// <summary>
    /// The packages to ask the packages endpoint about, each at a version in use once: name@version (NuGet),
    /// npm:name@version (npm), pub:name@version (pub).
    /// </summary>
    public static IReadOnlyList<string> Wanted(RepositoryArchitecture? architecture, PackageInventory? inventory) =>
        [
            .. Uses(architecture, inventory)
                .Where(use => use.Rules is not null && use.InUse is not null)
                .Select(use => use.Rules!.Ask(use.Name, use.InUse!))
                .Distinct(StringComparer.Ordinal),
        ];

    /// <summary>An ecosystem's rules in the view: how its names compare, its marks' keys and its ids.</summary>
    private sealed record Rules(string Name, string Display, StringComparer Names, string Prefix)
    {
        public static readonly Rules NuGet = new("nuget", "NuGet", StringComparer.OrdinalIgnoreCase, "");
        public static readonly Rules Npm = new("npm", "npm", StringComparer.Ordinal, "npm:");
        public static readonly Rules Pub = new("pub", "pub", StringComparer.Ordinal, "pub:");

        public static Rules? Of(string ecosystem) =>
            ecosystem.ToUpperInvariant() switch
            {
                "NUGET" => NuGet,
                "NPM" => Npm,
                "PUB" => Pub,
                _ => null,
            };

        public string Id(string name) => Prefix + name;

        public string Ask(string name, string version) => $"{Prefix}{name}@{version}";

        public PackageMark? Mark(PackageMarks marks, string name, string version)
        {
            var key = Ask(name, version);
            return Names == StringComparer.Ordinal
                ? marks.Packages.GetValueOrDefault(key)
                : marks
                    .Packages.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase))
                    .Value;
        }
    }

    /// <summary>
    /// A package as one manifest uses it: the version in use (null without one, with the reason), or the declared
    /// text shown instead; <see cref="Rules"/> is null for an ecosystem that is not looked up.
    /// </summary>
    private sealed record Use(
        Rules? Rules,
        string Ecosystem,
        string Unit,
        string Name,
        string Shown,
        string? InUse,
        string? Reason
    );

    private static List<Use> Uses(RepositoryArchitecture? architecture, PackageInventory? inventory)
    {
        if (inventory is not null)
        {
            return
            [
                .. inventory.Manifests.SelectMany(manifest =>
                    manifest.Packages.Select(package => Inventory(manifest, package))
                ),
            ];
        }

        // no inventory (an older server): the units' packages, NuGet ones looked up for .NET alone
        var rules = architecture?.Language is "dotnet" ? Rules.NuGet : null;
        return
        [
            .. (architecture?.Projects ?? []).SelectMany(unit =>
                unit.Packages.Select(package =>
                {
                    var asked =
                        package.Version is { Length: > 0 } v && !package.Unresolved
                            ? v.Trim().TrimStart('[').TrimEnd(']')
                            : null;
                    return new Use(
                        rules,
                        rules?.Display ?? "",
                        unit.Name,
                        package.Name,
                        package.Version ?? "",
                        asked,
                        null
                    );
                })
            ),
        ];
    }

    private static Use Inventory(PackageManifest manifest, InventoryPackage package)
    {
        var rules = Rules.Of(manifest.Ecosystem);
        var display = rules?.Display ?? manifest.Ecosystem;
        var inUse =
            package.Source is "registry" && !package.Unresolved && package.Version is { Length: > 0 } version
                ? version
                : null;
        string? reason = null;
        if (inUse is null)
        {
            reason = package.Source switch
            {
                "sdk" => "an SDK dependency, part of the Dart or Flutter SDK",
                "hosted" => $"from {package.Registry ?? "another package server"}, not pub.dev",
                not "registry" => $"a {package.Source} dependency, not from the registry",
                _ when rules != Rules.NuGet && manifest.Lock is null => "no lock file names the version installed",
                _ when rules != Rules.NuGet => $"{manifest.Lock} does not name the version installed",
                _ => "no single version in use (a floating version or an unresolved property)",
            };
        }
        return new Use(
            rules,
            display,
            manifest.Name,
            package.Name,
            inUse ?? VersionShown(rules, package),
            inUse,
            reason
        );
    }

    /// <summary>
    /// What the version column shows of a package without a version in use: what is declared; a pub package from
    /// elsewhere than pub.dev shows the version its lock file records, else its constraint, else its source.
    /// </summary>
    private static string VersionShown(Rules? rules, InventoryPackage package)
    {
        if (rules != Rules.Pub || package.Source is "registry")
        {
            return package.Declared;
        }

        if (package.Version is { Length: > 0 } version)
        {
            return version;
        }

        return package.Declared.Length > 0 ? package.Declared : package.Source;
    }

    /// <summary>One row per ecosystem and package name, with every version its manifests reference.</summary>
    private static IEnumerable<PackageDependency> RowsOf(
        List<Use> uses,
        IReadOnlyDictionary<string, FindingMark> links,
        PackageMarks? marks
    )
    {
        var several = uses.Select(use => use.Ecosystem).Distinct(StringComparer.Ordinal).Count() > 1;
        var groups = uses.GroupBy(use =>
                (
                    use.Ecosystem,
                    Name: use.Rules?.Names == StringComparer.Ordinal ? use.Name : use.Name.ToUpperInvariant()
                )
            )
            .OrderBy(g => g.First().Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Key.Ecosystem, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            yield return RowOf([.. group], links, marks, several);
        }
    }

    /// <summary>The row of one package: <paramref name="uses"/> are its references, all of one ecosystem.</summary>
    private static PackageDependency RowOf(
        Use[] uses,
        IReadOnlyDictionary<string, FindingMark> links,
        PackageMarks? marks,
        bool several
    )
    {
        var first = uses[0];
        var rules = first.Rules;
        var versions = VersionsOf(uses);
        var units = string.Join(", ", uses.Select(use => use.Unit).Distinct(StringComparer.Ordinal));
        var asked = uses.Where(use => use.InUse is not null).ToArray();
        var found = Found(asked, rules, marks);
        var latest = found
            .Select(item => item.Mark.Latest)
            .OfType<string>()
            .Where(v => v.Length > 0)
            .OrderDescending(Comparer<string>.Create(Versions.Compare))
            .FirstOrDefault();
        var retracted = found
            .Where(item => item.Mark.Retracted)
            .Select(item => item.Use.InUse)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var state = StateOf(rules, marks, latest, asked.Length, found.Length);
        if (state is "current" && retracted.Length > 0)
        {
            // nothing newer, but a retracted version is no newest stable one
            state = "unknown";
        }
        var deprecations = found
            .Where(item => item.Mark.Deprecated is { Length: > 0 })
            .Select(item => $"{item.Use.InUse}: {item.Mark.Deprecated}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var id = rules?.Id(first.Name) ?? first.Name;
        var link = LinkOf(links, id);
        return new PackageDependency(
            first.Name,
            versions.Length > 0 ? string.Join(", ", versions) : "—",
            units,
            state,
            state is "newer" ? latest : null,
            AdvisoriesOf(found.Select(item => item.Mark)),
            link?.TaskId is { Length: > 0 } task ? task : null,
            link?.TaskProject is { Length: > 0 } project ? project : null
        )
        {
            Id = id,
            Ecosystem = first.Ecosystem,
            ShowsEcosystem = several,
            Reason = rules is not null && asked.Length is 0 ? first.Reason : null,
            Deprecation = deprecations.Length > 0 ? string.Join("; ", deprecations) : null,
            Retracted = retracted.Length > 0 ? string.Join(", ", retracted) : null,
        };
    }

    /// <summary>The versions in use, oldest first, then what is only declared, each once.</summary>
    private static string[] VersionsOf(Use[] uses) =>
        [
            .. uses.Where(use => use.InUse is not null)
                .Select(use => use.Shown)
                .Distinct(StringComparer.Ordinal)
                .Order(Comparer<string>.Create(Versions.Compare))
                .Concat(
                    uses.Where(use => use.InUse is null)
                        .Select(use => use.Shown)
                        .Where(v => v.Length > 0)
                        .Distinct(StringComparer.Ordinal)
                        .Order(StringComparer.Ordinal)
                )
                .Distinct(StringComparer.Ordinal),
        ];

    /// <summary>The marks of the versions in use that have been looked up.</summary>
    private static (Use Use, PackageMark Mark)[] Found(Use[] asked, Rules? rules, PackageMarks? marks) =>
        marks is null || rules is null
            ? []
            :
            [
                .. asked
                    .Select(use => (Use: use, Mark: rules.Mark(marks, use.Name, use.InUse!)))
                    .Where(item => item.Mark is not null)
                    .Select(item => (item.Use, item.Mark!)),
            ];

    /// <summary>"current" only when every version in use has its marks and none names a newer one.</summary>
    private static string StateOf(Rules? rules, PackageMarks? marks, string? latest, int asked, int found) =>
        (rules, marks, latest) switch
        {
            (null, _, _) => "none",
            _ when asked is 0 => "none",
            (_, null, _) => "pending",
            (_, _, not null) => "newer",
            _ => found > 0 && found == asked ? "current" : "unknown",
        };

    /// <summary>Each advisory once, the most severe first.</summary>
    private static AdvisoryChip[] AdvisoriesOf(IEnumerable<PackageMark> marks) =>
        [
            .. marks
                .SelectMany(mark => mark.Vulnerabilities)
                .GroupBy(v => v.Advisory ?? "", StringComparer.OrdinalIgnoreCase)
                .Select(same => same.First())
                .OrderByDescending(v => Rank(v.Severity))
                .Select(v => new AdvisoryChip(v.Severity, v.Advisory, v.Versions, v.Fixed)),
        ];

    /// <summary>The finding mark of a package: by its id as written, else in any casing.</summary>
    private static FindingMark? LinkOf(IReadOnlyDictionary<string, FindingMark> links, string id) =>
        links.GetValueOrDefault(id)
        ?? links.FirstOrDefault(l => string.Equals(l.Key, id, StringComparison.OrdinalIgnoreCase)).Value;

    private static int Rank(string severity) =>
        severity switch
        {
            "critical" => 3,
            "high" => 2,
            "moderate" => 1,
            _ => 0,
        };

    /// <summary>A package's marks at the version it is referenced at (app.js pkgInfo): keyed by lower-case name@version.</summary>
    public static PackageMark? MarkOf(PackageMarks marks, PackageReference package)
    {
        ArgumentNullException.ThrowIfNull(marks);
        ArgumentNullException.ThrowIfNull(package);
        if (package.Version is not { } version || package.Unresolved)
        {
            return null;
        }
        var key = $"{package.Name}@{version.Trim().TrimStart('[').TrimEnd(']')}";
        return marks.Packages.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    /// <summary>Says how copying the link of a pressed badge ended; a link not copied is shown to be read.</summary>
    public void SayCopied(AdvisoryChip advisory, bool copied)
    {
        ArgumentNullException.ThrowIfNull(advisory);
        if (copied)
        {
            services.Toasts.Show($"Link copied: {advisory.Id}");
        }
        else
        {
            services.Toasts.Fail("The link could not be copied", advisory.Link);
        }
    }

    /// <summary>Create task on a row: a task to update that package.</summary>
    [RelayCommand]
    private Task CreateAsync(PackageDependency row) => MakeAsync([row]);

    /// <summary>One task to update every outdated or vulnerable package not linked to a task yet.</summary>
    [RelayCommand]
    private Task CreateAllAsync() => MakeAsync([.. Rows.Where(row => row.CanTask)]);

    private async Task MakeAsync(IReadOnlyList<PackageDependency> rows)
    {
        if (rows.Count is 0)
        {
            return;
        }
        var names = rows.Select(row => row.Name).ToArray();
        var ids = rows.Select(row => row.Id).ToArray();
        var confirm = new ConfirmDialog
        {
            Title = "Make it a task?",
            Sub = rows.Count is 1 ? $"Update {names[0]}" : $"Update {rows.Count} packages",
            Message =
                $"An ARCH task in this project to update {string.Join(", ", names)}: the versions in use, the version to move to and the known advisories in its goal. The packages link to it, here and on their vulnerable-package findings.",
            AcceptLabel = "Make a task",
        };
        if (!await services.Dialogs.ConfirmAsync(confirm))
        {
            return;
        }
        try
        {
            var made = await services.Api.PackageTaskAsync(projectId, ids, CancellationToken.None);
            services.Toasts.Show($"Task {made.Task} made");
            services.Live.Refresh(projectId, LiveKinds.FindingTask, section);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }

    /// <summary>A row's task id: the task's dialog, as Work › Tasks opens it.</summary>
    [RelayCommand]
    private async Task OpenTaskAsync(PackageDependency row)
    {
        if (row.TaskId is not { } id)
        {
            return;
        }
        await services.Dialogs.ShowAsync(
            new TaskDialog(services, row.TaskProject ?? projectId, id)
            {
                Title = id,
                Sub = row.Name,
                Wide = true,
                HasCancel = false,
                AcceptLabel = "Close",
            }
        );
    }
}
