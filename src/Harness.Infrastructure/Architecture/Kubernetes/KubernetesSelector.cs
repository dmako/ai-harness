using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>Chooses pods by their labels: every label and every expression has to fit.</summary>
internal sealed class KubernetesSelector
{
    private readonly List<(string Key, string Operator, List<string> Values)> _rules = [];

    /// <summary>Whether it asks for nothing and so fits every pod.</summary>
    public bool All => _rules.Count is 0;

    /// <summary>The plain labels of a Service; null when it selects nothing.</summary>
    public static KubernetesSelector? Labels(Table? labels)
    {
        if (labels is not { Count: > 0 })
        {
            return null;
        }

        var selector = new KubernetesSelector();
        selector.Add(labels);
        return selector;
    }

    /// <summary><c>matchLabels</c> with <c>matchExpressions</c>; an empty one fits every pod, null is none.</summary>
    public static KubernetesSelector? Full(Table? table)
    {
        if (table is null)
        {
            return null;
        }

        var selector = new KubernetesSelector();
        selector.Add(table.Map("matchLabels") ?? []);
        foreach (var rule in table.Maps("matchExpressions"))
        {
            selector._rules.Add(
                (rule.Text("key"), rule.Text("operator"), [.. rule.List("values").Select(KubernetesFields.Text)])
            );
        }

        return selector;
    }

    private void Add(Table labels)
    {
        foreach (var (key, value) in labels)
        {
            _rules.Add((key, "In", [KubernetesFields.Text(value)]));
        }
    }

    public bool Fits(Table? labels) =>
        _rules.TrueForAll(rule =>
        {
            var has = labels?.ContainsKey(rule.Key) is true;
            var fits = has && rule.Values.Contains(labels.Text(rule.Key), StringComparer.Ordinal);
            return rule.Operator switch
            {
                "In" => fits,
                "NotIn" => !fits,
                "Exists" => has,
                "DoesNotExist" => !has,
                _ => false,
            };
        });

    /// <summary>As kubectl writes it: <c>app=web,tier in (a,b)</c>.</summary>
    public override string ToString() =>
        string.Join(
            ',',
            _rules
                .OrderBy(rule => rule.Key, StringComparer.Ordinal)
                .Select(rule =>
                    rule.Operator switch
                    {
                        "In" when rule.Values is [var one] => $"{rule.Key}={one}",
                        "In" => $"{rule.Key} in ({string.Join(',', rule.Values)})",
                        "NotIn" => $"{rule.Key} notin ({string.Join(',', rule.Values)})",
                        "Exists" => rule.Key,
                        "DoesNotExist" => "!" + rule.Key,
                        _ => $"{rule.Key} {rule.Operator}",
                    }
                )
        );
}
