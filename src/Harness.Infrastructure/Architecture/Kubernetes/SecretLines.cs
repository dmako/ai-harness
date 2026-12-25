using System.Text.RegularExpressions;
using Harness.Infrastructure.Architecture.Helm;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// The lines of a YAML file as somebody wrote them, without the values of Secrets, the values that an application of
/// Argo CD gives, and logins in addresses. It goes by lines, as a piece of the file is shown, and rather hides too much.
/// </summary>
internal static partial class SecretLines
{
    public static string[] Hide(string[] lines)
    {
        var shown = new string[lines.Length];
        var start = 0;
        for (var at = 1; at <= lines.Length; at++)
        {
            if (at == lines.Length || Separator().IsMatch(lines[at]))
            {
                Document(lines, start, at, shown);
                start = at;
            }
        }

        return shown;
    }

    private static void Document(string[] lines, int start, int end, string[] shown)
    {
        var text = string.Join('\n', lines[start..end]);
        var argo = text.Contains(ArgoSecrets.Api, StringComparison.Ordinal);
        var secret = KubernetesSecrets.HoldsSecret(text);
        // a Secret may name Argo CD too, in a label
        var names = !secret && ArgoDocument().IsMatch(text);
        Regex? fields = secret ? Data() : null;
        fields = argo ? Given() : fields;
        var block = -1;
        Below below = new(-1, opaque: false, names: false);
        for (var at = start; at < end; at++)
        {
            var line = ArgoSecrets.WithoutLogin(lines[at]);
            var indent = line.Length - line.AsSpan().TrimStart().Length;
            // the entries of a list may stand as far left as its key
            if (block >= 0 && (indent > block || indent == line.Length || (indent == block && line[indent] is '-')))
            {
                shown[at] = below.Value(line, indent);
                continue;
            }

            block = -1;
            if (argo && Address().Match(line) is { Success: true } address)
            {
                line = address.Groups[1].Value + HelmSource.Strip(address.Groups[2].Value);
            }

            if (fields?.Match(line) is { Success: true } field)
            {
                block = field.Groups["indent"].Length;
                var rest = field.Groups["rest"].Value.Trim();
                below = new(
                    field.Groups["field"].Index,
                    opaque: Holds(rest),
                    names: names
                        && field.Groups["field"].Value.Trim('"', '\'') is "parameters" or "env" or "extVars" or "tlas"
                );
                line = rest.Length > 0 ? field.Groups["key"].Value + " " + KubernetesSecrets.Hidden : line;
            }
            else if (fields is not null && Inside(argo).Match(line) is { Success: true } inside)
            {
                // in braces, or the whole resource that kubectl keeps in an annotation: nothing after it is shown
                block = indent;
                below = new(indent, opaque: true, names: false);
                line = inside.Value + " " + KubernetesSecrets.Hidden;
            }

            shown[at] = line;
        }
    }

    /// <summary>Whether what follows a key is its value, so that deeper lines go on with it and have no keys.</summary>
    private static bool Holds(string rest) => rest is not ("" or ['#', ..]);

    /// <summary>
    /// The lines below such a field. Keys stay, but only where a line can be nothing else: the lines of a text, in a
    /// block or over several lines, may look like keys and are hidden whole. The name of a parameter stays where it is
    /// one, directly in an entry of the application's own list.
    /// </summary>
    private sealed class Below(int column, bool opaque, bool names)
    {
        /// <summary>Where the last key stands; the lines of its value are deeper.</summary>
        private int _key = column;

        /// <summary>Lines deeper than this one are a text; -1 when they are not.</summary>
        private int _text = opaque ? column : -1;

        /// <summary>Where the list's dashes and the keys of its entry stand, or -1.</summary>
        private int _dash = -1;
        private int _entry = -1;
        private bool _begun;

        public string Value(string line, int indent)
        {
            if (indent == line.Length)
            {
                return line;
            }

            var hidden = line[..indent] + KubernetesSecrets.Hidden;
            if (_text >= 0 && indent > _text)
            {
                return hidden;
            }

            _text = -1;
            if (line[indent] is '#')
            {
                return hidden;
            }

            var dash = line[indent] is '-';
            if (!_begun)
            {
                _begun = true;
                _dash = dash ? indent : -1;
            }

            if (Entry().Match(line) is not { Success: true } entry)
            {
                _text = dash ? indent : Math.Min(_key, indent - 1);
                _entry = dash && indent == _dash ? -1 : _entry;
                return hidden;
            }

            var name = entry.Groups["name"];
            var value = entry.Groups["value"].Value.Trim();
            _key = name.Index;
            if (dash && indent == _dash)
            {
                _entry = _key;
            }

            if (Holds(value))
            {
                _text = _key;
            }

            return value is "" || (names && _key == _entry && name.Value is "name" && Plain().IsMatch(value))
                ? line
                : entry.Groups["key"].Value + " " + KubernetesSecrets.Hidden;
        }
    }

    private static Regex Inside(bool argo) => argo ? GivenInside() : DataInside();

    [GeneratedRegex(
        """\A.*?(?:[{,]\s*["']?(?:data|stringData|binaryData)|last-applied-configuration)["']?\s*:""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex DataInside();

    [GeneratedRegex(
        """\A.*?(?:[{,]\s*["']?(?:valuesObject|values|parameters|env|extVars|tlas|templatePatch|stringData|data|binaryData)|last-applied-configuration)["']?\s*:""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex GivenInside();

    [GeneratedRegex(
        """\A(?<key>(?<indent>\s*)(?:-\s+)?(?<field>["']?(?:data|stringData|binaryData)["']?)\s*:)(?<rest>.*)\z""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Data();

    [GeneratedRegex(
        """\A(?<key>(?<indent>\s*)(?:-\s+)?(?<field>["']?(?:valuesObject|values|parameters|env|extVars|tlas|templatePatch|stringData|data|binaryData)["']?)\s*:)(?<rest>.*)\z""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Given();

    [GeneratedRegex(
        """\A(?<key>\s*(?:-\s+)?(?<name>[\w./-]+|"[\w./-]+"|'[\w./-]+')\s*:)(?:\s+(?<value>.*))?\z""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Entry();

    /// <summary>A name on its line, without a comment behind it.</summary>
    [GeneratedRegex("""\A(?:"[^"#]+"|'[^'#]+'|[^\s"'#{}\[|>&*!%@`][^#]*)\z""", RegexOptions.CultureInvariant)]
    private static partial Regex Plain();

    /// <summary>One of Argo CD's own resources, and not one that only has a label or an annotation of it.</summary>
    [GeneratedRegex("""^apiVersion\s*:\s*["']?argoproj\.io/""", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ArgoDocument();

    [GeneratedRegex("""\A---(?:\s|\z)""", RegexOptions.CultureInvariant)]
    private static partial Regex Separator();

    [GeneratedRegex("""\A(\s*(?:-\s+)?["']?repoURL["']?\s*:\s*)(\S.*)\z""", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
