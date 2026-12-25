using System.Text;
using Harness.Core.Architecture;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Architecture.Helm.Engine;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// What differs between two sets of resources. It works on the YAML that a <see cref="KubernetesSet"/> keeps, so it has
/// no value of a Secret and cannot say whether one differs.
/// </summary>
internal sealed class KubernetesComparer
{
    /// <summary>Fields named for one resource; a reader opens the YAML for more.</summary>
    private const int MostFields = 100;

    /// <summary>Fields named in one comparison.</summary>
    private const int MostTotal = 5_000;

    private readonly HelmBudget _budget;
    private readonly KubernetesSet _from;
    private readonly KubernetesSet _to;
    private int _total;

    private KubernetesComparer(KubernetesSet from, KubernetesSet to, CancellationToken token)
    {
        (_from, _to) = (from, to);
        _budget = new(new() { Time = TimeSpan.FromSeconds(10) }, token);
    }

    public static (IReadOnlyList<KubernetesChange> Changes, int Same, IReadOnlyList<string> Secrets) Compare(
        KubernetesSet from,
        KubernetesSet to,
        CancellationToken token
    ) => new KubernetesComparer(from, to, token).Run();

    private (IReadOnlyList<KubernetesChange> Changes, int Same, IReadOnlyList<string> Secrets) Run()
    {
        List<KubernetesChange> changes = [];
        List<string> secrets = [];
        var same = 0;
        var pairs = Pairs(out var added);
        foreach (var (one, other) in pairs)
        {
            if (other is null)
            {
                changes.Add(new("removed", one.Kind, one.Name, one.Group) { FromId = one.Id });
                continue;
            }

            if (one is { Kind: "Secret", ApiVersion: "v1" })
            {
                secrets.Add(one.Id);
            }

            var (fields, cut) = Fields(one, other);
            if (fields.Count is 0 && !cut)
            {
                same++;
                continue;
            }

            changes.Add(
                new("changed", other.Kind, other.Name, other.Group)
                {
                    FromId = one.Id,
                    ToId = other.Id,
                    Fields = fields,
                    Cut = cut,
                }
            );
        }

        changes.AddRange(
            added.Select(one => new KubernetesChange("added", one.Kind, one.Name, one.Group) { ToId = one.Id })
        );
        return (changes, same, secrets);
    }

    /// <summary>
    /// The declared resources of the first set, each with its counterpart: the one with the same id, else the only one
    /// left of that kind and name, which then is in another namespace.
    /// </summary>
    private List<(KubernetesResource One, KubernetesResource? Other)> Pairs(out List<KubernetesResource> added)
    {
        var from = Declared(_from);
        var to = Declared(_to).ToDictionary(one => one.Id, StringComparer.Ordinal);
        var ids = from.Select(one => one.Id).ToHashSet(StringComparer.Ordinal);
        var alone = from.Where(one => !to.ContainsKey(one.Id)).ToLookup(Named);
        var free = to.Values.Where(one => !ids.Contains(one.Id)).ToLookup(Named);
        List<(KubernetesResource One, KubernetesResource? Other)> pairs = [];
        foreach (var one in from)
        {
            var other =
                to.GetValueOrDefault(one.Id)
                ?? (alone[Named(one)].Count() is 1 && free[Named(one)].Count() is 1 ? free[Named(one)].Single() : null);
            pairs.Add((one, other));
        }

        var matched = pairs.Select(pair => pair.Other?.Id).ToHashSet(StringComparer.Ordinal);
        added = [.. to.Values.Where(one => !matched.Contains(one.Id))];
        return pairs;

        static List<KubernetesResource> Declared(KubernetesSet set) =>
            [.. set.Resources.Where(one => one.Origin is KubernetesOrigins.Declared)];

        static (string Api, string Kind, string Name) Named(KubernetesResource one) =>
            (KubernetesKinds.Api(one.ApiVersion, one.Kind), one.Kind, one.Name);
    }

    private (List<KubernetesFieldChange> Fields, bool Cut) Fields(KubernetesResource one, KubernetesResource other)
    {
        List<KubernetesFieldChange> fields = [];
        var (left, right) = (_from.Yaml[one.Id], _to.Yaml[other.Id]);
        if (left.AsSpan().SequenceEqual(right))
        {
            return (fields, false);
        }

        if (_total >= MostTotal)
        {
            return (fields, true);
        }

        try
        {
            var (first, second) = (Read(left), Read(right));
            // each in the namespace of its environment: that alone is no change
            if (one.Namespace == _from.Namespace && other.Namespace == _to.Namespace)
            {
                first.Map("metadata")?.Remove("namespace");
                second.Map("metadata")?.Remove("namespace");
            }

            var complete = Differ("", first, second, fields);
            _total += fields.Count;
            return (fields, !complete);
        }
        catch (HelmException)
        {
            // too much to compare field by field
            return ([], true);
        }
    }

    private Table? Read(byte[] yaml) => HelmYamlReader.Read(Encoding.UTF8.GetString(yaml), _budget) as Table;

    /// <summary>Adds what differs; false when there is no room for more.</summary>
    private bool Differ(string path, object? left, object? right, List<KubernetesFieldChange> fields)
    {
        HelmBudget.Stack();
        _budget.Value();
        switch (left, right)
        {
            case (Table one, Table two):
                return one
                    .Keys.Union(two.Keys, StringComparer.Ordinal)
                    .Order(StringComparer.Ordinal)
                    .All(key =>
                        Differ(
                            Join(path, key),
                            one.TryGetValue(key, out var first) ? first : Absent,
                            two.TryGetValue(key, out var second) ? second : Absent,
                            fields
                        )
                    );
            case (List<object?> one, List<object?> two):
                return Named(one) is { } first && Named(two) is { } second
                    ? first
                        .Keys.Union(second.Keys, StringComparer.Ordinal)
                        .All(name =>
                            Differ(
                                $"{path}[{KubernetesFields.Clip(name)}]",
                                first.GetValueOrDefault(name) ?? Absent,
                                second.GetValueOrDefault(name) ?? Absent,
                                fields
                            )
                        )
                    : Enumerable
                        .Range(0, Math.Max(one.Count, two.Count))
                        .All(at =>
                            Differ(
                                $"{path}[{HelmYamlReader.Number(at)}]",
                                at < one.Count ? one[at] : Absent,
                                at < two.Count ? two[at] : Absent,
                                fields
                            )
                        );
            default:
                if (Equals(left, right))
                {
                    return true;
                }

                if (fields.Count >= MostFields)
                {
                    return false;
                }

                fields.Add(
                    left is string before && right is string after
                        ? Texts(path, before, after)
                        : new(path, Show(left), Show(right))
                );
                return true;
        }
    }

    private static readonly object Absent = new();

    private static string Join(string path, string key)
    {
        var name = KubernetesFields.Clip(key);
        if (name.AsSpan().ContainsAny("./[] "))
        {
            return $"{path}[{name}]";
        }

        return path.Length > 0 ? $"{path}.{name}" : name;
    }

    /// <summary>A list whose items all have a name of their own is compared by it, such as containers and variables.</summary>
    private static Dictionary<string, Table>? Named(List<object?> list)
    {
        Dictionary<string, Table> named = new(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (
                item is not Table table
                || table.GetValueOrDefault("name") is not string name
                || !named.TryAdd(name, table)
            )
            {
                return null;
            }
        }

        return named;
    }

    /// <summary>Long texts, such as a configuration file, are shown from a little before where they part.</summary>
    private static KubernetesFieldChange Texts(string path, string left, string right)
    {
        const int Before = 40;
        var start =
            Math.Max(left.Length, right.Length) > KubernetesFields.MostText
                ? Math.Max(0, left.AsSpan().CommonPrefixLength(right) - Before)
                : 0;
        return new(path, From(left), From(right));

        string From(string text) => (start > 0 ? "…" : "") + KubernetesFields.Clip(text[start..]);
    }

    private string? Show(object? value) =>
        value switch
        {
            _ when ReferenceEquals(value, Absent) => null,
            null => "null",
            string or double or bool => KubernetesFields.Text(value),
            _ => KubernetesFields.Clip(GoJson.Write(value, _budget) ?? ""),
        };
}
