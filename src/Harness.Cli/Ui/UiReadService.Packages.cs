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
    /// Newer stable versions and known vulnerabilities of the NuGet packages named in ?packages=name@version,… from
    /// the sources the project's NuGet configuration resolves to (TASK-0141). The Architecture views ask for it after
    /// they have drawn, so they never wait for a package source; the answer is keyed by lower-case name@version, and
    /// sources that cannot be read become notes. HARNESS_NUGET_OFFLINE answers from the cache alone.
    /// </summary>
    private async Task<JsonNode?> PackagesAsync(JsonObject project, UiReadRequest request, CancellationToken token)
    {
        var root = UiProjectCatalog.Text(project, "root");
        var wanted = request
            .Parameter("packages")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Split('@', 2))
            .Where(parts => parts is [{ Length: > 0 }, { Length: > 0 }])
            .Select(parts => (Name: parts[0], Version: parts[1]))
            .Take(1000)
            .ToArray();
        JsonObject result = new() { ["packages"] = new JsonObject(), ["notes"] = new JsonArray() };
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

        if (await LookupAsync(root, wanted, token) is not { } lookup)
        {
            result["notes"]!.AsArray().Add((JsonNode)NoAnswer);
            return result;
        }

        var packages = result["packages"]!.AsObject();
        foreach (var (key, status) in lookup.Packages)
        {
            packages[key] = new JsonObject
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
        }

        var notes = result["notes"]!.AsArray();
        foreach (var problem in lookup.Problems)
        {
            notes.Add(
                (JsonNode)
                    $"{problem.Source} could not be read ({problem.Kind}): no marks from it; harness doctor says more"
            );
        }

        foreach (var note in lookup.Notes)
        {
            notes.Add((JsonNode)note);
        }

        if (PackageMetadata.Offline)
        {
            notes.Add((JsonNode)OfflineNote);
        }

        return result;
    }

    private const string OfflineNote =
        "HARNESS_NUGET_OFFLINE is set: the marks come from the package cache alone, no package source is read";

    /// <summary>
    /// POST packages/task with {"packages":[name,…]} (TASK-0278): one task to update those of the named direct NuGet
    /// packages that are outdated or vulnerable, with their current and target versions and advisories in its goal,
    /// linked through their vulnerable-package and outdated-package finding keys; the packages already linked to a
    /// task are left out. It asks the same sources the packages endpoint does, which answer from the cache it filled.
    /// </summary>
    private async Task<JsonNode?> PackageTaskAsync(
        JsonObject project,
        HarnessDatabase database,
        UiWriteRequest request,
        string human,
        CancellationToken token
    )
    {
        var names = new UiWriteBody(request.Body, "packages")
            .List("packages")
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Count is 0)
        {
            throw new UiRequestException(400, "packages is empty: name the packages to update");
        }

        var id = UiProjectCatalog.Text(project, "id");
        var root = UiProjectCatalog.Text(project, "root");
        if (!PackagesEnabled(root))
        {
            throw new UiRequestException(400, "package lookups are off ([architecture.packages] enabled = false)");
        }

        var (_, current) = StructureMembers(project, id, root);
        var read = await new ArchitectureReader([current]).ProjectAsync(current, null, false, token);
        if (read.Architecture is not { Language: "dotnet" } architecture)
        {
            throw new UiRequestException(400, "no .NET project here: only NuGet packages are looked up");
        }

        var linked = PackageUpdates.Links(database, architecture.Projects, token);
        names.ExceptWith(linked.Keys);
        if (names.Count is 0)
        {
            throw new UiRequestException(
                400,
                "already a task: " + string.Join(", ", linked.Values.Select(mark => mark.TaskId).Distinct())
            );
        }

        var wanted = architecture
            .Projects.SelectMany(unit => unit.Packages)
            .Where(package =>
                names.Contains(package.Name) && NuGetVersion.InUse(package.Version, package.Unresolved) is not null
            )
            .Select(package => (package.Name, package.Version ?? ""))
            .Distinct()
            .ToArray();
        var lookup =
            await LookupAsync(root, wanted, token)
            ?? throw new UiRequestException(400, NoAnswer.Replace("no marks", "no task", StringComparison.Ordinal));
        var due = PackageUpdates.Due(architecture.Projects, lookup.Packages, names);
        if (due.Count is 0)
        {
            throw new UiRequestException(
                400,
                "nothing to update: the package sources know no newer stable version or vulnerability of "
                    + string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))
            );
        }

        var task = PackageUpdates.MakeTask(database, id, architecture.Projects, due, human, token);
        return new JsonObject
        {
            ["task"] = task,
            ["packages"] = new JsonArray([.. due.Select(update => (JsonNode)update.Name)]),
        };
    }

    private static readonly string NoAnswer =
        $"the package sources did not answer within {PackagesWait.TotalSeconds:0} s; no marks for now";

    /// <summary>
    /// The packages' versions and advisories from the project's NuGet sources (the cache alone with
    /// HARNESS_NUGET_OFFLINE); null when the sources did not answer within <see cref="PackagesWait"/>.
    /// </summary>
    private async Task<PackageLookup?> LookupAsync(
        string root,
        IEnumerable<(string Name, string Version)> wanted,
        CancellationToken token
    )
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(PackagesWait);
        try
        {
            return await PackageMetadata
                .For(lifecycle.GlobalConfigurationPath)
                .LookupAsync(
                    NuGetSettings.Load(root, lifecycle.NuGetUserFile),
                    wanted,
                    PackageMetadata.Offline ? PackageLookupMode.CacheOnly : PackageLookupMode.Network,
                    limit.Token
                );
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return null;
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
