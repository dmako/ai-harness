using System.Text.RegularExpressions;
using Harness.Infrastructure.Architecture.Helm;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// Takes the values of Secrets out of a document and leaves the keys. It copies: nothing of the original is kept. Not
/// only a plain Secret has them: one can be an item of a list, a part of another resource (what an operator is to
/// create), the template of an ExternalSecret, or text, such as the annotation in which kubectl keeps a whole resource.
/// </summary>
internal static partial class KubernetesSecrets
{
    /// <summary>Stands for every value taken out, whatever its length, also for an empty one.</summary>
    public const string Hidden = "(hidden)";

    private const string LastApplied = "kubectl.kubernetes.io/last-applied-configuration";

    /// <param name="document">A document or an item of a list.</param>
    public static Table Clean(Table document, HelmBudget budget)
    {
        if (Is(document))
        {
            return Secret(document, budget);
        }

        var clean = Map(
            document,
            budget,
            KubernetesKinds.Api(document.Text("apiVersion"), "")
                is KubernetesKinds.ExternalSecrets
                    or KubernetesKinds.SealedSecrets
        );
        return ArgoSecrets.Is(clean) ? ArgoSecrets.Clean(clean, budget) : clean;
    }

    public static bool Is(Table document) =>
        document.GetValueOrDefault("kind") is string kind
        && kind.Trim().Equals("Secret", StringComparison.OrdinalIgnoreCase);

    private static bool IsList(Table table) =>
        table.GetValueOrDefault("kind") is string kind
        && kind.Trim().Equals("SecretList", StringComparison.OrdinalIgnoreCase);

    /// <summary>The texts that a document holds as values of Secrets, as they stand there.</summary>
    public static void Collect(object? value, ISet<string> found, bool secret = false)
    {
        HelmBudget.Stack();
        switch (value)
        {
            case Table table:
                var whole = Is(table) && Whole(table);
                foreach (var (key, inner) in table)
                {
                    var hidden =
                        secret || (whole && !Open(key)) || key is "stringData" || (key is "items" && IsList(table));
                    Collect(inner, found, hidden);
                }

                break;
            case List<object?> list:
                foreach (var inner in list)
                {
                    Collect(inner, found, secret);
                }

                break;
            case not null when secret && (value as string ?? KubernetesFields.Text(value)) is { Length: > 0 } text:
                found.Add(text);
                break;
        }
    }

    /// <summary>What may stay of a Secret; anything else of it, a misspelt <c>data</c> too, only keeps its keys.</summary>
    private static bool Open(string key) => key is "apiVersion" or "kind" or "metadata" or "type" or "immutable";

    /// <summary>A mere reference has a kind and a name, and no metadata.</summary>
    private static bool Whole(Table table) =>
        table.ContainsKey("metadata") || table.ContainsKey("data") || table.ContainsKey("stringData");

    private static Table Secret(Table table, HelmBudget budget)
    {
        Table clean = new(StringComparer.Ordinal);
        foreach (var (key, value) in table)
        {
            budget.Value();
            clean[key] = Open(key) ? Copy(value, budget, false) : Hide(value, budget);
        }

        return clean;
    }

    private static object Hide(object? value, HelmBudget budget)
    {
        if (value is not Table table)
        {
            return Hidden;
        }

        Table clean = new(StringComparer.Ordinal);
        foreach (var key in table.Keys)
        {
            budget.Value();
            clean[key] = Hidden;
        }

        return clean;
    }

    /// <param name="maker">Whether a <c>template</c> in it is the Secret to be made.</param>
    private static Table Map(Table table, HelmBudget budget, bool maker)
    {
        Table clean = new(StringComparer.Ordinal);
        foreach (var (key, value) in table)
        {
            budget.Value();
            clean[key] = (key, value) switch
            {
                ("stringData", _) => Hide(value, budget),
                (LastApplied, _) => Hidden,
                ("items", List<object?> items) when IsList(table) => items.ConvertAll<object?>(one =>
                    one is Table item ? Secret(item, budget) : Hidden
                ),
                ("template", Table template) when maker => Template(template, budget),
                _ => Copy(value, budget, maker),
            };
        }

        return clean;
    }

    /// <summary>The template of a Secret: its data, and texts that render to data.</summary>
    private static Table Template(Table template, HelmBudget budget)
    {
        Table clean = new(StringComparer.Ordinal);
        foreach (var (key, value) in template)
        {
            budget.Value();
            clean[key] = key switch
            {
                "data" or "stringData" => Hide(value, budget),
                "templateFrom" when value is List<object?> list => list.ConvertAll(one =>
                    one is Table from
                        ? Map(from, budget, false)
                            .ToDictionary(
                                pair => pair.Key,
                                pair => pair.Key is "literal" ? Hidden : pair.Value,
                                StringComparer.Ordinal
                            )
                        : Copy(one, budget, false)
                ),
                _ => Copy(value, budget, false),
            };
        }

        return clean;
    }

    private static object? Copy(object? value, HelmBudget budget, bool maker)
    {
        HelmBudget.Stack();
        budget.Value();
        switch (value)
        {
            case Table table:
                return Is(table) && Whole(table) ? Secret(table, budget) : Map(table, budget, maker);
            case List<object?> list:
                return list.ConvertAll(one => Copy(one, budget, maker));
            case string text when HoldsSecret(text):
                return Hidden;
            default:
                return value;
        }
    }

    /// <summary>Whether a text is, or contains, a Secret with data in YAML or JSON, also one quoted in another.</summary>
    internal static bool HoldsSecret(string text) =>
        text.Contains("secret", StringComparison.OrdinalIgnoreCase) && Kind().IsMatch(text) && Data().IsMatch(text);

    [GeneratedRegex(
        """kind[\\"']*[ \t]*:[ \t]*[\\"']*secret(list)?\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Kind();

    [GeneratedRegex("""data[\\"']*[ \t]*:""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Data();
}
