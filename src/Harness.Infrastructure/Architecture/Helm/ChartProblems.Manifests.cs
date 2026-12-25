using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Argo;
using Harness.Infrastructure.Architecture.Kubernetes;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>The same rules for plain manifests and applications of Argo CD (TASK-0308).</summary>
public sealed partial class ChartProblems
{
    /// <summary>The kind for an application whose chart has no fixed version.</summary>
    public const string Revision = "application-revision";

    /// <summary>What an operator turns into a Secret: the values in it are encrypted, or names.</summary>
    private static readonly HashSet<string> Encrypted = new(
        ["SealedSecret", "ExternalSecret", "ClusterExternalSecret", "CustomResourceDefinition"],
        StringComparer.Ordinal
    );

    /// <summary>The manifests of one folder.</summary>
    /// <param name="Whole">Whether all of it was read and nothing changes it on its way to the cluster.</param>
    /// <param name="Plain">Keys with what looks like a credential: the file, the resource and the key.</param>
    private sealed record Folder(
        string Path,
        KubernetesSet Set,
        bool Whole,
        IReadOnlyList<(string File, string Kind, string Name, string Key)> Plain
    );

    private List<Folder> Manifests(AnalysisRepository repository, CancellationToken token)
    {
        List<Folder> folders = [];
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        foreach (var group in repository.Manifests.Manifests.GroupBy(file => file.Folder, StringComparer.Ordinal))
        {
            var budget = new HelmBudget(Limits(), token);
            List<HelmFailure> failures = [];
            List<KubernetesDocument> documents;
            try
            {
                documents =
                [
                    .. HelmDeploymentReader.Documents(
                        repository,
                        group.Select(file => file.Path),
                        ManifestIndex.IsManifest,
                        failures,
                        budget
                    ),
                ];
            }
            catch (HelmException)
            {
                continue;
            }

            var set = KubernetesReader.Read(documents, "default", new() { Work = Limits() }, token);
            folders.Add(
                new(
                    group.Key,
                    set,
                    failures.Count is 0 && set.Failures.Count is 0 && !set.Cut && !Kustomized(files, group.Key),
                    On(settings.Credential) ? [.. documents.SelectMany(one => Credentials(one, budget))] : []
                )
            );
        }

        return folders;
    }

    /// <summary>A kustomization here or above can add and rename resources.</summary>
    private static bool Kustomized(HashSet<string> files, string folder)
    {
        while (true)
        {
            var prefix = folder.Length > 0 ? folder + "/" : "";
            if (
                files.Contains(prefix + "kustomization.yaml")
                || files.Contains(prefix + "kustomization.yml")
                || files.Contains(prefix + "Kustomization")
            )
            {
                return true;
            }

            if (folder.Length is 0)
            {
                return false;
            }

            folder = ManifestIndex.FolderOf(folder);
        }
    }

    private static IEnumerable<(string File, string Kind, string Name, string Key)> Credentials(
        KubernetesDocument document,
        HelmBudget budget
    )
    {
        // an example says how a Secret looks, and is not one
        if (Example().IsMatch(document.File))
        {
            return [];
        }

        try
        {
            if (
                HelmYamlReader.Read(document.Text, budget) is not Table table
                || table.ContainsKey("sops")
                || Encrypted.Contains(table.Text("kind"))
            )
            {
                return [];
            }

            var keys = KubernetesSecrets.Is(table) ? PlainCredentials.InSecret(table) : PlainCredentials.Keys(table);
            return [.. keys.Select(key => (document.File, table.Text("kind"), table.Text("metadata", "name"), key))];
        }
        catch (HelmException)
        {
            return [];
        }
    }

    private IReadOnlyList<ArgoDeclared> Applications(AnalysisRepository repository, CancellationToken token)
    {
        try
        {
            return ArgoReader.Read(repository, new HelmBudget(Limits(), token));
        }
        catch (HelmException)
        {
            return [];
        }
    }

    private IEnumerable<ArchitectureFinding> Credentials(IEnumerable<Folder> folders) =>
        folders
            .SelectMany(one => one.Plain)
            .GroupBy(one => (one.File, one.Kind, one.Name))
            .Select(group =>
                Written(group.Key.File, group.Key.Kind, group.Key.Name, [.. group.Select(one => one.Key).Distinct()])
            );

    private IEnumerable<ArchitectureFinding> Credentials(IEnumerable<ArgoDeclared> applications)
    {
        if (!On(settings.Credential))
        {
            yield break;
        }

        foreach (var one in applications.Where(one => !Example().IsMatch(one.View.File)))
        {
            SortedSet<string> keys = new(PlainCredentials.Keys(one.Document), StringComparer.Ordinal);
            foreach (var source in one.Sources)
            {
                if (source.At("helm", "values") is string { Length: > 0 } text)
                {
                    keys.UnionWith(Inline(text).Select(key => "values." + key));
                }
            }

            if (keys.Count > 0)
            {
                yield return Written(one.View.File, one.View.Kind, one.View.Name, [.. keys]);
            }
        }
    }

    private static IReadOnlyList<string> Inline(string values)
    {
        try
        {
            return PlainCredentials.Keys(
                HelmYamlReader.Table(
                    Encoding.UTF8.GetBytes(values),
                    new(new() { Time = TimeSpan.FromSeconds(2) }, CancellationToken.None)
                )
            );
        }
        catch (HelmException)
        {
            return [];
        }
    }

    private ArchitectureFinding Written(string file, string kind, string name, List<string> keys) =>
        In(Credential, settings.Credential, file, $"#{Named(kind)}/{Named(name)}") with
        {
            Title =
                $"{Named(kind)} {Named(name)}: "
                + (
                    keys is [var only]
                        ? $"{only} looks like a plain credential"
                        : $"{Number(keys.Count)} values look like plain credentials"
                ),
            Why =
                "Everyone who can read the repository, its clones and its history can read it; base64 hides nothing. "
                + "harness keeps and shows only the key.",
            Fix =
                "Replace the credential where it is used, since Git's history keeps this one, and take the new one from a "
                + "Secret that is not in Git as plain text (External Secrets, Sealed Secrets, SOPS).",
            // without the line: a place opens as a piece of the file
            Evidence = Bounded([.. keys.Select(key => $"{file} ({Label(key)})")]),
            Measure = keys.Count,
            Basis = "heuristic",
            Confidence = 0.7,
        };

    /// <summary>
    /// Charts of a registry whose version can become another one without a commit. A branch of Git is not one of them:
    /// that an application follows a branch is how Argo CD is used.
    /// </summary>
    private IEnumerable<ArchitectureFinding> Revisions(IEnumerable<ArgoDeclared> applications)
    {
        if (!On(settings.Revision))
        {
            yield break;
        }

        foreach (var one in applications.Select(one => one.View))
        {
            foreach (
                var source in one
                    .Sources.Where(source => source.Kind is ArgoSourceKinds.Chart && Floats(source.Revision))
                    .DistinctBy(source => source.Chart)
            )
            {
                var chart = Named(source.Chart ?? "");
                yield return In(Revision, settings.Revision, one.File, $"#{Named(one.Name)}|{chart}") with
                {
                    Title =
                        $"{one.Kind} {Named(one.Name)}: the version of the chart {chart} is not fixed "
                        + (source.Revision.Length > 0 ? $"({Label(source.Revision)})" : "(it names none)"),
                    Why =
                        "Argo CD takes the newest version that fits, so a new release of the chart reaches the cluster "
                        + "without a commit, and the same commit can deploy something else tomorrow.",
                    Fix = "Give targetRevision one exact version, and let a bot such as Renovate propose new ones.",
                    Evidence =
                    [
                        $"{one.File} ({chart} {(source.Revision.Length > 0 ? Label(source.Revision) : "without targetRevision")})",
                    ],
                    Measure = 1,
                };
            }
        }
    }

    /// <summary>A range, or nothing; what is no version of a chart at all, or filled in later, is only unknown.</summary>
    private static bool Floats(string revision) =>
        revision.Trim() is "" or "latest" or "HEAD"
        || (!Exact().IsMatch(revision) && HelmVersionRange.Parse(revision) is not null);

    private IEnumerable<ArchitectureFinding> Workloads(Folder folder)
    {
        foreach (
            var group in folder
                .Set.Problems.Where(one => one.Kind is not KubernetesProblems.Reference && On(Level(one.Kind)))
                .GroupBy(one => (one.Kind, one.Resource.File, Workload: one.Resource.Kind))
        )
        {
            var (kind, file, workload) = group.Key;
            var names = group.Select(one => one.Resource).DistinctBy(one => one.Id).ToList();
            var details = group.Select(one => one.Detail).Distinct(StringComparer.Ordinal).ToList();
            yield return In(kind, Level(kind), file, "#" + workload) with
            {
                Title =
                    (
                        names is [var one]
                            ? $"{one.Kind} {Named(one.Name)}"
                            : $"{Number(names.Count)} {workload}s in {file}"
                    )
                    + ": "
                    + Problem(kind, details),
                Why = Why(kind),
                Fix = Fix(kind),
                Evidence = Bounded([
                    .. group
                        .GroupBy(item => (item.Resource.Id, item.Detail))
                        .Select(item =>
                            $"{file} ({Label(Workload(item.First(), item.Select(part => part.Container)) + ": " + item.Key.Detail)})"
                        )
                        .Distinct(StringComparer.Ordinal),
                ]),
                Measure = names.Count,
            };
        }
    }

    /// <summary>
    /// References to what is nowhere in the repository, and only where the folder can be expected to have it: it was
    /// read as a whole, it declares others of that kind in the same namespace, and no application brings something into
    /// that namespace from elsewhere.
    /// </summary>
    private IEnumerable<ArchitectureFinding> References(
        List<Folder> folders,
        IReadOnlyList<ArgoDeclared> applications,
        HashSet<(string Kind, string Name)> declared
    )
    {
        if (!On(settings.Reference))
        {
            yield break;
        }

        var known = folders
            .SelectMany(folder => folder.Set.Resources)
            .Where(one => one.Origin is not KubernetesOrigins.External)
            .Select(one => (one.Kind, one.Name))
            .ToHashSet();
        known.UnionWith(declared);
        var elsewhere = applications
            .Where(one => one.Set || one.View.Sources.Any(source => source.Kind is not ArgoSourceKinds.Local))
            .Select(one => one.View.Namespace)
            .ToHashSet(StringComparer.Ordinal);
        // one that names no namespace can bring something into any
        foreach (var set in folders.Where(one => one.Whole && !elsewhere.Contains("")).Select(one => one.Set))
        {
            var problems = set.Problems.Where(one =>
                one is { Kind: KubernetesProblems.Reference, Target: { Kind: not "ServiceAccount" } target }
                && !known.Contains((target.Kind, target.Name))
                && !elsewhere.Contains(target.Namespace ?? "")
                && set.Resources.Any(other =>
                    other.Origin is not KubernetesOrigins.External
                    && other.Namespace == target.Namespace
                    && (target.Kind is "Pod" ? other.Group is KubernetesGroups.Workload : other.Kind == target.Kind)
                )
            );
            foreach (
                var group in problems.GroupBy(one =>
                    (one.Resource.Id, one.Link, one.Target!.Kind, Name: one.Target.Kind is "Pod" ? "" : one.Target.Name)
                )
            )
            {
                var problem = group.First();
                var file = problem.Resource.File;
                yield return In(KubernetesProblems.Reference, settings.Reference, file, "") with
                {
                    Key = ArchitectureAnalyzer.Key(
                        KubernetesProblems.Reference,
                        file + "#" + group.Key.Id,
                        group.Key.Link,
                        group.Key.Kind + (group.Key.Name.Length > 0 ? "/" + group.Key.Name : "")
                    ),
                    Title = $"{problem.Resource.Kind} {Named(problem.Resource.Name)}: {problem.Detail}",
                    Why = Broken(problem.Link),
                    Fix =
                        "Correct the name or the labels, or add what is missing. If it is made elsewhere, mark this by design.",
                    Evidence = Bounded([
                        .. group
                            .Select(one => one.Detail)
                            .Distinct(StringComparer.Ordinal)
                            .Select(detail => $"{file} ({Label(detail)})"),
                    ]),
                    Measure = 1,
                    Basis = "heuristic",
                    Confidence = 0.8,
                };
            }
        }
    }

    /// <summary>A finding of a file that belongs to no chart.</summary>
    private static ArchitectureFinding In(string kind, string level, string file, string part) =>
        new()
        {
            Kind = kind,
            Level = level,
            Key = ArchitectureAnalyzer.Key(kind, file + part),
            Project = ManifestIndex.FolderOf(file) is { Length: > 0 } folder ? folder : ".",
            Basis = "fact",
            Source = ArchitectureAnalyzer.Harness(Tool),
        };

    [GeneratedRegex(
        @"[._-](?:example|sample|template|tmpl|dist)\.ya?ml\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Example();
}
