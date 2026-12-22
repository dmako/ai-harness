namespace Harness.Infrastructure.Configuration;

/// <summary>Values as a config.toml line writes them: basic strings with escapes, and lists of them.</summary>
internal static class TomlValues
{
    internal static string Toml(string value) =>
        "\""
        + value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal)
        + "\"";

    internal static string Toml(IEnumerable<string> values) => "[" + string.Join(", ", values.Select(Toml)) + "]";
}
