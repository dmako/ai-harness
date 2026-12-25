using System.Globalization;
using Harness.Ui.Api;

namespace Harness.Ui.ViewModels;

public sealed partial class DeploymentSection
{
    /// <summary>What is missing, what failed and what harness assumed: a thin graph must not look like a whole one.</summary>
    private void Explain(Deployment? deployment, bool fresh)
    {
        var chart = _charts.FirstOrDefault(one => one.Chart.Path == _choice.Chart)?.Chart;
        var dependencies = deployment?.Dependencies ?? [];
        var missing = dependencies.Count(one => one.State is "missing");
        var lacking = dependencies.Where(one => one.Problem is not null || one.State is "missing" or "wrong-version");
        Dependencies.Show([.. lacking.Select(RowOf)], fresh);
        var kind = _choice.From.Kind;
        var asks = kind is DeployedKind.Application ? "this application" : "this one";
        DependenciesHead = missing switch
        {
            0 => $"Charts {asks} needs are not as it asks for them",
            1 => $"A chart {asks} needs is not here, so what it would add is not drawn",
            _ => $"{missing} charts {asks} needs are not here, so what they would add is not drawn",
        };
        HasDownload = deployment?.Downloads.Count > 0;
        var failures = deployment?.Failures ?? [];
        Failures.Show(
            [
                .. failures
                    .OrderBy(one => Order(one.Kind))
                    .Select(one => new FailureRow(Lead(one.Kind, kind), one.File, one.Reason)),
            ],
            fresh
        );
        FailuresHead =
            $"{Shell.Plural(failures.Count, "file")} could not be {(kind is DeployedKind.Manifests ? "read" : "rendered")}, so the graph may lack what {(failures.Count is 1 ? "it declares" : "they declare")}";
        var cut = deployment is { Cut: true }
            ? new[] { "There are more resources or links than harness lists; the rest is left out." }
            : [];
        Notes.Show([.. cut, .. deployment?.Notes ?? []], fresh);
        Empty = deployment is { Resources.Count: 0 } ? EmptyReason(kind, chart, missing, failures) : null;
        Summary = deployment is null || chart is { Library: true } ? "" : SummaryOf(kind, deployment);
    }

    private NeededChartRow RowOf(HelmDependency one)
    {
        var failed = one.Problem is null ? _refused.GetValueOrDefault(KeyOf(one)) : null;
        var problem = one.Problem ?? failed;
        var name = one.Alias is { Length: > 0 } alias && alias != one.Name ? $"{one.Name} (as {alias})" : one.Name;
        var by = one.Parent.Length > 0 ? $", needed by {one.Parent}" : "";
        var from = one.Host is { Length: > 0 } host ? $", from {host}" : "";
        var state = one.State switch
        {
            "missing" => "missing" + from + by,
            "wrong-version" =>
                $"version {one.Version} is in the chart, outside what it asks for; used all the same, as Helm does{by}",
            var other => other + by,
        };
        return new(
            $"{name} {one.Range}".TrimEnd(),
            state,
            failed is not null ? "The download failed: " + failed.Reason : problem?.Reason,
            problem?.Fix
        );
    }

    private static string KeyOf(HelmDependency one) => $"{one.Parent}\n{one.Name}\n{one.Alias}";

    /// <summary>The chart's own errors first: they are what someone can fix in the repository.</summary>
    private static int Order(string kind) =>
        kind switch
        {
            "chart" => 0,
            "dependency" => 1,
            "unsupported" => 2,
            "limit" => 3,
            _ => 4,
        };

    private static string Lead(string kind, DeployedKind of) =>
        kind switch
        {
            not "limit" when of is DeployedKind.Manifests => "Harness cannot read this file",
            "chart" when of is DeployedKind.Application => "What the application names stops here",
            "chart" => "The chart stops here",
            "dependency" => "Needs a chart that is not here",
            "unsupported" => "Harness's renderer cannot do this yet; the chart may be fine",
            "limit" => "Harness stopped at one of its own limits",
            _ => "Harness could not render this",
        };

    private string EmptyReason(DeployedKind kind, HelmChart? chart, int missing, IReadOnlyList<HelmFailure> failures)
    {
        if (kind is DeployedKind.Manifests)
        {
            return failures.Count > 0
                ? "Nothing to draw: the files could not be read, as listed above."
                : "Nothing to draw: the files of this folder declare no resource.";
        }
        if (kind is DeployedKind.Application && _applications.FirstOrDefault(IsChosen) is { } application)
        {
            return application switch
            {
                { IsSet: true } =>
                    "Nothing to draw: an ApplicationSet makes its applications in the cluster, and harness only lists it.",
                _ when missing > 0 =>
                    "Nothing to draw yet: the chart this application installs is not on this machine.",
                _ when failures.Count > 0 => "Nothing to draw: the files failed, as listed above.",
                _ when application.Sources.All(one => one.Kind is "external" or "values") =>
                    "Nothing to draw: what it deploys is not in this repository, and harness does not fetch it.",
                _ => "Nothing to draw: what it deploys declares no resource.",
            };
        }
        if (chart is { Error: { } error })
        {
            return "The chart's Chart.yaml cannot be read: " + error;
        }
        if (chart is { Library: true })
        {
            return "This is a library chart: it offers templates to other charts and deploys nothing itself.";
        }
        if (missing > 0 && failures.Count > 0)
        {
            return "Nothing to draw yet: a chart this one needs is missing, and its templates failed without it.";
        }
        if (missing > 0)
        {
            return "Nothing to draw yet: what this environment deploys comes from a chart that is missing.";
        }
        return failures.Count > 0
            ? "Nothing to draw: the templates failed, as listed above."
            : "The chart renders no resource with these values. A tool that deploys it may switch more on.";
    }

    private static string SummaryOf(DeployedKind kind, Deployment deployment)
    {
        var declared = deployment.Resources.Count(one => one.Origin is "declared");
        var resources = Shell.Plural(declared, "resource");
        var parts = new List<string>
        {
            kind switch
            {
                DeployedKind.Manifests => $"{resources}, as the files declare them.",
                DeployedKind.Application when declared is 0 => "",
                DeployedKind.Application =>
                    $"{resources}, in namespace “{deployment.Namespace}” where they name none, with the values the application gives.",
                _ =>
                    $"{resources}, rendered as release “{deployment.Release}” in namespace “{deployment.Namespace}”: harness assumes these two, as only the real installation names them.",
            },
        };
        var here = deployment.Dependencies.Count(one => one.State is "vendored");
        var cached = deployment.Dependencies.Count(one => one.State is "cached");
        var off = deployment.Dependencies.Count(one => one.State is "disabled");
        var states = new[]
        {
            here > 0 ? $"{here.ToString(CultureInfo.InvariantCulture)} in the repository" : "",
            cached > 0 ? $"{cached.ToString(CultureInfo.InvariantCulture)} downloaded" : "",
            off > 0 ? $"{off.ToString(CultureInfo.InvariantCulture)} switched off here" : "",
        }
            .Where(part => part.Length > 0)
            .ToArray();
        if (states.Length > 0)
        {
            parts.Add($"Charts it needs: {string.Join(", ", states)}.");
        }
        return string.Join(' ', parts.Where(part => part.Length > 0));
    }

    private void Differ(DeploymentComparison? comparison)
    {
        if (comparison is null)
        {
            (Differences, Incomplete, Uncompared) = (null, null, null);
            return;
        }
        int Count(string state) => comparison.Changes.Count(one => one.State == state);
        var other = Compare?.Name;
        Differences =
            $"Against {other}: {Count("added")} added (only here), {Count("removed")} removed (only in {other}), {Count("changed")} changed, {comparison.Same} the same.";
        Incomplete = comparison.Incomplete
            ? "Some of this may be no real difference: in one of the two a file could not be rendered, a chart is missing or a limit was reached."
            : null;
        var secrets = comparison.Secrets.Select(id => id[(id.IndexOf('/', StringComparison.Ordinal) + 1)..]).ToArray();
        var more = secrets.Length > NamedSecrets ? $" and {secrets.Length - NamedSecrets} more" : "";
        Uncompared =
            secrets.Length > 0
                ? $"Not compared are the values of {Shell.Plural(secrets.Length, "Secret")}, only the keys: {string.Join(", ", secrets.Take(NamedSecrets))}{more}."
                : null;
    }
}
