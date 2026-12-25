using System.Text.RegularExpressions;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm.Download;

/// <summary>A dependency that is missing and that its repository can be asked for.</summary>
/// <param name="Index">Its place in <see cref="HelmDependencyReport.Dependencies"/>.</param>
/// <param name="Locked">The version Chart.lock names, when it fits the range.</param>
internal sealed record HelmWanted(int Index, HelmDeclared Declared, string? Locked)
{
    public HelmSource Source => Declared.Source;

    public string Name => Declared.Dependency.Name;

    public string Range => Declared.Dependency.Range;
}

/// <summary>
/// Tells where a chart's dependencies stand, from the repository's files and the cache alone: it has nothing to send a
/// request with. Only <see cref="HelmChartDownloader"/> does, and only what the user asks for calls that.
/// </summary>
public sealed partial class HelmDependencyReader(HelmChartCache cache)
{
    /// <summary>The state of each dependency with the request's value files, and which hosts a download would ask.</summary>
    /// <exception cref="ArgumentException">There is no such chart.</exception>
    public HelmDependencyReport Read(
        AnalysisRepository repository,
        HelmRenderRequest request,
        CancellationToken token
    ) => Resolve(repository, request, token).Report;

    /// <summary>The request with the cached charts it needs, ready for <see cref="IHelmRenderer.RenderAsync"/>.</summary>
    /// <exception cref="ArgumentException">There is no such chart.</exception>
    public HelmRenderRequest Supply(
        AnalysisRepository repository,
        HelmRenderRequest request,
        CancellationToken token
    ) => Resolve(repository, request, token).Request;

    internal sealed record Resolution(
        HelmDependencyReport Report,
        HelmRenderRequest Request,
        IReadOnlyList<HelmWanted> Wanted
    );

    internal Resolution Resolve(AnalysisRepository repository, HelmRenderRequest request, CancellationToken token)
    {
        if (!repository.Files.Contains(request.Chart.Length is 0 ? "Chart.yaml" : $"{request.Chart}/Chart.yaml"))
        {
            throw new ArgumentException($"There is no chart in '{request.Chart}'.", nameof(request));
        }

        try
        {
            return Resolve(repository, request, new HelmBudget(request.Limits, token));
        }
        catch (HelmException error)
        {
            return new(new(request.Chart, []) { Failures = [error.Failure] }, request, []);
        }
    }

    private Resolution Resolve(AnalysisRepository repository, HelmRenderRequest request, HelmBudget budget)
    {
        var reader = new HelmChartReader(repository, budget);
        var declared = reader.Declared(request.Chart);
        var locks = reader.Locked(request.Chart);
        List<HelmWanted> known =
        [
            .. declared.Select(
                (one, index) =>
                    new HelmWanted(
                        index,
                        one,
                        locks[one.Dependency.Name]
                            .FirstOrDefault(version => HelmVersionRange.Fits(one.Dependency.Range, version))
                    )
            ),
        ];
        var supplied = request with
        {
            Archives =
            [
                .. request.Archives,
                .. known
                    .Where(one => Obstacle(one.Declared) is null)
                    .Select(one => cache.Find(one.Source, one.Name, one.Range, one.Locked))
                    .OfType<HelmCachedChart>()
                    .DistinctBy(chart => chart.Digest)
                    .Select(chart => chart.Archive),
            ],
        };

        // the chart's own dependencies come first, in the order it declares them
        reader = new(repository, budget);
        var prepared = HelmValues.Prepare(repository, reader, supplied, budget);
        List<HelmDependency> dependencies =
        [
            .. prepared.Dependencies.Select((one, index) => index < known.Count ? Own(one, known[index]) : Nested(one)),
        ];
        List<HelmWanted> wanted =
        [
            .. known.Where(one => dependencies[one.Index] is { State: HelmDependencyStates.Missing, Problem: null }),
        ];
        return new(
            new(request.Chart, dependencies)
            {
                Downloads =
                [
                    .. wanted
                        .GroupBy(one => one.Source.Host!, StringComparer.OrdinalIgnoreCase)
                        .Select(group => new HelmDownloadHost(
                            group.Key,
                            [.. group.Select(one => one.Name).Distinct(StringComparer.Ordinal)]
                        )),
                ],
                Failures = reader.Failures,
            },
            supplied,
            wanted
        );
    }

    private static HelmDependency Own(HelmDependency dependency, HelmWanted known) =>
        dependency with
        {
            Version = dependency.Version ?? known.Locked,
            Locked = known.Locked is not null,
            Problem = dependency.State switch
            {
                HelmDependencyStates.Missing => Obstacle(known.Declared),
                HelmDependencyStates.WrongVersion => new(
                    "wrong-version",
                    $"charts/ has {dependency.Version}, which is outside the range; what is in charts/ is used before a "
                        + "download",
                    "run helm dependency update, or remove it from charts/"
                ),
                _ => null,
            },
        };

    /// <summary>Helm looks no further than the chart's own dependencies either: a package brings its own along.</summary>
    private static HelmDependency Nested(HelmDependency dependency) =>
        dependency.State is HelmDependencyStates.Missing
            ? dependency with
            {
                Problem = new(
                    "nested",
                    $"{dependency.Parent} declares it but does not contain it, and helm does not fetch the "
                        + "dependencies of a dependency",
                    $"publish that chart with its dependencies packed, or declare {dependency.Name} in this chart"
                ),
            }
            : dependency;

    /// <summary>Why a dependency is never asked for; null when it can be.</summary>
    private static HelmDependencyProblem? Obstacle(HelmDeclared declared)
    {
        if (declared.Source.Problem is { } problem)
        {
            return problem;
        }

        if (!ChartName().IsMatch(declared.Dependency.Name))
        {
            return new(
                "version",
                "Chart.yaml gives it a name that no chart can have",
                "correct its name in Chart.yaml"
            );
        }

        return HelmVersionRange.Parse(declared.Dependency.Range) is null
            ? new(
                "version",
                "Chart.yaml gives it no version range that can be read",
                "give it one in Chart.yaml, such as ~1.4.0"
            )
            : null;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,249}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChartName();
}
