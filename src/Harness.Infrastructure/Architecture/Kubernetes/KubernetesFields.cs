using Harness.Infrastructure.Architecture.Helm;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>Looks into the values of a document; what is not there, or of another shape, is null or empty.</summary>
internal static class KubernetesFields
{
    /// <summary>The longest text taken into an answer that lists resources; a name in Kubernetes has at most 253.</summary>
    public const int MostText = 300;

    public static object? At(this Table? table, params ReadOnlySpan<string> path)
    {
        object? value = table;
        foreach (var key in path)
        {
            value = (value as Table)?.GetValueOrDefault(key);
        }

        return value;
    }

    public static Table? Map(this Table? table, params ReadOnlySpan<string> path) => table.At(path) as Table;

    public static List<object?> List(this Table? table, params ReadOnlySpan<string> path) =>
        table.At(path) as List<object?> ?? [];

    public static IEnumerable<Table> Maps(this Table? table, params ReadOnlySpan<string> path) =>
        table.List(path).OfType<Table>();

    /// <summary>A text, number or boolean as text; empty for anything else.</summary>
    public static string Text(this Table? table, params ReadOnlySpan<string> path) => Text(table.At(path));

    public static string Text(object? value) =>
        value switch
        {
            string text => Clip(text),
            double number => HelmYamlReader.Number(number),
            bool flag => flag ? "true" : "false",
            _ => "",
        };

    public static string? Filled(string text) => text.Length > 0 ? text : null;

    public static string Clip(string text, int most = MostText) => text.Length > most ? text[..most] + "…" : text;
}
