using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Core.Retrieval;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Harness.Infrastructure.Architecture.Kubernetes;
using Harness.Infrastructure.Configuration;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>What was found in the charts of a repository.</summary>
/// <param name="Findings">The problems, the same one in several environments once.</param>
/// <param name="Unread">The folders of charts that were not rendered in every environment, for want of time.</param>
public sealed record ChartFindings(IReadOnlyList<ArchitectureFinding> Findings, IReadOnlySet<string> Unread)
{
    /// <summary>
    /// The folders of charts whose own files (value files, dependencies) were not all read either, for want of time.
    /// </summary>
    public IReadOnlySet<string> Unlooked { get; init; } = new HashSet<string>();

    /// <summary>How many charts were looked at.</summary>
    public int Charts { get; init; }

    /// <summary>How many applications of Argo CD were looked at.</summary>
    public int Applications { get; init; }

    /// <summary>How many folders of plain manifests were looked at.</summary>
    public int Folders { get; init; }

    /// <summary>
    /// Whether one of before still stands: only a rendered chart could have confirmed it, or for one in the chart's own
    /// files only a chart that was read.
    /// </summary>
    public bool Stands(ArchitectureFinding before)
    {
        ArgumentNullException.ThrowIfNull(before);
        var folder = before.Project is "." or null ? "" : before.Project;
        return before.Kind is ChartProblems.Dependency or ChartProblems.Package or ChartProblems.Credential
            ? Unlooked.Contains(folder)
            : Unread.Contains(folder);
    }
}

/// <summary>
/// Problems of a repository's Helm charts as findings (TASK-0307). It renders each chart in its environments with what is
/// there: nothing is downloaded, and what is only unknown (a missing dependency, something harness's renderer does not
/// support, a limit) is never put on the chart. No finding quotes a value: a chart's values can hold secrets.
/// </summary>
public sealed partial class ChartProblems(
    IHelmRenderer renderer,
    HelmChartCache cache,
    DeploymentConfiguration settings,
    TimeProvider? clock = null
)
{
    /// <summary>The source tool of the findings.</summary>
    public const string Tool = DeploymentFindings.Tool;

    public const string Template = "chart-template";
    public const string Dependency = "chart-dependency";
    public const string Package = "chart-package";
    public const string Credential = "chart-credential";

    /// <summary>Entries of one finding's evidence, and findings of one kind in a chart; the rest is counted.</summary>
    private const int MostEvidence = 12;

    private const int MostNames = 3;

    /// <summary>Charts rendered at once.</summary>
    private const int Width = 4;

    private static readonly HashSet<string> Samples = new(
        [
            "test",
            "tests",
            "testdata",
            "test-data",
            "fixture",
            "fixtures",
            "e2e",
            "example",
            "examples",
            "sample",
            "samples",
        ],
        StringComparer.OrdinalIgnoreCase
    );

    private readonly HelmDeploymentReader _reader = new(renderer, cache);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly long _start = (clock ?? TimeProvider.System).GetTimestamp();

    /// <summary>A chart with what was read of its files.</summary>
    private sealed record Chart(HelmChartInfo Info, IReadOnlyList<HelmEnvironment> Environments)
    {
        public string Folder => Info.Path;

        public string Prefix => Folder.Length is 0 ? "" : Folder + "/";

        public string Definition => Prefix + "Chart.yaml";

        /// <summary>Names its value files give as those of something that is there already.</summary>
        public HashSet<string> Foreign { get; } = new(StringComparer.Ordinal);
    }

    private sealed record Rendered(Chart Chart, HelmEnvironment Environment, HelmRendered? Result);

    /// <summary>Whether there is a chart to look at: one in a folder of tests or examples is not deployed.</summary>
    internal static bool Counts(string folder) =>
        !TaskParsing.IsTestFile(folder + "/Chart.yaml") && !folder.Split('/').Any(Samples.Contains);

    public async Task<ChartFindings> ReadAsync(AnalysisRepository repository, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var files = repository.Files.ToHashSet(StringComparer.Ordinal);
        List<Chart> charts = [];
        List<ArchitectureFinding> found = [];
        HashSet<string> unread = new(StringComparer.Ordinal);
        HashSet<string> unlooked = new(StringComparer.Ordinal);
        foreach (var info in HelmChartReader.Find(repository, Limits(), token).Where(info => Counts(info.Path)))
        {
            IReadOnlyList<HelmEnvironment> environments;
            try
            {
                environments = HelmEnvironments.Find(repository, info, new(Limits(), token));
            }
            catch (HelmException)
            {
                unlooked.Add(info.Path);
                continue;
            }

            // the chart's own values are for whoever has no others: with environments, nobody deploys them alone
            var chart = new Chart(info, environments.Count > 1 ? [.. environments.Skip(1)] : environments);
            charts.Add(chart);
            found.AddRange(Dependencies(repository, files, chart, token));
            found.AddRange(Packages(files, chart));
            found.AddRange(Credentials(repository, chart, token));
            if (Left() == TimeSpan.Zero)
            {
                // whatever was read last may have been cut short
                unlooked.Add(info.Path);
            }
        }

        unread.UnionWith(unlooked);
        var manifests = Manifests(repository, token);
        var applications = Applications(repository, token);
        found.AddRange(Credentials(manifests));
        found.AddRange(Credentials(applications));
        found.AddRange(Revisions(applications));
        if (!Renders())
        {
            return new(found, unread)
            {
                Unlooked = unlooked,
                Charts = charts.Count,
                Applications = applications.Count,
                Folders = manifests.Count,
            };
        }

        List<Rendered> all = [];
        using (var gate = new SemaphoreSlim(Width))
        {
            all.AddRange(
                await Task.WhenAll(
                        charts
                            .Where(chart => !chart.Info.Library)
                            .SelectMany(chart =>
                                chart.Environments.Select(one => RenderAsync(gate, repository, chart, one, token))
                            )
                    )
                    .ConfigureAwait(false)
            );
        }

        unread.UnionWith(all.Where(one => one.Result is null || OutOfTime(one.Result)).Select(one => one.Chart.Folder));
        var declared = all.SelectMany(one => one.Result?.Deployment.Resources ?? [])
            .Where(one => one.Origin is not KubernetesOrigins.External)
            .Select(one => (one.Kind, one.Name))
            .ToHashSet();
        foreach (var group in all.Where(one => one.Result is not null).GroupBy(one => one.Chart))
        {
            List<Rendered> environments = [.. group];
            found.AddRange(Templates(repository, files, environments, token));
            found.AddRange(Workloads(files, environments));
            found.AddRange(References(files, environments, declared));
        }

        found.AddRange(manifests.SelectMany(Workloads));
        // what a chart or an application elsewhere brings along is not known when it did not render
        if (unread.Count is 0 && all.TrueForAll(one => one.Result is { Incomplete: false }))
        {
            found.AddRange(References(manifests, applications, declared));
        }

        return new(found, unread)
        {
            Unlooked = unlooked,
            Applications = applications.Count,
            Folders = manifests.Count,
            Charts = charts.Count + unread.Count(one => !charts.Exists(chart => chart.Folder == one)),
        };
    }

    private bool Renders() =>
        new[] { settings.Template, settings.Reference, settings.Image, settings.Resources, settings.Probe }.Any(On);

    private static bool On(string level) => level is "info" or "warn" or "problem";

    private TimeSpan Left()
    {
        var left = TimeSpan.FromMilliseconds(settings.TimeoutMs) - _clock.GetElapsedTime(_start);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    private HelmLimits Limits() => new() { Time = Left(), Clock = _clock };

    /// <summary>One environment; without a result when there is no time left or harness fails at it.</summary>
    private async Task<Rendered> RenderAsync(
        SemaphoreSlim gate,
        AnalysisRepository repository,
        Chart chart,
        HelmEnvironment environment,
        CancellationToken token
    )
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // one that never ends leaves half of the time to the others
            var limits = new HelmLimits { Time = Left() / 2, Clock = _clock };
            return new(
                chart,
                environment,
                limits.Time > TimeSpan.FromMilliseconds(1)
                    ? await _reader
                        .RenderAsync(repository, chart.Info, environment, limits, token)
                        .ConfigureAwait(false)
                    : null
            );
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // whatever is wrong with this chart, the others and the sync go on
            return new(chart, environment, null);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A limit that this sync's haste may have caused; one on size stands however often it is rendered.</summary>
    private bool OutOfTime(HelmRendered rendered) =>
        rendered.Deployment.Failures.Any(one =>
            one.Kind is HelmFailureKinds.Limit
            && (one.Reason.Contains("took longer", StringComparison.Ordinal) || Left() == TimeSpan.Zero)
        );

    /// <summary>A range means another chart tomorrow, unless a lock file or a chart in Git says which one.</summary>
    private IEnumerable<ArchitectureFinding> Dependencies(
        AnalysisRepository repository,
        HashSet<string> files,
        Chart chart,
        CancellationToken token
    )
    {
        List<HelmDependency> ranged =
        [
            .. chart.Info.Dependencies.Where(one =>
                one.Repository.Length > 0
                && !one.Repository.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && HelmVersionRange.Parse(one.Range) is not null
            ),
        ];
        if (!On(settings.Dependency) || ranged.Count is 0)
        {
            yield break;
        }

        var name = files.Contains(chart.Prefix + "Chart.lock") ? "Chart.lock" : "requirements.lock";
        var locked = files.Contains(chart.Prefix + name);
        List<HelmDependency> wrong;
        if (locked)
        {
            ILookup<string, string> versions;
            try
            {
                versions = new HelmChartReader(repository, new(Limits(), token)).Locked(chart.Folder);
            }
            catch (HelmException)
            {
                yield break;
            }

            wrong = ranged.FindAll(one =>
                !versions[one.Name].Any(version => HelmVersionRange.Fits(one.Range, version))
            );
        }
        else
        {
            wrong = ranged.FindAll(one =>
                !Exact().IsMatch(one.Range) && one.State is not HelmDependencyStates.Vendored
            );
        }

        if (wrong.Count is 0)
        {
            yield break;
        }

        var lines = Lines(repository, chart.Definition);
        var several = wrong.Count > 1;
        yield return Finding(Dependency, settings.Dependency, chart, "") with
        {
            Title =
                $"Chart {Shown(chart)}: "
                + (locked, several) switch
                {
                    (true, false) => $"{name} does not fit the dependency {Named(wrong[0].Name)}",
                    (true, true) => $"{name} does not fit {Number(wrong.Count)} dependencies",
                    (false, false) => $"the dependency {Named(wrong[0].Name)} is a version range without a Chart.lock",
                    _ => $"{Number(wrong.Count)} dependencies are version ranges without a Chart.lock",
                },
            Why = locked
                ? $"helm dependency build refuses a {name} that does not match Chart.yaml, so the chart cannot be built "
                    + "from what is in Git."
                : "Which version gets deployed is decided when helm dependency update runs, so the same commit can deploy "
                    + "something else tomorrow, and a broken release of the dependency reaches you unasked.",
            Fix = locked
                ? "Run helm dependency update in the chart's folder and commit the lock file."
                : "Run helm dependency update in the chart's folder and commit Chart.lock, or give an exact version.",
            Evidence = Bounded([
                .. wrong.Select(one =>
                    $"{chart.Definition}{Line(lines, one.Name)} ({Named(one.Name)} {Label(one.Range)})"
                ),
            ]),
            Measure = wrong.Count,
        };
    }

    private static string Line(string[] lines, string dependency)
    {
        var at = Array.FindIndex(lines, line =>
            Name().Match(line) is { Success: true } match && match.Groups[1].Value == dependency
        );
        return at < 0 ? "" : ":" + Number(at + 1);
    }

    private IEnumerable<ArchitectureFinding> Packages(HashSet<string> files, Chart chart)
    {
        if (!On(settings.Package) || chart.Folder.Length > 0 || files.Contains(".helmignore"))
        {
            yield break;
        }

        yield return Finding(Package, settings.Package, chart, "") with
        {
            Title = $"Chart {Shown(chart)}: at the repository's root without a .helmignore",
            Why =
                "helm package takes every file of the chart's folder, which here is the whole repository: .git, the "
                + "folders of tools such as .harness and .vscode, and files Git ignores get into the published chart.",
            Fix =
                "Add a .helmignore with .git/, .harness/, the other tools' folders and whatever else does not belong to "
                + "the chart, or move the chart into a folder of its own.",
            Evidence = [chart.Definition],
        };
    }

    /// <summary>What looks like a credential in the chart's value files, named by its key and never by its value.</summary>
    private IEnumerable<ArchitectureFinding> Credentials(
        AnalysisRepository repository,
        Chart chart,
        CancellationToken token
    )
    {
        SortedDictionary<string, List<string>> keys = new(StringComparer.Ordinal);
        foreach (
            var file in chart
                .Environments.SelectMany(one => one.ValueFiles)
                .Prepend(chart.Prefix + "values.yaml")
                .Distinct(StringComparer.Ordinal)
        )
        {
            if (Values(repository, file, token) is not { } values)
            {
                continue;
            }

            External(values, chart.Foreign);
            foreach (var key in PlainCredentials.Keys(values))
            {
                keys.TryAdd(key, []);
                keys[key].Add(file);
            }
        }

        if (!On(settings.Credential))
        {
            yield break;
        }

        foreach (var (key, files) in keys)
        {
            yield return Finding(Credential, settings.Credential, chart, "#" + key) with
            {
                Title =
                    $"{key}: looks like a plain credential in "
                    + (files.Count is 1 ? files[0] : $"{Number(files.Count)} value files"),
                Why =
                    "Everyone who can read the repository, its clones and its history can read it, and it ends up in the "
                    + "packaged chart. harness keeps and shows only the key.",
                Fix =
                    "Replace the credential where it is used, since Git's history keeps this one, and take the new one from "
                    + "a Secret made outside the chart (External Secrets, Sealed Secrets, SOPS or your deployment tool).",
                // without the line: a place opens as a piece of the file
                Evidence = Bounded([.. files.Select(file => $"{file} ({Label(key)})")]),
                Measure = files.Count,
                Basis = "heuristic",
                Confidence = 0.7,
            };
        }
    }

    /// <summary>
    /// Names under a key such as <c>existingClaim</c> or <c>externalService</c>, and that of an account that is not to be
    /// created: the chart says itself that they are elsewhere.
    /// </summary>
    private static void External(object? value, HashSet<string> names, bool external = false)
    {
        HelmBudget.Stack();
        switch (value)
        {
            case Table table:
                external |= table.GetValueOrDefault("create") is false;
                foreach (var (key, inner) in table)
                {
                    External(inner, names, external || Elsewhere().IsMatch(key));
                }

                break;
            case List<object?> list:
                foreach (var inner in list)
                {
                    External(inner, names, external);
                }

                break;
            case string text when external && text.Length > 0:
                names.Add(text);
                break;
        }
    }

    /// <summary>
    /// Templates the chart itself makes fail, one finding for the place where they stop: a helper that ten templates
    /// include is one problem.
    /// </summary>
    private IEnumerable<ArchitectureFinding> Templates(
        AnalysisRepository repository,
        HashSet<string> files,
        List<Rendered> environments,
        CancellationToken token
    )
    {
        var chart = environments[0].Chart;
        var failures = environments
            .SelectMany(one =>
                one.Result!.Deployment.Failures.Where(failure => failure.Kind is HelmFailureKinds.Chart)
                    .Select(failure => (one.Environment, Failure: failure, Place: Place().Match(failure.Reason)))
            )
            .ToList();
        if (!On(settings.Template) || failures.Count is 0)
        {
            yield break;
        }

        var sources = Sources(repository, chart, files, token);
        foreach (
            var group in failures.GroupBy(
                one => one.Place.Success ? one.Place.Groups["file"].Value : one.Failure.File,
                StringComparer.Ordinal
            )
        )
        {
            var file = Repository(files, chart, group.Key, out var packed);
            var name = packed && group.Key.Length > 0 ? Label(group.Key) : file;
            var places = group
                .Select(one =>
                {
                    var (reason, certain) = Reason(one.Failure, one.Place, sources);
                    var line = one.Place.Success ? one.Place : Syntax().Match(one.Failure.Reason);
                    return (
                        Text: file + (line.Success && !packed ? ":" + line.Groups["line"].Value : ""),
                        Reason: reason,
                        Certain: certain,
                        one.Environment,
                        Template: one.Failure.File
                    );
                })
                .ToList();
            var templates = places.Select(one => one.Template).Distinct(StringComparer.Ordinal).ToList();
            var where = In(environments, places.Select(one => one.Environment));
            // the chart's own values may be meant to lack what the one who installs it has to give
            var lacking =
                places[0].Environment.Kind is HelmEnvironmentKinds.Defaults && !places.Exists(one => one.Certain);
            var reasons = places.Select(one => one.Reason).Distinct(StringComparer.Ordinal).ToList();
            yield return Finding(
                Template,
                lacking ? "info" : settings.Template,
                chart,
                "#" + Identity(files, chart, group.Key)
            ) with
            {
                Title =
                    (
                        templates.Count > 1
                            ? $"{name}: {Number(templates.Count)} templates stop there"
                            : $"{name}: does not render"
                    )
                    + (lacking ? " with the chart's own values alone" : where)
                    + (reasons is [{ Length: > 0 } only] ? ", " + only : ""),
                Why = lacking
                    ? "The chart cannot be installed before a value is given that it does not name in values.yaml."
                    : "helm install, upgrade and template then refuse the whole chart, not only this template.",
                Fix = lacking
                    ? "Give it a default, or say in the README and values.yaml that it has to be set; if that is meant, mark "
                        + "it by design."
                    : "Set what is missing in the environment's value files, or correct the template; Architecture › Helm Chart "
                        + "shows what Helm would say.",
                Evidence = Bounded([
                    .. places
                        .GroupBy(one => (one.Text, one.Reason, one.Template))
                        .Select(one =>
                            $"{one.Key.Text} ({Label(
                                (one.Key.Template == group.Key ? "" : one.Key.Template + ": ")
                                + (one.Key.Reason.Length > 0 ? one.Key.Reason : "does not render")
                                + Of(one.Select(place => place.Environment))
                            )})"
                        ),
                ]),
                Measure = templates.Count,
            };
        }
    }

    /// <summary>
    /// Why a template failed, in words that hold no value: a reason of the renderer can quote one. What the chart's
    /// author wrote as a text into a template may be repeated, and names that stand there; nothing else.
    /// </summary>
    /// <returns>The reason, and whether it would fail with any values.</returns>
    private static (string Text, bool Certain) Reason(HelmFailure failure, Match place, IReadOnlyList<string> sources)
    {
        if (Syntax().IsMatch(failure.Reason))
        {
            return ("its template syntax is wrong", true);
        }

        var text = place.Success ? failure.Reason[place.Length..] : failure.Reason;
        text = text[Calls().Match(text).Length..];
        bool Written(string part) => sources.Any(source => source.Contains(part, StringComparison.Ordinal));
        if (Undefined().Match(text) is { Success: true } undefined)
        {
            var name = undefined.Groups[1].Value;
            name = Written($"\"{name}\"") ? $"the template {name}" : "a template it includes";
            return (name + " is not defined", true);
        }

        if (Unset().Match(text) is { Success: true } unset)
        {
            var path = unset.Groups[1].Value;
            return (
                Written(path)
                    ? $"it reads {path}, and what is before the last dot is not set"
                    : "it reads a field of something that is not set",
                false
            );
        }

        if (text.Length > 3 && (Written($"\"{text}\"") || Written($"`{text}`")))
        {
            return ($"it says \"{text.TrimEnd('.')}\"", false);
        }

        // Architecture › Helm Chart has it, made for whoever looks at the chart and never kept
        return ("", false);
    }

    /// <summary>The text of the templates in the repository, those of unpacked dependencies included.</summary>
    private static List<string> Sources(
        AnalysisRepository repository,
        Chart chart,
        HashSet<string> files,
        CancellationToken token
    )
    {
        List<string> sources = [];
        foreach (
            var file in files.Where(file =>
                file.StartsWith(chart.Prefix, StringComparison.Ordinal)
                && file.AsSpan(chart.Prefix.Length).Contains("templates/", StringComparison.Ordinal)
            )
        )
        {
            token.ThrowIfCancellationRequested();
            if (Bytes(repository, file) is { } content)
            {
                sources.Add(GoText.Decode(content));
            }
        }

        return sources;
    }

    /// <summary>
    /// What workloads lack. One finding for a kind of workload in a template, which may make many of them, and one for a
    /// packed dependency, whose templates nobody here changes.
    /// </summary>
    private IEnumerable<ArchitectureFinding> Workloads(HashSet<string> files, List<Rendered> environments)
    {
        var chart = environments[0].Chart;
        var problems = environments
            .SelectMany(one => one.Result!.Set.Problems.Select(problem => (one.Environment, Problem: problem)))
            .Where(one => one.Problem.Kind is not KubernetesProblems.Reference)
            .ToList();
        foreach (
            var group in problems.GroupBy(one =>
                (
                    one.Problem.Kind,
                    Place: Identity(files, chart, one.Problem.Resource.File),
                    Workload: Dependent(files, chart, one.Problem.Resource.File) is null
                        ? one.Problem.Resource.Kind
                        : ""
                )
            )
        )
        {
            var (kind, place, workload) = group.Key;
            var level = Level(kind);
            if (!On(level))
            {
                continue;
            }

            var dependency = Dependent(files, chart, group.First().Problem.Resource.File);
            var names = group.Select(one => one.Problem.Resource).DistinctBy(one => one.Id).ToList();
            var subject = (dependency, names) switch
            {
                (not null, _) => $"Dependency {dependency}",
                (_, [var one]) => $"{one.Kind} {Named(one.Name)}",
                _ => $"{Number(names.Count)} {workload}s in {place}",
            };
            var details = group.Select(one => one.Problem.Detail).Distinct(StringComparer.Ordinal).ToList();
            var number = dependency is null ? "" : $" in {Number(names.Count)} of its workloads";
            yield return Finding(kind, level, chart, "") with
            {
                Key = ArchitectureAnalyzer.Key(kind, place + (workload.Length > 0 ? "#" + workload : "")),
                Title =
                    $"{subject}: {Problem(kind, details)}"
                    + number
                    + In(environments, group.Select(one => one.Environment)),
                Why = Why(kind),
                Fix = (dependency is null ? "" : "Set it through the dependency's values. ") + Fix(kind),
                Evidence = Bounded([
                    .. group
                        .GroupBy(one => (one.Problem.Resource.Id, one.Problem.Resource.File, one.Problem.Detail))
                        .Select(one =>
                            $"{Repository(files, chart, one.Key.File, out _)} ({Label(
                                Workload(one.First().Problem, one.Select(item => item.Problem.Container))
                                + ": "
                                + one.Key.Detail
                                + Of(one.Select(item => item.Environment))
                            )})"
                        )
                        .Distinct(StringComparer.Ordinal),
                ]),
                Measure = names.Count,
            };
        }
    }

    private string Level(string kind) =>
        kind switch
        {
            KubernetesProblems.Image => settings.Image,
            KubernetesProblems.Probe => settings.Probe,
            _ => settings.Resources,
        };

    private static string Why(string kind) =>
        kind switch
        {
            KubernetesProblems.Image =>
                "Which version runs depends on when a node pulled it: two pods can differ, and a rollback brings "
                    + "nothing back.",
            KubernetesProblems.Probe =>
                "Its Service sends requests to a pod as soon as the container runs, so some fail with every "
                    + "rollout and while it starts or is stuck.",
            _ => "Without requests the scheduler places the pod blindly, and without a memory limit one container can "
                + "take a node down with everything on it.",
        };

    private static string Fix(string kind) =>
        kind switch
        {
            KubernetesProblems.Image => "Give the image a version as its tag, or a digest.",
            KubernetesProblems.Probe => "Add a readinessProbe that answers once the container can serve requests.",
            _ => "Set resources.requests to what it usually takes, and at least a memory limit; a CPU limit is a "
                + "matter of taste.",
        };

    private static string Broken(string link) =>
        link switch
        {
            KubernetesLinkKinds.Routes => "Requests that come in there are answered with an error.",
            KubernetesLinkKinds.Selects => "The Service has no pods to send requests to, so every one fails.",
            KubernetesLinkKinds.Scales => "The autoscaler has nothing to scale.",
            KubernetesLinkKinds.Protects or KubernetesLinkKinds.Restricts =>
                "It protects nothing, while it looks as if it did.",
            KubernetesLinkKinds.Binds => "The permissions it gives reach nobody.",
            _ => "Its pods do not start until something else has made it.",
        };

    private static string Problem(string kind, List<string> details) =>
        kind switch
        {
            KubernetesProblems.Image => details is [var only] ? only : "images without a fixed tag",
            KubernetesProblems.Probe => "no readiness probe",
            _ => details.Contains(KubernetesProblems.NoRequests)
                ? KubernetesProblems.NoRequests
                : KubernetesProblems.NoLimits,
        };

    private static string Workload(KubernetesProblem problem, IEnumerable<string> containers)
    {
        var names = containers.Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).Select(Named).ToList();
        return $"{problem.Resource.Kind} {Named(problem.Resource.Name)}"
            + (names.Count > 0 ? $", container {Joined(names)}" : "");
    }

    /// <summary>
    /// References to what is nowhere: only of an environment that rendered as a whole, and only what no other chart of
    /// the repository has and the chart does not call external.
    /// </summary>
    private IEnumerable<ArchitectureFinding> References(
        HashSet<string> files,
        List<Rendered> environments,
        HashSet<(string Kind, string Name)> declared
    )
    {
        if (!On(settings.Reference))
        {
            yield break;
        }

        var chart = environments[0].Chart;
        var problems = environments
            .Where(one => !one.Result!.Incomplete)
            .SelectMany(one => one.Result!.Set.Problems.Select(problem => (one.Environment, Problem: problem)))
            .Where(one =>
                one.Problem is { Kind: KubernetesProblems.Reference, Target: { } target }
                && !chart.Foreign.Contains(target.Name)
                && !declared.Contains((target.Kind, target.Name))
                // what a packed dependency refers to is its authors' business
                && Dependent(files, chart, one.Problem.Resource.File) is null
            );
        foreach (
            var group in problems.GroupBy(one =>
                (
                    one.Problem.Resource.Id,
                    one.Problem.Link,
                    one.Problem.Target!.Kind,
                    // the labels a selector asks for are what gets corrected
                    Name: one.Problem.Target.Kind is "Pod" ? "" : one.Problem.Target.Name
                )
            )
        )
        {
            var problem = group.First().Problem;
            var place = Repository(files, chart, problem.Resource.File, out _);
            yield return Finding(KubernetesProblems.Reference, settings.Reference, chart, "") with
            {
                Key = ArchitectureAnalyzer.Key(
                    KubernetesProblems.Reference,
                    place + "#" + group.Key.Id,
                    group.Key.Link,
                    group.Key.Kind + (group.Key.Name.Length > 0 ? "/" + group.Key.Name : "")
                ),
                Title =
                    $"{problem.Resource.Kind} {Named(problem.Resource.Name)}: "
                    + problem.Detail
                    + In(environments, group.Select(one => one.Environment)),
                Why = Broken(problem.Link),
                Fix =
                    "Correct the name or the labels, or add what is missing to the chart. If it is made elsewhere, give its name "
                    + "in a value called existing… or external…, or mark it by design.",
                Evidence = Bounded([
                    .. group
                        .GroupBy(one => one.Problem.Detail, StringComparer.Ordinal)
                        .Select(one => $"{place} ({Label(one.Key + Of(one.Select(item => item.Environment)))})"),
                ]),
                Measure = 1,
                Basis = "heuristic",
                Confidence = 0.8,
            };
        }
    }

    /// <summary>The file in the repository; for one of a packed dependency the chart that brings it.</summary>
    private static string Repository(HashSet<string> files, Chart chart, string file, out bool packed)
    {
        packed = false;
        if (file.Length > 0 && files.Contains(chart.Prefix + file))
        {
            return chart.Prefix + file;
        }

        // a value file is named from the repository already
        if (file.Length > 0 && files.Contains(file))
        {
            return file;
        }

        packed = true;
        return chart.Definition;
    }

    /// <summary>The dependency a file is packed in; null for a file of the repository.</summary>
    private static string? Dependent(HashSet<string> files, Chart chart, string file) =>
        !files.Contains(chart.Prefix + file) && file.Split('/') is ["charts", var name, _, ..] ? Named(name) : null;

    /// <summary>What a key calls a file: its path, or the chart and the dependency.</summary>
    private static string Identity(HashSet<string> files, Chart chart, string file)
    {
        var path = Repository(files, chart, file, out var packed);
        return packed && Dependent(files, chart, file) is { } name ? $"{path}|charts/{name}" : path;
    }

    private static ArchitectureFinding Finding(string kind, string level, Chart chart, string part) =>
        new()
        {
            Kind = kind,
            Level = level,
            Key = ArchitectureAnalyzer.Key(kind, chart.Definition + part),
            Project = chart.Folder.Length > 0 ? chart.Folder : ".",
            Basis = "fact",
            Source = ArchitectureAnalyzer.Harness(Tool),
        };

    /// <summary>For a title: <c> in dev and prod</c>; nothing for a chart with its own values only.</summary>
    private static string In(List<Rendered> all, IEnumerable<HelmEnvironment> some)
    {
        var environments = some.DistinctBy(one => one.Id).ToList();
        if (all is [{ Environment.Kind: HelmEnvironmentKinds.Defaults }])
        {
            return "";
        }

        return all[0].Chart.Environments.Count == environments.Count && environments.Count > 1
            ? " in every environment"
            : " in " + Joined([.. environments.Select(one => Named(one.Name)).Distinct(StringComparer.Ordinal)]);
    }

    /// <summary>For evidence: <c>, in dev and prod</c>, by all their names.</summary>
    private static string Of(IEnumerable<HelmEnvironment> environments)
    {
        var names = environments
            .Where(one => one.Kind is not HelmEnvironmentKinds.Defaults)
            .Select(one => Named(one.Name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return names.Count is 0 ? "" : ", in " + string.Join(", ", names);
    }

    private static string Joined(List<string> names) =>
        names.Count switch
        {
            0 => "",
            1 => names[0],
            <= MostNames => string.Join(", ", names[..^1]) + " and " + names[^1],
            _ => string.Join(", ", names[..MostNames]) + $" and {Number(names.Count - MostNames)} more",
        };

    private static string[] Bounded(List<string> evidence) =>
        evidence.Count > MostEvidence
            ? [.. evidence.Take(MostEvidence), $"and {Number(evidence.Count - MostEvidence)} more"]
            : [.. evidence];

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Shown(Chart chart) => Named(chart.Info.Name.Length > 0 ? chart.Info.Name : chart.Folder);

    /// <summary>A name of a resource, container, environment or chart, which are short words; anything else is not repeated.</summary>
    private static string Named(string name) => Word().IsMatch(name) ? name : "(unnamed)";

    /// <summary>What stands in the brackets of an evidence, which has none itself.</summary>
    private static string Label(string text)
    {
        var line = text.ReplaceLineEndings(" ").Replace('(', '[').Replace(')', ']');
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    private static Table? Values(AnalysisRepository repository, string file, CancellationToken token)
    {
        if (Bytes(repository, file) is not { } content)
        {
            return null;
        }

        try
        {
            content = content is [0xEF, 0xBB, 0xBF, ..] ? content[3..] : content;
            return HelmYamlReader.Table(content, new(new() { Time = TimeSpan.FromSeconds(2) }, token));
        }
        catch (HelmException)
        {
            return null;
        }
    }

    private static string[] Lines(AnalysisRepository repository, string file) =>
        Bytes(repository, file) is { } content ? GoText.Decode(content).Split('\n') : [];

    private static byte[]? Bytes(AnalysisRepository repository, string file)
    {
        try
        {
            return repository.ReadBytes(file, "", new HelmLimits().FileBytes);
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"\A(?<file>[^\s:]+):(?<line>[0-9]+): ", RegexOptions.CultureInvariant)]
    private static partial Regex Place();

    /// <summary>What a template that cannot be read at all says.</summary>
    [GeneratedRegex(@"\Aline (?<line>[0-9]+): ", RegexOptions.CultureInvariant)]
    private static partial Regex Syntax();

    /// <summary>The functions it was in.</summary>
    [GeneratedRegex(@"\A(?:(?:include|template|tpl|required|fail): )*", RegexOptions.CultureInvariant)]
    private static partial Regex Calls();

    [GeneratedRegex("""\Atemplate "([^"]+)" is not defined\z""", RegexOptions.CultureInvariant)]
    private static partial Regex Undefined();

    [GeneratedRegex(@"\Anil pointer evaluating interface \{\}\.\S+ \((\.[\w.]+)\)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Unset();

    /// <summary><c>1.2.3</c> with an optional <c>=</c> or <c>v</c>.</summary>
    [GeneratedRegex(@"\A\s*=?\s*v?[0-9]+\.[0-9]+\.[0-9]+(?:[-+][0-9A-Za-z.+-]+)?\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Exact();

    [GeneratedRegex("""\A\s*(?:-\s+)?name\s*:\s*["']?([\w.-]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    [GeneratedRegex(@"\A[\w.*~-]{1,120}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex("existing|external", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Elsewhere();
}
