using System.Globalization;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Argo;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.Kubernetes;

namespace Harness.Infrastructure.Architecture.Helm;

public sealed partial class HelmDeploymentReader
{
    /// <summary>What stands for the environment where there is no chart to choose one for.</summary>
    internal static readonly HelmEnvironment Alone = new(
        HelmEnvironments.Default,
        HelmEnvironments.Default,
        HelmEnvironmentKinds.Defaults
    );

    /// <summary>What an application of the repository deploys, as far as harness has it.</summary>
    /// <exception cref="ArgumentException">There is no such application.</exception>
    public Task<HelmRendered> ReadApplicationAsync(
        AnalysisRepository repository,
        string application,
        CancellationToken token
    ) => new ArgoDeployment(repository, application, token).ReadAsync(renderer, cache);

    /// <summary>
    /// The application's own document, without the values it gives and without a login; null when it cannot be read.
    /// </summary>
    /// <exception cref="ArgumentException">There is no such application.</exception>
    public static HelmResourceText? ApplicationText(
        AnalysisRepository repository,
        string application,
        CancellationToken token
    ) => new ArgoDeployment(repository, application, token).Own();

    /// <summary>Where the charts of an application and their dependencies stand; it sends no request.</summary>
    /// <exception cref="ArgumentException">There is no such application.</exception>
    public HelmDependencyReport ApplicationCharts(
        AnalysisRepository repository,
        string application,
        CancellationToken token
    ) =>
        new HelmDependencyReader(cache)
            .Resolve(repository, new ArgoDeployment(repository, application, token).Charts(), "", token)
            .Report;

    /// <summary>The plain manifests of one folder.</summary>
    /// <exception cref="ArgumentException">There are none in it.</exception>
    public static HelmRendered ReadManifests(AnalysisRepository repository, string folder, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var files = repository.Manifests.Manifests.Where(file => file.Folder == folder).ToArray();
        if (files.Length is 0)
        {
            throw new ArgumentException($"There are no manifests in '{folder}'.", nameof(folder));
        }

        var budget = new HelmBudget(new(), token);
        List<HelmFailure> failures = [];
        var set = KubernetesReader.Read(
            Documents(repository, files.Select(file => file.Path), ManifestIndex.IsManifest, failures, budget),
            Namespace,
            null,
            token
        );
        List<string> notes = [];
        if (repository.Manifests.ToolsIn(folder) is { Count: > 0 } tools)
        {
            notes.Add(
                "left out, because it configures a tool and is no resource of a cluster: "
                    + string.Join(", ", tools.Select(file => file[(file.AsSpan().LastIndexOf('/') + 1)..]))
            );
        }

        return Rendered(repository, set, new("", Alone) { Manifests = folder }, failures, notes);
    }

    /// <summary>
    /// The documents of files that are to be read as they are. A file that cannot be read is reported, and the others
    /// count.
    /// </summary>
    internal static IEnumerable<KubernetesDocument> Documents(
        AnalysisRepository repository,
        IEnumerable<string> files,
        Func<string, bool> wanted,
        List<HelmFailure> failures,
        HelmBudget budget
    )
    {
        foreach (var file in files)
        {
            string text;
            try
            {
                budget.File();
                var content = repository.ReadBytes(file, "", budget.Limits.FileBytes);
                budget.Bytes(content.Length);
                text = ManifestIndex.Text(content);
            }
            catch (HelmException error)
            {
                failures.Add(new(file, error.Kind, error.Message));
                yield break;
            }
            catch (Exception error)
                when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                failures.Add(new(file, HelmFailureKinds.Unknown, "harness cannot read the file"));
                continue;
            }

            foreach (var document in ManifestIndex.Split(text).Where(wanted))
            {
                yield return new(file, document);
            }
        }
    }

    /// <summary>What was read without a chart of its own, with its failures and notes, ready to be answered.</summary>
    internal static HelmRendered Rendered(
        AnalysisRepository repository,
        KubernetesSet set,
        HelmDeployment about,
        IEnumerable<HelmFailure> failures,
        IEnumerable<string> notes
    )
    {
        set = Located(set, repository, "");
        return new(
            about with
            {
                Namespace = set.Namespace,
                Resources = set.Resources,
                Links = set.Links,
                Cut = set.Cut,
                Failures = Failures([.. failures.Concat(set.Failures).Distinct()]),
                Notes = Notes(notes),
            },
            set
        );
    }

    private static List<HelmFailure> Failures(List<HelmFailure> all) =>
        Bounded(
            all,
            more =>
                new(
                    "",
                    HelmFailureKinds.Limit,
                    string.Create(CultureInfo.InvariantCulture, $"{more} further failures are left out")
                )
        );

    private static List<string> Notes(IEnumerable<string> notes) =>
        Bounded(
            [.. notes.Select(note => KubernetesFields.Clip(note, 500))],
            more => string.Create(CultureInfo.InvariantCulture, $"{more} further notes are left out")
        );
}
