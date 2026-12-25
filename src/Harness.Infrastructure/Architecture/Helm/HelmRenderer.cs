using System.Globalization;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Harness.Infrastructure.Architecture.Kubernetes;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Renders charts with harness's own evaluator of Go templates (<see cref="TemplateRun"/>), which follows Helm
/// <see cref="HelmObjects.HelmVersion"/>. It starts no program and opens no connection, and a template sees only what
/// <see cref="HelmChartReader"/> loaded. Nothing rendered is logged or kept, and the reasons of failures quote no value
/// that may be secret (<see cref="HelmReasons"/>).
/// </summary>
public sealed class HelmRenderer : IHelmRenderer
{
    private const string NotesFile = "NOTES.txt";

    /// <summary>Templates may nest deeply; a limit ends them long before this is used up.</summary>
    private const int StackBytes = 64 * 1024 * 1024;

    public IReadOnlyList<HelmChartInfo> Charts(AnalysisRepository repository) =>
        HelmChartReader.Find(repository, new(), CancellationToken.None);

    /// <summary>
    /// The work runs on a thread of its own and checks the limits and the token itself, so when the task is over,
    /// also after a limit or a cancellation, nothing of it goes on.
    /// </summary>
    public Task<HelmRenderResult> RenderAsync(
        AnalysisRepository repository,
        HelmRenderRequest request,
        CancellationToken token
    )
    {
        var file = request.Chart.Length is 0 ? "Chart.yaml" : $"{request.Chart}/Chart.yaml";
        if (request.Packed is null && !repository.Files.Contains(file))
        {
            throw new ArgumentException($"There is no chart in '{request.Chart}'.", nameof(request));
        }

        var completion = new TaskCompletionSource<HelmRenderResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(
            () =>
            {
                try
                {
                    completion.SetResult(Render(repository, request, token));
                }
                catch (OperationCanceledException)
                {
                    completion.SetCanceled(token);
                }
                catch (Exception error)
                {
                    completion.SetException(error);
                }
            },
            StackBytes
        )
        {
            IsBackground = true,
            Name = "Helm render",
        };
        thread.Start();
        return completion.Task;
    }

    private static HelmRenderResult Render(
        AnalysisRepository repository,
        HelmRenderRequest request,
        CancellationToken token
    )
    {
        var budget = new HelmBudget(request.Limits, token);
        var reader = new HelmChartReader(repository, budget);
        try
        {
            var prepared = HelmValues.Prepare(repository, reader, request, budget);
            return new ChartRender(prepared, request, budget).Run(reader);
        }
        catch (HelmException error)
        {
            return new([], [.. reader.Failures, error.Failure]) { Notes = reader.Notes };
        }
    }

    /// <summary>One render of a chart with its dependencies.</summary>
    private sealed class ChartRender
    {
        private readonly HelmPrepared _prepared;
        private readonly HelmBudget _budget;
        private readonly TemplateRun _run;
        private readonly GoTemplates _templates = new();
        private readonly Dictionary<string, Source> _sources = new(StringComparer.Ordinal);
        private readonly Dictionary<string, object?> _release;
        private readonly GoStruct _capabilities = HelmObjects.Capabilities();
        private readonly List<HelmManifest> _manifests = [];
        private readonly List<HelmFailure> _failures = [];

        /// <summary>The values of rendered Secrets, only to keep them out of the reasons of failures.</summary>
        private readonly HashSet<string> _secrets = new(StringComparer.Ordinal);
        private int _output;
        private int _rendered;

        public ChartRender(HelmPrepared prepared, HelmRenderRequest request, HelmBudget budget)
        {
            _prepared = prepared;
            _budget = budget;
            _release = HelmObjects.Release(request.ReleaseName, request.Namespace);
            foreach (var layer in request.Layers)
            {
                // nobody knows what an application's values are, so no reason of a failure quotes one
                KubernetesSecrets.Collect(layer.Values, _secrets, secret: true);
                KubernetesSecrets.Collect(layer.Text, _secrets, secret: true);
                _secrets.UnionWith(layer.Parameters.Select(one => one.Value).Where(value => value.Length > 0));
            }

            _run = new(budget)
            {
                Absent = prepared
                    .Dependencies.Where(one => one.State is HelmDependencyStates.Missing)
                    .Select(one => one.Alias ?? one.Name)
                    .ToHashSet(StringComparer.Ordinal),
            };
        }

        /// <param name="File">Relative to the rendered chart, as results name it.</param>
        /// <param name="Scope">What the template sees; all templates of a chart share it, and what they change in it.</param>
        private sealed record Source(string File, string Base, byte[] Content, Dictionary<string, object?> Scope);

        public HelmRenderResult Run(HelmChartReader reader)
        {
            _failures.AddRange(reader.Failures);
            _run.Incomplete = reader.Failures.Count > 0;
            Collect(_prepared.Chart, _prepared.Values, _prepared.Chart.Name, "", root: true);
            // Helm's order: the deepest first, so that a chart's own definitions win over its dependencies'
            var names = _sources
                .Keys.OrderByDescending(name => name.AsSpan().Count('/'))
                .ThenByDescending(name => name, GoJson.Bytes.Order)
                .ToList();
            var parsed = names.Where(name => Parse(name, _sources[name])).ToList();
            foreach (var name in parsed.Where(name => !IsPartial(name)))
            {
                Execute(name, _sources[name]);
            }

            return new(
                [.. _manifests.OrderBy(manifest => manifest.Template, StringComparer.Ordinal)],
                [.. Reasons().OrderBy(failure => failure.File, StringComparer.Ordinal)]
            )
            {
                Dependencies = _prepared.Dependencies,
                Rendered = _rendered,
                Notes = [.. reader.Notes, .. Notes()],
            };
        }

        private List<HelmFailure> Reasons() =>
            _failures.Count is 0
                ? []
                : HelmReasons.Clean(
                    _failures,
                    _sources
                        .Values.DistinctBy(source => source.File)
                        .ToDictionary(
                            source => source.File,
                            source => GoText.Decode(source.Content),
                            StringComparer.Ordinal
                        ),
                    _prepared.Values,
                    _secrets
                );

        private IEnumerable<string> Notes()
        {
            foreach (var function in _run.Placeholders)
            {
                yield return $"{function} gives a placeholder: in Helm its result is another one every time";
            }

            if (
                _prepared.Chart.Metadata.GetValueOrDefault("kubeVersion") is string range
                && !HelmVersionRange.Fits(range, HelmObjects.KubeVersion[1..])
            )
            {
                yield return $"the chart asks for Kubernetes {range} and is rendered for {HelmObjects.KubeVersion}, "
                    + "which helm template refuses without --kube-version";
            }
        }

        private static bool IsPartial(string name) => name.AsSpan(name.AsSpan().LastIndexOf('/') + 1) is ['_', ..];

        private Dictionary<string, object?> Collect(
            HelmChart chart,
            Dictionary<string, object?> values,
            string path,
            string place,
            bool root = false
        )
        {
            HelmBudget.Stack();
            Dictionary<string, object?> subcharts = new(StringComparer.Ordinal);
            Dictionary<string, object?> scope = new(StringComparer.Ordinal)
            {
                ["Chart"] = HelmObjects.Chart(chart, root),
                ["Files"] = new HelmFiles(chart.Files, _budget),
                ["Release"] = _release,
                ["Capabilities"] = _capabilities,
                ["Values"] = values,
                ["Subcharts"] = subcharts,
            };
            _run.ValueTables.Add(values);
            _run.ValueTables.Add(scope);
            foreach (var one in chart.Subcharts)
            {
                var own =
                    values.GetValueOrDefault(one.Name) as Dictionary<string, object?> ?? new(StringComparer.Ordinal);
                subcharts[one.Name] = Collect(one, own, $"{path}/charts/{one.Name}", $"{place}charts/{one.Name}/");
            }

            foreach (var (file, content) in chart.Templates)
            {
                if (!chart.Library || IsPartial(file))
                {
                    _sources[$"{path}/{file}"] = new(place + file, $"{path}/templates", content, scope);
                }
            }

            return scope;
        }

        private bool Parse(string name, Source source)
        {
            try
            {
                _templates.Add(GoParser.Parse(name, source.File, GoText.Decode(source.Content), _budget));
                return true;
            }
            catch (HelmException error)
            {
                _run.Incomplete = true;
                _failures.Add(new(source.File, error.Kind, error.Message));
                return false;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _run.Incomplete = true;
                _failures.Add(Mistake(source.File, error));
                return false;
            }
        }

        private void Execute(string name, Source source)
        {
            // at most half of what is left, so that one that never ends leaves something for the others
            _budget.Share();
            try
            {
                Dictionary<string, object?> template = new(StringComparer.Ordinal)
                {
                    ["Name"] = name,
                    ["BasePath"] = source.Base,
                };
                source.Scope["Template"] = template;
                _run.ValueTables.Add(template);
                var text = _run.Execute(_templates, _templates.Find(name)!, source.Scope)
                    .Replace("<no value>", "", StringComparison.Ordinal);
                if (name.EndsWith($"/{NotesFile}", StringComparison.Ordinal))
                {
                    _rendered++;
                    return;
                }

                if (text.Length > _budget.Limits.Output - _output)
                {
                    throw HelmException.Limit(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"the rendered manifests are longer than the {_budget.Limits.Output} characters harness allows"
                        )
                    );
                }

                _output += text.Length;
                Split(source.File, GoText.Clean(text));
                _rendered++;
            }
            catch (HelmException error)
            {
                _failures.Add(new(source.File, error.Kind, error.Message));
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _failures.Add(Mistake(source.File, error));
            }
        }

        /// <summary>A mistake of the evaluator costs one template and is not put on the chart.</summary>
        private static HelmFailure Mistake(string file, Exception error) =>
            new(file, HelmFailureKinds.Unknown, $"harness failed to render it ({error.GetType().Name})");

        /// <summary>The documents of a rendered file; one that is no YAML is reported, the others count.</summary>
        private void Split(string file, string text)
        {
            var separator = new Regex(
                @"(?:\A|[\t\n\f\r ]*\n)---[\t\n\f\r ]*",
                RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                _budget.Left()
            );
            string[] documents;
            try
            {
                documents = separator.Split(text.Trim());
            }
            catch (RegexMatchTimeoutException)
            {
                _budget.Check();
                throw HelmException.Limit("splitting the rendered text into documents took too long");
            }

            var number = 0;
            foreach (var document in documents.Where(one => one.Length > 0).Select(one => one.Trim()))
            {
                number++;
                try
                {
                    var content = HelmYamlReader.Read(document, _budget);
                    if (content is not (null or Dictionary<string, object?>))
                    {
                        throw HelmException.Unknown("it holds no fields");
                    }

                    if (document.Contains("secret", StringComparison.OrdinalIgnoreCase))
                    {
                        KubernetesSecrets.Collect(content, _secrets);
                    }

                    _manifests.Add(new(file, document));
                }
                catch (HelmException error) when (error.Kind is not HelmFailureKinds.Limit)
                {
                    // the renderer may be what got it wrong
                    _failures.Add(
                        new(
                            file,
                            HelmFailureKinds.Unknown,
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"what it renders to is not YAML (document {number}): {error.Message}"
                            )
                        )
                    );
                }
            }
        }
    }
}
