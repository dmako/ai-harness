using System.Globalization;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Download;
using Harness.Infrastructure.Architecture.Kubernetes;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Argo;

/// <summary>
/// What one application deploys: the manifests and charts of its local sources, and the charts of registries once they
/// are in the user's cache, rendered with the values the application gives. All its sources make one set, as in the
/// cluster. Nothing is asked of a network; a source that is somewhere else is named and not drawn.
/// </summary>
internal sealed class ArgoDeployment
{
    private const string By = "the application";

    /// <summary>What Argo CD calls the application in a value file's path.</summary>
    private const string NameVariable = "$ARGOCD_APP_NAME";

    private readonly AnalysisRepository _repository;
    private readonly CancellationToken _token;
    private readonly HelmBudget _budget;
    private readonly ArgoDeclared _application;
    private readonly List<string> _notes = [];

    /// <param name="Request">Set for a chart.</param>
    /// <param name="Folder">Set for manifests.</param>
    private sealed record Part(HelmRenderRequest? Request, ArgoFolder? Folder);

    /// <exception cref="ArgumentException">There is no such application.</exception>
    public ArgoDeployment(AnalysisRepository repository, string id, CancellationToken token)
    {
        (_repository, _token, _budget) = (repository, token, new HelmBudget(new(), token));
        _application =
            ArgoReader.Read(repository, _budget).FirstOrDefault(one => one.View.Id == id)
            ?? throw new ArgumentException($"There is no application '{id}'.", nameof(id));
    }

    /// <summary>The charts it renders, for whoever asks for their dependencies.</summary>
    public IReadOnlyList<HelmRenderRequest> Charts() =>
        [.. Parts().Select(part => part.Request).OfType<HelmRenderRequest>()];

    /// <summary>Its own document, as a resource with its YAML; no value and no login is in it.</summary>
    public HelmResourceText? Own()
    {
        var set = KubernetesReader.Read(
            ArgoReader
                .Documents(_repository, _application.View.File, _budget)
                .Where(ManifestIndex.IsApplication)
                .Select(text => new KubernetesDocument(_application.View.File, text)),
            "",
            null,
            _token
        );
        var found = set.Resources.FirstOrDefault(one =>
            one.Kind == _application.View.Kind && one.Name == _application.View.Name
        );
        return found is null
            ? null
            : HelmDeploymentReader
                .Rendered(_repository, set, new("", HelmDeploymentReader.Alone), [], [])
                .Resource(found.Id);
    }

    public async Task<HelmRendered> ReadAsync(IHelmRenderer renderer, HelmChartCache cache)
    {
        List<KubernetesDocument> documents = [];
        List<HelmFailure> failures = [];
        List<HelmDependency> dependencies = [];
        List<HelmWanted> wanted = [];
        var reader = new HelmDependencyReader(cache);
        foreach (var part in Parts())
        {
            if (part.Folder is { } folder)
            {
                documents.AddRange(
                    HelmDeploymentReader.Documents(
                        _repository,
                        folder.Files,
                        ManifestIndex.IsResource,
                        failures,
                        _budget
                    )
                );
                continue;
            }

            var resolved = reader.Resolve(_repository, part.Request!, _token);
            dependencies.AddRange(resolved.Report.Dependencies);
            wanted.AddRange(resolved.Wanted);
            var request = resolved.Request;
            if (request is { Remote: not null, Packed: null })
            {
                continue;
            }

            var place = (request.Remote, request.Chart) switch
            {
                (not null, var chart) => $"{chart}-{resolved.Report.Dependencies[0].Version}.tgz/",
                (_, "") => "",
                (_, var chart) => chart + "/",
            };
            var rendered = await renderer.RenderAsync(_repository, request, _token).ConfigureAwait(false);
            documents.AddRange(
                rendered.Manifests.Select(one => new KubernetesDocument(place + one.Template, one.Text))
            );
            failures.AddRange(
                rendered
                    .Failures.Concat(resolved.Report.Failures)
                    .Select(one =>
                        one.File.Length is 0 || _repository.Files.Contains(one.File)
                            ? one
                            : one with
                            {
                                File = place + one.File,
                            }
                    )
            );
            _notes.AddRange(rendered.Notes);
        }

        var view = _application.View;
        return HelmDeploymentReader.Rendered(
            _repository,
            KubernetesReader.Read(documents, Namespace, null, _token),
            new("", HelmDeploymentReader.Alone)
            {
                Application = view.Id,
                Release = ReleaseOf(_application.Sources is [var first, ..] ? first : null),
                Dependencies = dependencies,
                Downloads = HelmDependencyReader.Downloads(wanted),
            },
            failures,
            [.. _notes.Distinct(StringComparer.Ordinal)]
        );
    }

    private string Namespace => _application.View.Namespace is { Length: > 0 } space ? space : "default";

    private string ReleaseOf(Table? source) =>
        source.Text("helm", "releaseName") is { Length: > 0 } name
            ? name
            : HelmDeploymentReader.Release(_application.View.Name);

    private IEnumerable<Part> Parts()
    {
        if (_application.Set)
        {
            _notes.Add(
                "harness lists an ApplicationSet and does not work out the applications that its generators make"
            );
            yield break;
        }

        var sources = _application.View.Sources;
        for (var at = 0; at < sources.Count; at++)
        {
            var (view, source) = (sources[at], _application.Sources[at]);
            var name =
                sources.Count > 1 ? string.Create(CultureInfo.InvariantCulture, $"source {at + 1}") : "its source";
            switch (view.Kind)
            {
                case ArgoSourceKinds.Chart:
                    yield return new(Remote(view, source), null);
                    break;
                case ArgoSourceKinds.Local when view.Holds is ArgoFolderKinds.Chart:
                    yield return new(
                        new(view.Path!)
                        {
                            ReleaseName = ReleaseOf(source),
                            Namespace = SpaceOf(source),
                            Layers = Layers(source, view.Path),
                        },
                        null
                    );
                    break;
                case ArgoSourceKinds.Local:
                    var folder = ArgoFolder.Read(_repository, view.Path!, source, _budget);
                    _notes.AddRange(folder.Notes);
                    if (folder.Kind is ArgoFolderKinds.Kustomize && source.Map("kustomize") is not null)
                    {
                        _notes.Add("what the application itself sets for kustomize is not applied");
                    }

                    yield return new(null, folder);
                    break;
                case ArgoSourceKinds.External:
                    _notes.Add(
                        $"{name}, {view.Repository}{(view.Path is null ? "" : " " + view.Path)}, is not in this repository "
                            + $"and is not drawn{(view.Note is null ? "" : ": " + view.Note)}"
                    );
                    break;
            }
        }
    }

    private string SpaceOf(Table source) =>
        source.Text("helm", "namespace") is { Length: > 0 } space ? space : Namespace;

    private HelmRenderRequest Remote(ArgoSource view, Table source)
    {
        var chart = view.Chart!;
        var address = source.Text("repoURL").Trim();
        // Argo CD writes a registry without its scheme
        var from = HelmSource.Parse(
            address.Contains("://", StringComparison.Ordinal) ? address : "oci://" + address,
            By
        );
        return new(chart)
        {
            ReleaseName = ReleaseOf(source),
            Namespace = SpaceOf(source),
            Layers = Layers(source, null),
            Remote = new(
                new(chart, view.Revision.Length > 0 ? view.Revision : "*", from.Shown) { Host = from.Host },
                from,
                []
            ),
        };
    }

    /// <summary>What the application puts over the chart's values, in Argo CD's order: files, values, parameters.</summary>
    /// <param name="chart">The chart's folder; null for one of a registry, which has its value files in itself.</param>
    private List<HelmLayer> Layers(Table source, string? chart)
    {
        if (source.Map("helm") is not { } helm)
        {
            return [];
        }

        var optional = helm.At("ignoreMissingValueFiles") is true;
        List<HelmLayer> layers =
        [
            .. helm.List("valueFiles")
                .OfType<string>()
                .Select(file => FileOf(file, chart, optional))
                .OfType<HelmLayer>(),
        ];
        if (helm.Map("valuesObject") is { } values)
        {
            layers.Add(new() { Values = values });
        }
        else if (helm.At("values") is string { Length: > 0 } text)
        {
            layers.Add(new() { Text = text });
        }

        List<HelmParameter> parameters =
        [
            .. helm.Maps("parameters")
                .Select(one => new HelmParameter(
                    one.At("name") as string ?? "",
                    one.At("value") as string ?? one.Text("value"),
                    one.At("forceString") is true
                )),
        ];
        if (parameters.Count > 0)
        {
            layers.Add(new() { Parameters = parameters });
        }

        if (helm.List("fileParameters").Count > 0)
        {
            _notes.Add("harness does not apply the application's fileParameters");
        }

        return layers;
    }

    private HelmLayer? FileOf(string file, string? chart, bool optional)
    {
        var shown = HelmSource.Strip(KubernetesFields.Clip(file));
        var path = file.Replace(NameVariable, _application.View.Name, StringComparison.Ordinal);
        if (path.Contains("://", StringComparison.Ordinal))
        {
            _notes.Add($"the value file {shown} is somewhere else, and harness does not fetch it");
            return null;
        }

        if (path is ['$', ..])
        {
            return Referenced(path, shown, optional);
        }

        // from the root of what the chart is in
        var rooted = path is ['/', ..];
        if (ArgoFolder.Combine(rooted ? "" : chart ?? "", path.TrimStart('/')) is not { } inside)
        {
            _notes.Add($"the value file {shown} is outside the repository and is not read");
            return null;
        }

        return chart is null
            ? new() { Inside = inside, Optional = optional }
            : new() { File = inside, Optional = optional };
    }

    /// <summary>A value file of another source, <c>$name/path</c> from the root of its repository.</summary>
    private HelmLayer? Referenced(string path, string shown, bool optional)
    {
        var slash = path.IndexOf('/', StringComparison.Ordinal);
        var name = slash < 0 ? path[1..] : path[1..slash];
        var source = _application.View.Sources.FirstOrDefault(one => one.Ref == name);
        var file = slash < 0 ? null : ArgoFolder.Combine("", path[(slash + 1)..]);
        if (source is null || file is null)
        {
            _notes.Add($"the value file {shown} names no source of the application and is not used");
            return null;
        }

        var there = _repository.Files.Contains(file);
        if (source.Assumed || source.Kind is ArgoSourceKinds.Chart or ArgoSourceKinds.External)
        {
            if (!there)
            {
                _notes.Add($"the value file {shown} is in {source.Repository}, which harness does not fetch");
                return null;
            }

            _notes.Add($"the value file {shown} is taken from this repository, which has a file at that path");
        }

        return new() { File = file, Optional = optional };
    }
}
