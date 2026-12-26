using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Web;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.PackageFeeds;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Findings;
using Harness.Infrastructure.Storage;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>The longest the packages endpoint reads package sources before it answers with what it has.</summary>
    private static readonly TimeSpan PackagesWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Newer stable versions, deprecations and known vulnerabilities of the packages named in
    /// ?packages=name@version,… (NuGet), npm:name@version (npm) and pub:name@version (pub) from the sources and registries
    /// the project's NuGet and npm configurations resolve to and pub.dev (TASK-0141, npm in TASK-0288, pub in TASK-0314).
    /// The Architecture views ask for it after they
    /// have drawn, so they never wait for a package source; the answer is keyed by <see cref="PackageEcosystem.Key"/>
    /// (NuGet's lower-case name@version, npm:name@version, pub:name@version), and sources that cannot be read are its
    /// problems.
    /// HARNESS_NUGET_OFFLINE, HARNESS_NPM_OFFLINE and HARNESS_PUB_OFFLINE answer from the cache alone.
    /// </summary>
    private async Task<JsonNode?> PackagesAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        var root = UiProjectCatalog.Text(project, "root");
        var wanted = request
            .Parameter("packages")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Wanted)
            .OfType<WantedPackage>()
            .Take(1000)
            .ToArray();
        JsonObject result = new()
        {
            ["packages"] = new JsonObject(),
            ["problems"] = new JsonArray(),
            ["notes"] = new JsonArray(),
        };
        if (wanted.Length is 0 || root.Length is 0 || !Directory.Exists(root))
        {
            return result;
        }

        if (!PackagesEnabled(root))
        {
            result["notes"]!
                .AsArray()
                .Add((JsonNode)"package lookups are off ([architecture.packages] enabled = false)");
            return result;
        }

        var inventory = wanted.Any(package => !ReferenceEquals(package.Ecosystem, PackageEcosystem.NuGet))
            ? await InventoryAsync(project, token)
            : PackageInventory.Empty;
        if (await LookupAsync(project, inventory, wanted, token) is not { } lookup)
        {
            result["notes"]!.AsArray().Add((JsonNode)NoAnswer);
            return result;
        }

        var packages = result["packages"]!.AsObject();
        foreach (var (key, status) in lookup.Packages)
        {
            JsonObject mark = new()
            {
                ["name"] = status.Name,
                ["version"] = status.Version,
                ["latest"] = status.Latest,
                ["vulnerabilities"] = new JsonArray([
                    .. status.Vulnerabilities.Select(vulnerability =>
                        (JsonNode)
                            new JsonObject
                            {
                                ["severity"] = vulnerability.Severity,
                                ["url"] = vulnerability.Link,
                                ["versions"] = vulnerability.Versions,
                                ["fixed"] = vulnerability.Fixed,
                            }
                    ),
                ]),
            };
            if (!ReferenceEquals(status.Ecosystem, PackageEcosystem.NuGet))
            {
                mark["ecosystem"] = status.Ecosystem.Name;
            }

            if (status.Deprecation is { Length: > 0 } deprecation)
            {
                mark["deprecated"] = deprecation;
            }

            if (status.Retracted)
            {
                mark["retracted"] = true;
            }

            packages[key] = mark;
        }

        result["problems"] = SourceProblems(lookup.Problems);
        var notes = result["notes"]!.AsArray();
        foreach (var note in lookup.Notes)
        {
            notes.Add((JsonNode)note);
        }

        if (
            PackageMetadata.Offline && wanted.Any(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.NuGet))
        )
        {
            notes.Add((JsonNode)OfflineNote);
        }

        if (NpmMetadata.Offline && wanted.Any(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.Npm)))
        {
            notes.Add((JsonNode)NpmOfflineNote);
        }

        if (PubMetadata.Offline && wanted.Any(package => ReferenceEquals(package.Ecosystem, PackageEcosystem.Pub)))
        {
            notes.Add((JsonNode)PubOfflineNote);
        }

        return result;
    }

    /// <summary>
    /// One package of ?packages=: name@version for NuGet, npm:name@version (a scoped name too) for npm, pub:name@version
    /// for pub.
    /// </summary>
    private static WantedPackage? Wanted(string item)
    {
        var (ecosystem, rest) = PackageUpdates.Parse(item);
        var at = rest.LastIndexOf('@', StringComparison.Ordinal);
        return at > 0 && at < rest.Length - 1 ? new(ecosystem, rest[..at], rest[(at + 1)..]) : null;
    }

    /// <summary>
    /// The sources that could not be read, each with its reason and fix in harness doctor's words (TASK-0292):
    /// Architecture › Packages and Machine › Tools show them.
    /// </summary>
    internal static JsonArray SourceProblems(IEnumerable<PackageSourceProblem> problems) =>
        new([
            .. problems.Select(problem =>
                (JsonNode)
                    new JsonObject
                    {
                        ["source"] = problem.Label,
                        ["kind"] = problem.Kind,
                        ["reason"] = problem.Reason,
                        ["fix"] = problem.Fix,
                    }
            ),
        ]);

    private const string OfflineNote =
        "HARNESS_NUGET_OFFLINE is set: the marks come from the package cache alone, no package source is read";

    private const string NpmOfflineNote =
        "HARNESS_NPM_OFFLINE is set: the npm marks come from the package cache alone, no registry is read";

    private const string PubOfflineNote =
        "HARNESS_PUB_OFFLINE is set: the pub marks come from the package cache alone, pub.dev is not read";

    /// <summary>
    /// POST packages/task with {"packages":[id,…]} (TASK-0278, npm in TASK-0288, pub in TASK-0314): one task
    /// to update those of the named
    /// direct packages (a NuGet package by its name, an npm one as npm:name, a pub one as pub:name) that are
    /// outdated or vulnerable, with
    /// their manifests, current and target versions and advisories, linked through their vulnerable-package and
    /// outdated-package finding keys; the packages already linked to a task are left out. It asks the same sources
    /// the packages endpoint does, which answer from the cache it filled.
    /// </summary>
    private async Task<JsonNode?> PackageTaskAsync(
        JsonObject project,
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var ids = new UiWriteBody(request.Body, "packages")
            .List("packages")
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (ids.Count is 0)
        {
            throw new UiRequestException(400, "packages is empty: name the packages to update");
        }

        var id = UiProjectCatalog.Text(project, "id");
        var root = UiProjectCatalog.Text(project, "root");
        if (!PackagesEnabled(root))
        {
            throw new UiRequestException(400, "package lookups are off ([architecture.packages] enabled = false)");
        }

        var inventory = await InventoryAsync(project, token);
        if (inventory.Manifests.Count is 0)
        {
            throw new UiRequestException(
                400,
                "no package manifest here: no .csproj, package.json or pubspec.yaml declares packages"
            );
        }

        var linked = PackageUpdates.Links(database, inventory, token);
        var already = ids.Where(linked.ContainsKey).ToArray();
        ids.ExceptWith(already);
        if (ids.Count is 0)
        {
            throw new UiRequestException(
                400,
                "already a task: " + string.Join(", ", already.Select(key => linked[key].TaskId).Distinct())
            );
        }

        var wanted = InventoryLookup
            .InUse(inventory)
            .Select(use => use.Package)
            .Where(package => ids.Contains(PackageUpdates.Id(package.Ecosystem, package.Name)))
            .Distinct()
            .ToArray();
        var lookup = await LookupAsync(project, inventory, wanted, token)
            ?? throw new UiRequestException(400, NoAnswer.Replace("no marks", "no task", StringComparison.Ordinal));
        List<PackageUpdate> due = [];
        foreach (var ecosystem in inventory.Ecosystems())
        {
            var names = ids.Select(PackageUpdates.Parse)
                .Where(parsed => ReferenceEquals(parsed.Ecosystem, ecosystem))
                .Select(parsed => parsed.Name)
                .ToHashSet(ecosystem.Names);
            if (names.Count > 0)
            {
                var units = inventory.Of(ecosystem).Select(manifest => manifest.Unit()).ToArray();
                due.AddRange(PackageUpdates.Due(units, lookup.Packages, names, ecosystem));
            }
        }

        if (due.Count is 0)
        {
            throw new UiRequestException(
                400,
                "nothing to update: the package sources know no newer stable version or vulnerability of "
                    + string.Join(", ", ids.Order(StringComparer.OrdinalIgnoreCase))
            );
        }

        var task = PackageUpdates.MakeTask(database, id, inventory, due, human, token);
        return new JsonObject
        {
            ["task"] = task,
            ["packages"] = new JsonArray([
                .. due.Select(update => (JsonNode)PackageUpdates.Id(update.Ecosystem, update.Name)),
            ]),
        };
    }

    /// <summary>The project's package inventory: every manifest's direct packages, whichever language it is.</summary>
    private async Task<PackageInventory> InventoryAsync(JsonObject project, CancellationToken token)
    {
        var id = UiProjectCatalog.Text(project, "id");
        var root = UiProjectCatalog.Text(project, "root");
        var (_, current) = StructureMembers(project, id, root);
        return await new ArchitectureReader([current]).InventoryAsync(current, token);
    }

    private static readonly string NoAnswer =
        $"the package sources did not answer within {PackagesWait.TotalSeconds:0} s; no marks for now";

    /// <summary>
    /// The packages' versions, deprecations and advisories from the project's NuGet sources, npm registries and
    /// pub.dev (the cache alone with HARNESS_NUGET_OFFLINE, HARNESS_NPM_OFFLINE, HARNESS_PUB_OFFLINE); null when they did
    /// not answer within
    /// <see cref="PackagesWait"/>. The requests made count in the project's statistics as harness's own (TASK-0321).
    /// </summary>
    private async Task<PackageLookup?> LookupAsync(
        JsonObject project,
        PackageInventory inventory,
        IReadOnlyCollection<WantedPackage> wanted,
        CancellationToken token
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(PackagesWait);
        RegistryCalls calls = new();
        try
        {
            return await InventoryLookup.LookupAsync(
                UiProjectCatalog.Text(project, "root"),
                inventory,
                wanted,
                lifecycle.GlobalConfigurationPath,
                lifecycle.NuGetUserFile,
                PackageMetadata.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
                NpmMetadata.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
                PubMetadata.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
                limit.Token,
                calls: calls
            );
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            await calls.SaveAsync(UiProjectCatalog.Text(project, "db_path"), gaveUp: !token.IsCancellationRequested);
        }
    }

    private bool PackagesEnabled(string root)
    {
        try
        {
            return ConfigurationLoader
                .LoadFiles(lifecycle.GlobalConfigurationPath, ConfigurationPaths.ProjectPath(root))
                .Value.Architecture.Packages.Enabled;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }
}
