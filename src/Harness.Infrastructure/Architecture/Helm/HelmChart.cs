using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// A chart in memory, with the charts of its <c>charts/</c> folder. Nothing of it refers to the disk, so whatever
/// renders it can reach only what was loaded.
/// </summary>
internal sealed record HelmChart
{
    /// <summary>Its name, or the alias it is used under.</summary>
    public required string Name { get; init; }

    public required string Version { get; init; }

    /// <summary>The whole <c>Chart.yaml</c>.</summary>
    public required Dictionary<string, object?> Metadata { get; init; }

    /// <summary>Its own <c>values.yaml</c>.</summary>
    public Dictionary<string, object?> Defaults { get; init; } = new(StringComparer.Ordinal);

    public IReadOnlyList<HelmDeclared> Declared { get; init; } = [];

    /// <summary>The files under <c>templates/</c>, by their path in the chart.</summary>
    public SortedDictionary<string, byte[]> Templates { get; init; } = new(StringComparer.Ordinal);

    /// <summary>What <c>.Files</c> offers: everything but templates, values, <c>Chart.yaml</c> and subcharts.</summary>
    public SortedDictionary<string, byte[]> Files { get; init; } = new(StringComparer.Ordinal);

    public IReadOnlyList<HelmChart> Subcharts { get; init; } = [];

    /// <summary>It came with the request, not from the repository.</summary>
    public bool Supplied { get; init; }

    public bool Library => Metadata.GetValueOrDefault("type") is "library";
}

/// <summary>A dependency as a chart declares it, with the values it takes over from it (<c>import-values</c>).</summary>
internal sealed record HelmDeclared(HelmDependency Dependency, HelmSource Source, IReadOnlyList<HelmImport> Imports)
{
    /// <summary>What it is called in values and paths.</summary>
    public string Key => Dependency.Alias ?? Dependency.Name;

    /// <summary>The chart that answers the declaration: by name and range, as Helm looks it up.</summary>
    public HelmChart? Find(IEnumerable<HelmChart> charts) =>
        charts.FirstOrDefault(chart =>
            chart.Name.Equals(Dependency.Name, StringComparison.Ordinal)
            && HelmVersionRange.Fits(Dependency.Range, chart.Version)
        );

    /// <summary>The dependency with its state, going by the charts that are there.</summary>
    public HelmDependency Stand(IReadOnlyList<HelmChart> charts, string parent)
    {
        var fitting = Find(charts);
        var named =
            fitting ?? charts.FirstOrDefault(chart => chart.Name.Equals(Dependency.Name, StringComparison.Ordinal));
        return Dependency with { Parent = parent, Version = named?.Version, State = State(fitting, named) };
    }

    private static string State(HelmChart? fitting, HelmChart? named) =>
        (fitting, named) switch
        {
            ({ Supplied: true }, _) => HelmDependencyStates.Cached,
            (not null, _) => HelmDependencyStates.Vendored,
            (_, not null) => HelmDependencyStates.WrongVersion,
            _ => HelmDependencyStates.Missing,
        };
}

/// <summary>Values taken from a table of a dependency into a table of its parent ("" for the top).</summary>
internal sealed record HelmImport(string Child, string Parent);
