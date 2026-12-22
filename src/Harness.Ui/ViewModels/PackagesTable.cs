using System.Collections.ObjectModel;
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

    public string Detail =>
        $"Known {Severity} vulnerability: {Link ?? Id} (affects {Versions ?? "some versions"})"
        + (Fixed is { Length: > 0 } f ? $"; fixed in {f}" : "");
}

/// <summary>
/// A direct package in Architecture › Packages: the versions its units reference, whether a newer stable version is
/// published (pending until the package sources answer; unknown when they could not tell), its known advisories and
/// the update task it is linked to.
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
    /// <summary>Equal when it reads the same, its advisories too, so a reload keeps the row.</summary>
    public bool Equals(PackageDependency? other) =>
        other is not null
        && (Name, Version, Units, State, Latest, TaskId, TaskProject)
            == (other.Name, other.Version, other.Units, other.State, other.Latest, other.TaskId, other.TaskProject)
        && Advisories.SequenceEqual(other.Advisories);

    public override int GetHashCode() => HashCode.Combine(Name, Version, State, Latest, TaskId);

    public string UsedBy => $"{Name} {Version}, referenced by {Units}";

    /// <summary>The newest stable version is the one used.</summary>
    public bool IsCurrent => State is "current";

    /// <summary>A newer stable version is published: <see cref="Latest"/>.</summary>
    public bool IsNewer => State is "newer";

    public bool IsKnown => IsCurrent || IsNewer;

    /// <summary>What the Latest column says before or without an answer: looking it up, or not known.</summary>
    public string LatestText => State is "pending" ? "…" : "—";

    public string LatestName =>
        State switch
        {
            "current" => $"{Name}: {Version} is the newest stable version",
            "newer" => $"{Name}: newer stable version {Latest} (you use {Version})",
            "pending" => $"{Name}: looking up the newest stable version",
            _ => $"{Name}: the newest stable version is not known",
        };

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
    public string CreateName => $"Create a task to update {Name}";
}

/// <summary>
/// Architecture › Packages (TASK-0278): the project's direct package dependencies once each, drawn at once from the
/// structure read; the newest stable versions and known vulnerabilities fill in when the package sources answer (the
/// marks Structure asks for after drawing). A Create task makes one task to update the outdated or vulnerable ones,
/// linked to them as a finding links its task; a linked package shows the task's id, which opens it.
/// </summary>
public sealed partial class PackagesTable(UiServices services, string projectId, ILiveSection section)
    : ObservableObject
{
    public ObservableCollection<PackageDependency> Rows { get; } = [];

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    /// <summary>Why some marks are missing: sources that could not be read, lookups turned off, offline mode.</summary>
    [ObservableProperty]
    public partial string? Notes { get; private set; }

    [ObservableProperty]
    public partial string EmptyText { get; private set; } = "";

    public bool IsEmpty => Rows.Count is 0;

    /// <summary>The outdated or vulnerable packages not linked to a task yet.</summary>
    public int Open => Rows.Count(row => row.CanTask);

    public bool CanTaskAll => Open > 1;
    public string TaskAllLabel => $"Create task for all {Open}";

    /// <summary>
    /// Draws the packages of <paramref name="architecture"/> with their links and, once they have arrived,
    /// <paramref name="marks"/>; NuGet packages (.NET) alone are looked up.
    /// </summary>
    public void Show(
        RepositoryArchitecture? architecture,
        IReadOnlyDictionary<string, FindingMark>? links,
        PackageMarks? marks
    )
    {
        var lookedUp = architecture?.Language is "dotnet";
        Lists.Sync(
            Rows,
            RowsOf(architecture, links ?? new Dictionary<string, FindingMark>(), lookedUp ? marks : null, lookedUp)
        );
        EmptyText = architecture is null
            ? "No structure here, so no packages to list."
            : "The project references no package directly.";
        var newer = Rows.Count(row => row.IsNewer);
        var vulnerable = Rows.Count(row => row.HasAdvisories);
        Summary =
            Shell.Plural(Rows.Count, "direct package")
            + (
                lookedUp && marks is not null
                    ? $" · {newer} with a newer stable version · {vulnerable} with known vulnerabilities"
                    : ""
            );
        List<string> notes = [];
        if (architecture is not null && !lookedUp && Rows.Count > 0)
        {
            notes.Add("Newer versions and vulnerabilities are looked up for NuGet packages only.");
        }
        if (lookedUp && marks is { Notes.Count: > 0 })
        {
            notes.AddRange(marks.Notes);
        }
        Notes = notes.Count > 0 ? string.Join("; ", notes) : null;
        foreach (var name in new[] { nameof(IsEmpty), nameof(Open), nameof(CanTaskAll), nameof(TaskAllLabel) })
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>One row per package name, with every version its units reference.</summary>
    private static IEnumerable<PackageDependency> RowsOf(
        RepositoryArchitecture? architecture,
        IReadOnlyDictionary<string, FindingMark> links,
        PackageMarks? marks,
        bool lookedUp
    )
    {
        var uses = (architecture?.Projects ?? []).SelectMany(unit =>
            unit.Packages.Select(package => (Unit: unit, Package: package))
        );
        foreach (
            var group in uses.GroupBy(use => use.Package.Name, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
        )
        {
            var versions = group
                .Select(use => use.Package.Version)
                .OfType<string>()
                .Where(v => v.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .Order(Comparer<string>.Create(Versions.Compare))
                .ToArray();
            var units = string.Join(", ", group.Select(use => use.Unit.Name).Distinct(StringComparer.Ordinal));
            var asked = group.Where(use => use.Package.Version is { Length: > 0 } && !use.Package.Unresolved).ToArray();
            var found = marks is null
                ? []
                : asked.Select(use => MarkOf(marks, use.Package)).OfType<PackageMark>().ToArray();
            var latest = found
                .Select(mark => mark.Latest)
                .OfType<string>()
                .Where(v => v.Length > 0)
                .OrderDescending(Comparer<string>.Create(Versions.Compare))
                .FirstOrDefault();
            var state = (lookedUp, marks, latest) switch
            {
                (false, _, _) => "none",
                (_, null, _) => asked.Length > 0 ? "pending" : "none",
                (_, _, not null) => "newer",
                _ => found.Length > 0 && found.Length == asked.Length ? "current" : "unknown",
            };
            var advisories = found
                .SelectMany(mark => mark.Vulnerabilities)
                .GroupBy(v => v.Advisory ?? "", StringComparer.OrdinalIgnoreCase)
                .Select(same => same.First())
                .OrderByDescending(v => Rank(v.Severity))
                .Select(v => new AdvisoryChip(v.Severity, v.Advisory, v.Versions, v.Fixed))
                .ToArray();
            var link =
                links.GetValueOrDefault(group.First().Package.Name)
                ?? links.FirstOrDefault(l => string.Equals(l.Key, group.Key, StringComparison.OrdinalIgnoreCase)).Value;
            yield return new PackageDependency(
                group.First().Package.Name,
                versions.Length > 0 ? string.Join(", ", versions) : "—",
                units,
                state,
                state is "newer" ? latest : null,
                advisories,
                link?.TaskId is { Length: > 0 } id ? id : null,
                link?.TaskProject is { Length: > 0 } project ? project : null
            );
        }
    }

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
            var made = await services.Api.PackageTaskAsync(projectId, names, CancellationToken.None);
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
