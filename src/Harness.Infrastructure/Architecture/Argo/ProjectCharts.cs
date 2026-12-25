using System.Net;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;

namespace Harness.Infrastructure.Architecture.Argo;

/// <summary>A registered project with its charts.</summary>
/// <param name="Remotes">As <see cref="RepositoryAddress.Of"/> writes them.</param>
public sealed record ArgoProject(
    string Id,
    string Name,
    IReadOnlyList<string> Remotes,
    IReadOnlyList<HelmChartInfo> Charts
)
{
    /// <summary>Reads the remotes from the working copy's Git configuration.</summary>
    public static ArgoProject Of(string id, string name, string root, IReadOnlyList<HelmChartInfo> charts) =>
        new(id, name, RepositoryAddress.Remotes(root), charts);
}

/// <summary>
/// Tells which chart of a registered project a source of an application is. A name alone proves nothing, as anybody can
/// call a chart "gateway": a published chart counts as a project's when the name is the same and two of three things
/// agree with the project's remote and chart: the owner, the domain, the version. A Git source counts when it has the
/// address of a project's remote and the chart is at its path. Where two projects fit, there is no link.
/// </summary>
public static class ProjectCharts
{
    /// <summary>Whether a source can have a link at all, so that nobody reads projects for nothing.</summary>
    public static bool Asks(ArgoSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return source.Kind is ArgoSourceKinds.Chart || (Elsewhere(source) && source.Path is not null);
    }

    public static IReadOnlyList<ArgoProjectLink> Find(
        IReadOnlyList<ArgoApplication> applications,
        IReadOnlyList<ArgoProject> projects
    ) =>
        [
            .. applications.SelectMany(application =>
                application
                    .Sources.Select((source, index) => (source, index))
                    .Where(one => Asks(one.source))
                    .Select(one => (one.index, Found: One(one.source, projects)))
                    .Where(one => one.Found is not null)
                    .Select(one => new ArgoProjectLink(
                        application.Id,
                        one.index,
                        one.Found!.Value.Project.Id,
                        one.Found.Value.Project.Name,
                        one.Found.Value.Chart.Path
                    ))
            ),
        ];

    private static bool Elsewhere(ArgoSource source) =>
        source.Kind is ArgoSourceKinds.External || source is { Kind: ArgoSourceKinds.Local, Assumed: true };

    private static (ArgoProject Project, HelmChartInfo Chart)? One(
        ArgoSource source,
        IReadOnlyList<ArgoProject> projects
    )
    {
        var fitting = projects
            .SelectMany(project => project.Charts.Select(chart => (Project: project, Chart: chart)))
            .Where(one => source.Kind is ArgoSourceKinds.Chart ? Published(source, one) : AtPath(source, one))
            .Take(2)
            .ToArray();
        return fitting is [var single] ? single : null;
    }

    private static bool AtPath(ArgoSource source, (ArgoProject Project, HelmChartInfo Chart) one) =>
        RepositoryAddress.Of(source.Repository) is { Length: > 0 } address
        && one.Project.Remotes.Contains(address, StringComparer.Ordinal)
        && ArgoFolder.Combine("", source.Path!) == one.Chart.Path;

    private static bool Published(ArgoSource source, (ArgoProject Project, HelmChartInfo Chart) one)
    {
        var (project, chart) = one;
        if (
            chart.Name != source.Chart
            || chart.Library
            || !ChartProblems.Counts(chart.Path)
            // a chart that only wraps the published one is not it
            || chart.Dependencies.Any(dependency => dependency.Name == chart.Name)
        )
        {
            return false;
        }

        var version =
            HelmVersionRange.IsExact(source.Revision)
            && HelmVersionRange.ReadVersion(source.Revision) == HelmVersionRange.ReadVersion(chart.Version);
        var address = RepositoryAddress.Of(source.Repository + "/" + chart.Name);
        return project.Remotes.Any(remote =>
        {
            var owner = Owner(remote, address);
            var domain = Domain(remote) == Domain(address);
            return (owner && domain) || (version && (owner || domain));
        });
    }

    /// <summary>
    /// Whether the group or user of the remote is a part of the registry's path, or the name of its site
    /// (<c>owner.github.io</c>).
    /// </summary>
    private static bool Owner(string remote, string address)
    {
        if (remote.Split('/') is not [_, var owner, _, ..])
        {
            return false;
        }

        var parts = address.Split('/');
        return parts.Skip(1).SkipLast(1).Contains(owner, StringComparer.Ordinal) || parts[0].Split('.')[0] == owner;
    }

    /// <summary>The last two names of a host: git.example.org and registry.example.org are of one domain.</summary>
    private static string Domain(string address)
    {
        var host = address.Split('/')[0];
        return IPAddress.TryParse(host, out _) ? host : string.Join('.', host.Split('.').TakeLast(2));
    }
}
