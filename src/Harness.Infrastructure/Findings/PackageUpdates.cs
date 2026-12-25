using System.Text;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Tasks;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;

namespace Harness.Infrastructure.Findings;

/// <summary>A direct package to update: the versions its units reference, the version to move to, its known advisories.</summary>
public sealed record PackageUpdate(
    string Name,
    IReadOnlyList<string> Versions,
    string? Target,
    IReadOnlyList<PackageVulnerability> Vulnerabilities,
    IReadOnlyList<string> Units
)
{
    /// <summary>The package's ecosystem; NuGet unless named.</summary>
    public PackageEcosystem Ecosystem { get; init; } = PackageEcosystem.NuGet;

    /// <summary>Why a version in use is deprecated (npm), or that the package is discontinued (pub).</summary>
    public string? Deprecation { get; init; }

    /// <summary>The versions in use its publisher retracted (pub).</summary>
    public IReadOnlyList<string> Retracted { get; init; } = [];
}

/// <summary>
/// Architecture › Packages' update task (TASK-0278, npm in TASK-0288, pub in TASK-0314): one task to update outdated or
/// vulnerable direct packages, linked as a finding links its task, through the packages' vulnerable-package and
/// outdated-package finding keys in every manifest declaring them (whether or not a sync has found them yet).
/// </summary>
public static class PackageUpdates
{
    private const string NoTarget = "a version outside the affected ranges (none is published yet)";

    private static readonly string[] Kinds = ["vulnerable-package", "outdated-package"];

    /// <summary>
    /// A package's id among Architecture › Packages' rows, links and update requests: a NuGet package's name as before
    /// npm (TASK-0278), another ecosystem's prefixed with its name (npm:name), so equal names stay apart.
    /// </summary>
    public static string Id(PackageEcosystem ecosystem, string name)
    {
        ArgumentNullException.ThrowIfNull(ecosystem);
        return ReferenceEquals(ecosystem, PackageEcosystem.NuGet) ? name : ecosystem.Name + ":" + name;
    }

    /// <summary>The ecosystem and name an <see cref="Id"/> names.</summary>
    public static (PackageEcosystem Ecosystem, string Name) Parse(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var colon = id.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && PackageEcosystem.Find(id[..colon]) is { } ecosystem
            ? (ecosystem, id[(colon + 1)..])
            : (PackageEcosystem.NuGet, id);
    }

    /// <summary>
    /// Every package's finding keys, one per kind in each manifest declaring it, with the package's
    /// <see cref="Id"/>; a .csproj manifest's keys are those its Structure unit has always had.
    /// </summary>
    public static IEnumerable<(string Id, string Kind, string Key)> Keys(PackageInventory inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        return inventory.Manifests.SelectMany(manifest =>
            manifest.Packages.SelectMany(package =>
                Kinds.Select(kind =>
                    (
                        Id(manifest.Rules, package.Name),
                        kind,
                        ArchitectureAnalyzer.Key(kind, manifest.Path, package.Name)
                    )
                )
            )
        );
    }

    /// <summary>The task each package is linked to, by its <see cref="Id"/>: the first task mark among its finding keys.</summary>
    public static IReadOnlyDictionary<string, FindingMark> Links(
        HarnessDatabase database,
        PackageInventory inventory,
        CancellationToken token = default
    )
    {
        var marks = new FindingStore(database).AllMarks(token);
        Dictionary<string, FindingMark> links = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, _, key) in Keys(inventory))
        {
            if (marks.TryGetValue(key, out var mark) && mark is { State: "task", TaskId.Length: > 0 })
            {
                links.TryAdd(id, mark);
            }
        }
        return links;
    }

    /// <summary>
    /// The <paramref name="names"/> among the direct packages that are outdated or vulnerable at a version in use,
    /// by <paramref name="statuses"/> keyed by <see cref="PackageEcosystem.Key"/> of the units' packages'
    /// <paramref name="ecosystem"/> (NuGet unless named); the target is the newest stable version, else the highest
    /// version fixing an advisory.
    /// </summary>
    public static IReadOnlyList<PackageUpdate> Due(
        IEnumerable<BuildUnit> units,
        IReadOnlyDictionary<string, PackageStatus> statuses,
        IReadOnlySet<string> names,
        PackageEcosystem? ecosystem = null
    )
    {
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(statuses);
        ArgumentNullException.ThrowIfNull(names);
        var rules = ecosystem ?? PackageEcosystem.NuGet;
        List<PackageUpdate> due = [];
        var uses = units
            .SelectMany(unit =>
                unit.Packages.Where(package => names.Contains(package.Name))
                    .Select(package =>
                        (Unit: unit.Path, package.Name, Version: rules.InUse(package.Version, package.Unresolved))
                    )
            )
            .Where(use => use.Version is not null)
            .GroupBy(use => use.Name, rules.Names)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var group in uses)
        {
            var found = group
                .Select(use => statuses.GetValueOrDefault(rules.Key(use.Name, use.Version!.Text)))
                .OfType<PackageStatus>()
                .ToArray();
            var latest = found.Select(status => rules.Parse(status.Latest)).Max();
            var vulnerabilities = found
                .SelectMany(status => status.Vulnerabilities)
                .GroupBy(vulnerability => vulnerability.Link, StringComparer.OrdinalIgnoreCase)
                .Select(same => same.First())
                .OrderByDescending(vulnerability => PackageCheck.Rank(vulnerability.Severity))
                .ToArray();
            var deprecation = found
                .Select(status => status.Deprecation)
                .FirstOrDefault(text => text is { Length: > 0 });
            if (latest is null && vulnerabilities.Length is 0)
            {
                continue;
            }

            var target = latest ?? vulnerabilities.Select(vulnerability => rules.Parse(vulnerability.Fixed)).Max();
            due.Add(
                new(
                    group.First().Name,
                    [.. group.Select(use => use.Version!).Order().Select(version => version.Text).Distinct()],
                    target?.Text,
                    vulnerabilities,
                    [.. group.Select(use => use.Unit).Distinct(StringComparer.Ordinal)]
                )
                {
                    Ecosystem = rules,
                    Deprecation = deprecation,
                    Retracted =
                    [
                        .. found.Where(status => status.Retracted).Select(status => status.Version).Distinct(),
                    ],
                }
            );
        }
        return due;
    }

    /// <summary>The update task: each package with its current and target versions and its advisories in the goal.</summary>
    public static TaskDefinition Definition(string id, IReadOnlyList<PackageUpdate> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var worst = updates
            .SelectMany(update => update.Vulnerabilities)
            .Select(vulnerability => PackageCheck.Rank(vulnerability.Severity))
            .DefaultIfEmpty(-1)
            .Max();
        var ecosystems = string.Join(
            " and ",
            updates.Select(update => update.Ecosystem).Distinct().Select(ecosystem => ecosystem.DisplayName)
        );
        var goal = new StringBuilder(
            updates.Count is 1
                ? $"Update the {ecosystems} package {updates[0].Name}"
                : $"Update {updates.Count} {ecosystems} packages"
        );
        goal.Append(", outdated or with known vulnerabilities:\n\n");
        var notes = new StringBuilder(
            "Made in harness ui (Architecture › Packages) by the author, from the package sources' answer.\n\nReferenced by:\n"
        );
        foreach (var update in updates)
        {
            goal.Append("- **")
                .Append(update.Name)
                .Append("** ")
                .Append(string.Join(", ", update.Versions))
                .Append(" → ")
                .Append(update.Target ?? NoTarget);
            if (update.Vulnerabilities.Count > 0)
            {
                goal.Append("; advisories: ")
                    .Append(
                        string.Join(
                            "; ",
                            update.Vulnerabilities.Select(v =>
                                $"{v.Severity} {v.Link} (affects {v.Versions}{FixedIn(v)})"
                            )
                        )
                    );
            }

            if (update.Deprecation is { Length: > 0 } deprecation)
            {
                goal.Append("; deprecated: ").Append(deprecation);
            }

            if (update.Retracted.Count > 0)
            {
                goal.Append("; retracted by its publisher: ").Append(string.Join(", ", update.Retracted));
            }

            goal.Append('\n');
            notes.Append("- ").Append(update.Name).Append(": ").Append(string.Join(", ", update.Units)).Append('\n');
        }

        return new()
        {
            Id = id,
            Title = Title(updates),
            Type = "chore",
            Priority = worst switch
            {
                >= 2 => "high",
                >= 0 => "medium",
                _ => "low",
            },
            Goal = goal.ToString().Trim(),
            Scope = [.. updates.SelectMany(update => update.Units).Distinct(StringComparer.Ordinal).Take(10)],
            Notes = notes.ToString().Trim(),
            Acceptance =
            [
                "Each listed package is referenced at its target version, or a later stable one, wherever it is used.",
                "Architecture › Packages shows no known vulnerability for them, and harness sync reports no vulnerable-package finding for them.",
                "The solution builds and its tests pass.",
            ],
        };
    }

    private static string FixedIn(PackageVulnerability v) => v.Fixed is { Length: > 0 } f ? ", fixed in " + f : "";

    private static string Title(IReadOnlyList<PackageUpdate> updates)
    {
        if (updates is [var only])
        {
            var to = only.Target is { } target ? " to " + target : "";
            return $"Update {only.Name}{to}";
        }

        var more = updates.Count > 3 ? ", …" : "";
        return $"Update {updates.Count} packages: {string.Join(", ", updates.Take(3).Select(update => update.Name))}{more}";
    }

    /// <summary>
    /// Makes the update task in <paramref name="database"/> and links it to every finding key of the packages in each
    /// manifest declaring them; returns its id.
    /// </summary>
    public static string MakeTask(
        HarnessDatabase database,
        string projectId,
        PackageInventory inventory,
        IReadOnlyList<PackageUpdate> updates,
        string by,
        CancellationToken token = default
    )
    {
        ArgumentNullException.ThrowIfNull(updates);
        var tasks = new TaskStore(database);
        var id = tasks.NextId("ARCH", token);
        tasks.Import(
            [Definition(id, updates)],
            "packages:" + string.Join(",", updates.Select(update => Id(update.Ecosystem, update.Name))),
            cancellationToken: token
        );
        var byId = updates
            .GroupBy(update => Id(update.Ecosystem, update.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var store = new FindingStore(database);
        foreach (var (package, kind, key) in Keys(inventory))
        {
            if (!byId.TryGetValue(package, out var update))
            {
                continue;
            }

            var worst = update.Vulnerabilities.Count > 0 ? update.Vulnerabilities[0].Severity : "";
            var level = kind is "outdated-package" ? "info" : PackageCheck.Level(worst);
            store.Put(
                new()
                {
                    Kind = kind,
                    Level = level,
                    Key = key,
                },
                new()
                {
                    State = "task",
                    TaskId = id,
                    TaskProject = projectId,
                    MarkedBy = by,
                },
                token
            );
        }
        return id;
    }
}
