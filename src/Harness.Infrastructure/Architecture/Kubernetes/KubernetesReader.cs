using System.Globalization;
using System.Text;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>A YAML document to read. Its text can hold the values of a Secret: it is printed nowhere.</summary>
/// <param name="File">Where it came from, as results name it.</param>
internal sealed record KubernetesDocument(string File, string Text)
{
    public override string ToString() => $"KubernetesDocument {{ File = {File} }}";
}

/// <summary>What one set of documents may grow to; they are untrusted.</summary>
internal sealed record KubernetesLimits
{
    public int Resources { get; init; } = 2_000;

    public int Links { get; init; } = 10_000;

    /// <summary>Entries of one list of facts, such as ports.</summary>
    public int Facts { get; init; } = 50;

    /// <summary>What reading the documents may take, apart from what made them.</summary>
    public HelmLimits Work { get; init; } = new() { Time = TimeSpan.FromSeconds(10) };
}

/// <summary>
/// Resources, their links, and the YAML of each declared one as UTF-8. The values of Secrets were taken out before
/// anything was put here, so it may be kept.
/// </summary>
internal sealed record KubernetesSet(
    IReadOnlyList<KubernetesResource> Resources,
    IReadOnlyList<KubernetesLink> Links,
    IReadOnlyDictionary<string, byte[]> Yaml
)
{
    /// <summary>The namespace most resources are in.</summary>
    public string Namespace { get; init; } = "";

    /// <summary>Documents that are no resources, by file.</summary>
    public IReadOnlyList<HelmFailure> Failures { get; init; } = [];

    /// <summary>Whether a limit left something out.</summary>
    public bool Cut { get; init; }

    /// <summary>What is likely to cause trouble; a reference counts only when everything was read.</summary>
    public IReadOnlyList<KubernetesProblem> Problems { get; init; } = [];
}

/// <summary>A resource and its document, without the values of Secrets.</summary>
internal sealed record KubernetesItem(KubernetesResource Resource, Table Body)
{
    public string Api => KubernetesKinds.Api(Resource.ApiVersion, Resource.Kind);
}

/// <summary>
/// Turns YAML documents into the resources and links of a graph. It does not care who made them: a rendered chart gives
/// them, and plain manifests can.
/// </summary>
internal sealed class KubernetesReader
{
    private readonly KubernetesLimits _limits;
    private readonly HelmBudget _budget;
    private readonly string _namespace;
    private readonly List<(string File, Table Body, byte[] Yaml)> _documents = [];
    private readonly List<HelmFailure> _failures = [];
    private bool _cut;

    private KubernetesReader(string space, KubernetesLimits limits, CancellationToken token)
    {
        _namespace = space;
        _limits = limits;
        _budget = new(limits.Work, token);
    }

    /// <param name="documents">In the order the resources are to have.</param>
    /// <param name="space">The namespace of a resource that names none.</param>
    /// <param name="limits">The usual ones when null.</param>
    /// <param name="token">Ends the work.</param>
    public static KubernetesSet Read(
        IEnumerable<KubernetesDocument> documents,
        string space,
        KubernetesLimits? limits,
        CancellationToken token
    )
    {
        var reader = new KubernetesReader(space, limits ?? new(), token);
        // up to the first that reaches a limit
        _ = documents.All(reader.Document);
        return reader.Finish();
    }

    /// <summary>Adds one document; false when a limit is reached.</summary>
    private bool Document(KubernetesDocument document)
    {
        try
        {
            switch (HelmYamlReader.Read(document.Text, _budget))
            {
                case null:
                    return true;
                case Table table:
                    return Add(document.File, table, 0);
                default:
                    return Fail(document.File, "a document in it is not a table of keys and values");
            }
        }
        catch (HelmException error) when (error.Kind is HelmFailureKinds.Limit)
        {
            _cut = true;
            _failures.Add(new(document.File, HelmFailureKinds.Limit, error.Message));
            return false;
        }
        catch (HelmException)
        {
            // the reason can quote the document, and that can hold a Secret
            return Fail(document.File, "a document in it is not YAML that harness can read");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return Fail(document.File, $"harness failed to read a document in it ({error.GetType().Name})");
        }
    }

    private bool Fail(string file, string reason)
    {
        _failures.Add(new(file, HelmFailureKinds.Unknown, reason));
        return true;
    }

    private bool Add(string file, Table table, int depth)
    {
        HelmBudget.Stack();
        var kind = table.Text("kind").Trim();
        if (kind.EndsWith("List", StringComparison.Ordinal) && table.At("items") is List<object?> items)
        {
            foreach (var item in items.OfType<Table>())
            {
                Table one = new(item, StringComparer.Ordinal);
                if (kind.Length > "List".Length)
                {
                    // the items of a SecretList need not say what they are
                    one.TryAdd("kind", kind[..^"List".Length]);
                    one.TryAdd("apiVersion", table.At("apiVersion"));
                }

                if (!Add(file, one, depth + 1))
                {
                    return false;
                }
            }

            return true;
        }

        if (kind.Length is 0)
        {
            return Fail(file, "a document in it has no kind, so it is no Kubernetes resource");
        }

        if (_documents.Count >= _limits.Resources)
        {
            _cut = true;
            _failures.Add(
                new(
                    file,
                    HelmFailureKinds.Limit,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"harness lists at most {_limits.Resources} resources; the rest is left out from here"
                    )
                )
            );
            return false;
        }

        // from here on the values of Secrets are gone
        var body = KubernetesSecrets.Clean(table, _budget);
        _documents.Add((file, body, Encoding.UTF8.GetBytes(GoYaml.Write(body, _budget) ?? "")));
        return true;
    }

    private KubernetesSet Finish()
    {
        var home = _documents
            .Select(one => Space(one.Body))
            .OfType<string>()
            .GroupBy(space => space, StringComparer.Ordinal)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .Select(group => group.Key)
            .FirstOrDefault(_namespace);
        var ids = new KubernetesIds(home);
        Dictionary<string, byte[]> yaml = new(StringComparer.Ordinal);
        List<KubernetesItem> items = [];
        foreach (var (file, body, text) in _documents)
        {
            var resource = Describe(file, body, ids);
            yaml.Add(resource.Id, text);
            items.Add(new(resource, body));
        }

        var linker = new KubernetesLinker(items, ids, _limits, _budget);
        try
        {
            linker.Run();
        }
        catch (HelmException error)
        {
            _cut = true;
            _failures.Add(new("", HelmFailureKinds.Limit, "linking the resources stopped: " + error.Message));
        }

        var links = linker.Links();
        return new([.. items.Select(item => item.Resource), .. linker.Added], links, yaml)
        {
            Namespace = home,
            Failures = _failures,
            Cut = _cut || linker.Cut,
            Problems = KubernetesProblems.Read(items, linker.Added, links, home),
        };
    }

    /// <summary>The namespace of a resource; null for one of the whole cluster.</summary>
    private string? Space(Table body)
    {
        var kind = body.Text("kind").Trim();
        if (KubernetesKinds.Find(KubernetesKinds.Api(body.Text("apiVersion"), kind), kind) is { Cluster: true })
        {
            return null;
        }

        return KubernetesFields.Filled(body.Text("metadata", "namespace")) ?? _namespace;
    }

    private KubernetesResource Describe(string file, Table body, KubernetesIds ids)
    {
        var kind = body.Text("kind").Trim();
        var version = body.Text("apiVersion");
        var api = KubernetesKinds.Api(version, kind);
        var known = KubernetesKinds.Find(api, kind);
        var space = Space(body);
        var name = body.Text("metadata", "name");
        if (name.Length is 0)
        {
            name = body.Text("metadata", "generateName") is { Length: > 0 } start ? start + "*" : "(unnamed)";
        }

        var pod = KubernetesPod.Of(kind, body);
        var spec = body.Map("spec");
        return new(
            ids.New(api, kind, space, name),
            kind,
            name,
            known?.Group ?? (pod is null ? KubernetesGroups.Other : KubernetesGroups.Workload)
        )
        {
            ApiVersion = version,
            Namespace = space,
            Known = known is not null,
            File = file,
            Hook = KubernetesFields.Filled(body.Text("metadata", "annotations", "helm.sh/hook")),
            Type = kind switch
            {
                "Service" when api.Length is 0 => KubernetesFields.Filled(spec.Text("type")) ?? "ClusterIP",
                "Secret" => KubernetesFields.Filled(body.Text("type")) ?? "Opaque",
                _ => null,
            },
            Replicas = pod is null ? null : KubernetesFields.Filled(spec.Text("replicas")),
            Schedule = kind is "CronJob" ? KubernetesFields.Filled(spec.Text("schedule")) : null,
            Storage = kind switch
            {
                "PersistentVolumeClaim" => KubernetesFields.Filled(spec.Text("resources", "requests", "storage")),
                "PersistentVolume" => KubernetesFields.Filled(spec.Text("capacity", "storage")),
                _ => null,
            },
            Images = [.. (pod?.Images ?? []).Take(_limits.Facts)],
            Ports = [.. Ports(kind, api, spec, pod).Take(_limits.Facts)],
            Hosts = [.. KubernetesHosts.Of(kind, spec).Distinct(StringComparer.Ordinal).Take(_limits.Facts)],
            Keys =
                api.Length is 0 && kind is "ConfigMap" or "Secret"
                    ?
                    [
                        .. new string[] { "data", "stringData", "binaryData" }
                            .SelectMany(field => body.Map(field)?.Keys.ToArray() ?? [])
                            .Distinct(StringComparer.Ordinal)
                            .Order(StringComparer.Ordinal)
                            .Take(_limits.Facts)
                            .Select(key => KubernetesFields.Clip(key)),
                    ]
                    : [],
        };
    }

    private static IEnumerable<KubernetesPort> Ports(string kind, string api, Table? spec, KubernetesPod? pod)
    {
        if (pod is not null)
        {
            return pod.Ports;
        }

        return (kind, api) switch
        {
            ("Service", "") => spec.Maps("ports")
                .Select(port => new KubernetesPort(port.Text("name"), port.Text("port"), Protocol(port))
                {
                    Target = KubernetesFields.Filled(port.Text("targetPort")) ?? port.Text("port"),
                }),
            ("Gateway", KubernetesKinds.Gateway) => spec.Maps("listeners")
                .Select(port => new KubernetesPort(port.Text("name"), port.Text("port"), Protocol(port))),
            _ => [],
        };
    }

    internal static string Protocol(Table port) => KubernetesFields.Filled(port.Text("protocol")) ?? "TCP";
}

/// <summary>Gives resources their ids; two resources that say they are the same one get different ids.</summary>
internal sealed class KubernetesIds(string home)
{
    private readonly HashSet<string> _taken = new(StringComparer.Ordinal);

    public string New(string api, string kind, string? space, string name)
    {
        var id =
            kind
            + (api.Length > 0 ? "." + api : "")
            + (space is null || space.Equals(home, StringComparison.Ordinal) ? "/" : $"/{space}/")
            + name;
        var unique = id;
        var number = 1;
        while (!_taken.Add(unique))
        {
            number++;
            unique = string.Create(CultureInfo.InvariantCulture, $"{id}~{number}");
        }

        return unique;
    }
}
