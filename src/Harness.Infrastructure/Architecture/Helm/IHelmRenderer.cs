using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>What to render a chart with.</summary>
/// <param name="Chart">The chart's folder relative to the repository (<see cref="HelmChartInfo.Path"/>).</param>
public sealed record HelmRenderRequest(string Chart)
{
    /// <summary>Value files relative to the repository, applied over the chart's <c>values.yaml</c> in this order.</summary>
    public IReadOnlyList<string> ValueFiles { get; init; } = [];

    public string ReleaseName { get; init; } = "release-name";

    public string Namespace { get; init; } = "default";

    /// <summary>
    /// Packed charts (<c>.tgz</c>) to use as if they were in the chart's <c>charts/</c> folder, for dependencies that
    /// are kept outside the repository (<see cref="Download.HelmDependencyReader.Supply"/> gives the cached ones).
    /// One in the folder wins.
    /// </summary>
    public IReadOnlyList<byte[]> Archives { get; init; } = [];

    public HelmLimits Limits { get; init; } = new();

    /// <summary>Values put over those of <see cref="ValueFiles"/>, in this order.</summary>
    internal IReadOnlyList<HelmLayer> Layers { get; init; } = [];

    /// <summary>
    /// A chart that is not in the repository but in a registry, as an application names it; then <see cref="Chart"/> is
    /// its name.
    /// </summary>
    internal HelmDeclared? Remote { get; init; }

    /// <summary>The packed chart of <see cref="Remote"/>, once it is there.</summary>
    internal byte[]? Packed { get; init; }
}

/// <summary>What one render may use; a chart is untrusted data and may be written to never end.</summary>
public sealed record HelmLimits
{
    public TimeSpan Time { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>What <see cref="Time"/> is measured with.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Characters of all rendered manifests together.</summary>
    public int Output { get; init; } = 16 * 1024 * 1024;

    /// <summary>Characters and values produced on the way, which bounds the memory a render takes.</summary>
    public long Work { get; init; } = 128 * 1024 * 1024;

    /// <summary>Templates included in one another, as Helm.</summary>
    public int Depth { get; init; } = 1000;

    /// <summary>Bytes of one file, as Helm, which refuses a chart with a larger one.</summary>
    public int FileBytes { get; init; } = 5 * 1024 * 1024;

    /// <summary>Bytes of all files read for the chart, packed dependencies unpacked.</summary>
    public long ChartBytes { get; init; } = 100 * 1024 * 1024;

    /// <summary>Files in a chart with its dependencies.</summary>
    public int Files { get; init; } = 10_000;
}

/// <summary>Finds a repository's Helm charts and renders them without <c>helm</c>, a cluster or the network.</summary>
public interface IHelmRenderer
{
    /// <summary>The repository's charts, in path order; not those in another chart's <c>charts/</c> folder.</summary>
    IReadOnlyList<HelmChartInfo> Charts(AnalysisRepository repository);

    /// <summary>
    /// Renders one chart; a template that fails is reported and the others are still returned. Throws only for a
    /// chart that is not there and for a cancelled token.
    /// </summary>
    Task<HelmRenderResult> RenderAsync(
        AnalysisRepository repository,
        HelmRenderRequest request,
        CancellationToken token
    );
}
