using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Argo;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.Kubernetes;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// A chart in one environment, ready to be answered and kept: what it deploys, and the YAML of each resource apart. The
/// values of Secrets are not in it.
/// </summary>
public sealed class HelmRendered
{
    /// <summary>The longest YAML of one resource that is answered; the largest definitions have about 1 MB.</summary>
    private const int MostYaml = 4 * 1024 * 1024;

    internal HelmRendered(HelmDeployment deployment, KubernetesSet set)
    {
        (Deployment, Set) = (deployment, set);
        Size = 1_000L * set.Resources.Count + set.Yaml.Values.Sum(text => (long)text.Length);
    }

    public HelmDeployment Deployment { get; }

    /// <summary>About the memory it takes.</summary>
    public long Size { get; }

    internal KubernetesSet Set { get; }

    /// <summary>One declared resource with its YAML; null when there is none with that id.</summary>
    public HelmResourceText? Resource(string id)
    {
        if (!Set.Yaml.TryGetValue(id, out var yaml))
        {
            return null;
        }

        // cut between characters, not inside one
        var length = Math.Min(yaml.Length, MostYaml);
        while (length < yaml.Length && length > 0 && (yaml[length] & 0xC0) is 0x80)
        {
            length--;
        }

        return new(Deployment.Resources.First(one => one.Id == id), Encoding.UTF8.GetString(yaml, 0, length))
        {
            Cut = length < yaml.Length,
        };
    }

    public static HelmComparison Compare(HelmRendered from, HelmRendered to, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        var (changes, same, secrets) = KubernetesComparer.Compare(from.Set, to.Set, token);
        return new(from.Deployment.Chart, from.Deployment.Environment.Id, to.Deployment.Environment.Id)
        {
            Changes = changes,
            Same = same,
            Secrets = secrets,
            Incomplete = from.Incomplete || to.Incomplete,
        };
    }

    /// <summary>
    /// Whether something is missing (a failed template, a missing dependency, a limit), so that a resource that is not
    /// there may only be unknown.
    /// </summary>
    internal bool Incomplete =>
        Deployment.Cut
        || Deployment.Failures.Count > 0
        || Deployment.Dependencies.Any(dependency => dependency.State is HelmDependencyStates.Missing);
}

/// <summary>
/// Finds the environments of a repository's charts, and reads what a chart deploys in one: it takes the cached
/// dependencies, renders, and turns the result into resources and links. It sends no request and writes nothing.
/// </summary>
public sealed partial class HelmDeploymentReader(IHelmRenderer renderer, HelmChartCache cache)
{
    private const string Namespace = "default";

    /// <summary>Failures and notes answered; the first ones say enough.</summary>
    private const int MostProblems = 200;

    /// <summary>What the repository deploys: its charts, applications and folders of plain manifests.</summary>
    public HelmChartList Charts(AnalysisRepository repository, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return new([
            .. renderer
                .Charts(repository)
                .Select(chart => new HelmChartView(
                    chart,
                    HelmEnvironments.Find(repository, chart, new HelmBudget(new(), token))
                )),
        ])
        {
            Applications = [.. ArgoReader.Read(repository, new HelmBudget(new(), token)).Select(one => one.View)],
            Manifests =
            [
                .. repository
                    .Manifests.Manifests.GroupBy(file => file.Folder, StringComparer.Ordinal)
                    .OrderBy(folder => folder.Key, StringComparer.Ordinal)
                    .Select(folder => new ManifestFolder(
                        folder.Key,
                        folder.Count(),
                        folder.Sum(file => file.Documents)
                    )),
            ],
        };
    }

    /// <param name="repository">The repository the chart is in.</param>
    /// <param name="chart">The chart's folder.</param>
    /// <param name="environment">The id of one of its environments; empty for its defaults.</param>
    /// <param name="token">Ends the render.</param>
    /// <exception cref="ArgumentException">There is no such chart, or it has no such environment.</exception>
    public async Task<HelmRendered> ReadAsync(
        AnalysisRepository repository,
        string chart,
        string environment,
        CancellationToken token
    )
    {
        ArgumentNullException.ThrowIfNull(repository);
        var info =
            renderer.Charts(repository).FirstOrDefault(one => one.Path == chart)
            ?? throw new ArgumentException($"There is no chart in '{chart}'.", nameof(chart));
        var wanted = environment.Length is 0 ? HelmEnvironments.Default : environment;
        var found =
            HelmEnvironments
                .Find(repository, info, new HelmBudget(new(), token))
                .FirstOrDefault(one => one.Id == wanted)
            ?? throw new ArgumentException(
                $"The chart in '{chart}' has no environment '{wanted}'.",
                nameof(environment)
            );
        return await RenderAsync(repository, info, found, new(), token).ConfigureAwait(false);
    }

    /// <summary>One environment of a chart that <see cref="HelmEnvironments.Find"/> gave.</summary>
    internal async Task<HelmRendered> RenderAsync(
        AnalysisRepository repository,
        HelmChartInfo info,
        HelmEnvironment environment,
        HelmLimits limits,
        CancellationToken token
    )
    {
        var (chart, release) = (info.Path, Release(info.Name));
        var dependencies = new HelmDependencyReader(cache).Resolve(
            repository,
            new(chart)
            {
                ValueFiles = environment.ValueFiles,
                ReleaseName = release,
                Namespace = Namespace,
                Limits = limits,
            },
            token
        );
        var rendered = await renderer.RenderAsync(repository, dependencies.Request, token).ConfigureAwait(false);
        var set = KubernetesReader.Read(
            rendered.Manifests.Select(one => new KubernetesDocument(one.Template, one.Text)),
            Namespace,
            null,
            token
        );
        set = Located(set, repository, chart);
        List<HelmFailure> failures =
        [
            .. rendered.Failures.Concat(dependencies.Report.Failures).Concat(set.Failures).Distinct(),
        ];
        return new(
            new(chart, environment)
            {
                Release = release,
                Namespace = set.Namespace,
                Resources = set.Resources,
                Links = set.Links,
                Cut = set.Cut,
                Dependencies = dependencies.Report.Dependencies,
                Downloads = dependencies.Report.Downloads,
                Failures = Failures(failures),
                Notes = Notes(rendered.Notes),
            },
            set
        );
    }

    private static List<T> Bounded<T>(List<T> all, Func<int, T> rest) =>
        all.Count > MostProblems ? [.. all.Take(MostProblems), rest(all.Count - MostProblems)] : all;

    /// <summary>Adds where in the repository each template is, when it is there and not in a packed dependency.</summary>
    private static KubernetesSet Located(KubernetesSet set, AnalysisRepository repository, string chart)
    {
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        var prefix = chart.Length is 0 ? "" : chart + "/";
        return set with
        {
            Resources =
            [
                .. set.Resources.Select(one =>
                    one.File.Length > 0 && files.Contains(prefix + one.File)
                        ? one with
                        {
                            Path = prefix + one.File,
                        }
                        : one
                ),
            ],
        };
    }

    /// <summary>
    /// The chart's name as a release's: nobody knows the real one, and with this one names look as they usually do.
    /// </summary>
    [SuppressMessage(
        "Globalization",
        "CA1308:Normalize strings to uppercase",
        Justification = "Kubernetes takes names in lower case only."
    )]
    internal static string Release(string chart)
    {
        const int Most = 53;
        var name = NoName().Replace(chart.ToLowerInvariant(), "-").Trim('-');
        name = name.Length > Most ? name[..Most].TrimEnd('-') : name;
        return name.Length > 0 ? name : "release-name";
    }

    [GeneratedRegex("[^a-z0-9-]+", RegexOptions.CultureInvariant)]
    private static partial Regex NoName();
}
