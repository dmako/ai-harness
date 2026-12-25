using System.Text.RegularExpressions;
using Harness.Infrastructure.Architecture.Helm;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// Takes out of an Argo CD document what may be secret: the values an application gives its chart or plugin, whatever
/// their names, as nobody can tell which of them end up in a Secret; and the login an address may carry. Keys stay, and
/// so do switches (true and false).
/// </summary>
internal static partial class ArgoSecrets
{
    public const string Api = "argoproj.io";

    /// <summary>Whether a document is one of those whose values are hidden.</summary>
    public static bool Is(Table document) =>
        document.Text("kind").Trim() is "Application" or "ApplicationSet" or "AppProject"
        && KubernetesKinds.Api(document.Text("apiVersion"), "") is Api;

    public static Table Clean(Table document, HelmBudget budget)
    {
        HelmBudget.Stack();
        Table clean = new(StringComparer.Ordinal);
        foreach (var (key, value) in document)
        {
            budget.Value();
            clean[key] = (key, value) switch
            {
                // of a chart, also as the text of a whole value file; a piece of an application as text; of a generator
                ("valuesObject" or "values" or "templatePatch", _) => Hide(value, budget),
                ("repoURL", string address) => HelmSource.Strip(address),
                ("parameters" or "env" or "extVars" or "tlas", List<object?> list) => list.ConvertAll<object?>(one =>
                    one is Table table ? Named(table, budget) : KubernetesSecrets.Hidden
                ),
                (_, string or double) when PlainCredentials.Suspicious(key, value) => KubernetesSecrets.Hidden,
                _ => Copy(value, budget),
            };
        }

        return clean;
    }

    private static object? Copy(object? value, HelmBudget budget)
    {
        HelmBudget.Stack();
        budget.Value();
        return value switch
        {
            Table table => Clean(table, budget),
            List<object?> list => list.ConvertAll(one => Copy(one, budget)),
            string text => WithoutLogin(text),
            _ => value,
        };
    }

    /// <summary>A parameter by its name; the rest of it is its value in one form or another.</summary>
    private static Table Named(Table table, HelmBudget budget)
    {
        Table clean = new(StringComparer.Ordinal);
        foreach (var (key, value) in table)
        {
            budget.Value();
            clean[key] = key is "name" or "forceString" or "code" ? Copy(value, budget) : Hide(value, budget);
        }

        return clean;
    }

    private static object? Hide(object? value, HelmBudget budget)
    {
        HelmBudget.Stack();
        budget.Value();
        return value switch
        {
            Table table => table.ToDictionary(
                pair => pair.Key,
                pair => Hide(pair.Value, budget),
                StringComparer.Ordinal
            ),
            List<object?> list => list.ConvertAll(one => Hide(one, budget)),
            null or bool => value,
            _ => KubernetesSecrets.Hidden,
        };
    }

    /// <summary>A text without the user, password and query of the addresses in it.</summary>
    public static string WithoutLogin(string text) =>
        text.Contains("://", StringComparison.Ordinal) ? Query().Replace(Login().Replace(text, "://"), "$1") : text;

    [GeneratedRegex(@"://[^\s""'<>]*@", RegexOptions.CultureInvariant)]
    private static partial Regex Login();

    [GeneratedRegex(@"(://[^\s""'<>?]*)\?[^\s""'<>]*", RegexOptions.CultureInvariant)]
    private static partial Regex Query();
}
