using System.Text.RegularExpressions;
using Harness.Infrastructure.Architecture.Helm;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>
/// Finds what looks like a credential written as plain text in YAML, and hides it. What is found is told by the path of
/// its key alone: the value leaves this class only to be looked for in lines that are about to be shown.
/// </summary>
internal static partial class PlainCredentials
{
    private const string Name = "name";
    private const string Hidden = KubernetesSecrets.Hidden;

    /// <summary>The longest key of a path that is repeated.</summary>
    private const int MostKey = 80;

    /// <summary>How much of a value is looked at.</summary>
    private const int MostText = 16_000;

    /// <summary>Shorter values are only looked for on the line of their key.</summary>
    private const int Telling = 4;

    /// <summary>How sure a key makes it.</summary>
    private enum Word
    {
        /// <summary>It says nothing.</summary>
        None,

        /// <summary>Often the name of a Secret or of a key in one: only a value that looks random counts.</summary>
        Maybe,

        /// <summary>A password, whatever it looks like.</summary>
        Password,
    }

    /// <summary>The paths of the keys that hold one, such as <c>mail.password</c> or <c>env[DB_PASSWORD]</c>.</summary>
    public static IReadOnlyList<string> Keys(Table values) =>
        [.. Find(values, "", false).Select(one => one.Path).Distinct(StringComparer.Ordinal)];

    private static IEnumerable<(string Path, string Key, string Value)> Find(object? value, string path, bool named)
    {
        HelmBudget.Stack();
        return value switch
        {
            Table table => Find(table, path, named),
            List<object?> list => list.SelectMany(item =>
                Find(item, $"{path}[{Shown((item as Table)?.At(Name) as string ?? "")}]", named)
            ),
            string text when Known(text) => [(path, "", text)],
            _ => [],
        };
    }

    /// <param name="named">Whether the table maps names to keys of a Secret, so that its texts are no values.</param>
    private static IEnumerable<(string Path, string Key, string Value)> Find(Table table, string path, bool named)
    {
        // an environment variable as Kubernetes writes it
        var given = table.At("value");
        var variable = table.At(Name) is string name && given is string or double && Is(name, given);
        if (variable)
        {
            yield return (path, "value", Text(given));
        }

        foreach (var (key, value) in table)
        {
            if (variable && key is "value")
            {
                continue;
            }

            var at = path.Length > 0 ? $"{path}.{Shown(key)}" : Shown(key);
            if (value is string or double && !named && Is(key, value))
            {
                yield return (at, key, Text(value));
                continue;
            }

            foreach (var inner in Find(value, at, named || Naming().IsMatch(key)))
            {
                yield return inner;
            }
        }
    }

    /// <summary>
    /// The keys of a plain Secret whose values are a credential as it is written; none when they only stand for one, or
    /// are encrypted.
    /// </summary>
    public static IReadOnlyList<string> InSecret(Table secret)
    {
        if (secret.ContainsKey("sops"))
        {
            return [];
        }

        return
        [
            .. Entries("stringData", text => text)
                .Concat(Entries("data", Decoded))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal),
        ];

        IEnumerable<string> Entries(string field, Func<string, string> read) =>
            from pair in secret.Map(field) ?? []
            let text = read(Text(pair.Value))
            where Known(text) || (Strength(pair.Key) is not Word.None || File().IsMatch(pair.Key)) && !Placeholder(text)
            select Shown(pair.Key);
    }

    private static string Decoded(string text)
    {
        var bytes = new byte[text.Length];
        return Convert.TryFromBase64String(text.ReplaceLineEndings(""), bytes, out var count)
            ? System.Text.Encoding.UTF8.GetString(bytes, 0, count)
            : "";
    }

    /// <summary>Keys that hold a credential as a file.</summary>
    [GeneratedRegex(@"\A(?:tls\.key|\.dockerconfigjson|\.dockercfg|ssh-privatekey|sshPrivateKey|kubeconfig)\z")]
    private static partial Regex File();

    /// <summary>Whether a value under this key looks like a credential.</summary>
    public static bool Suspicious(string key, object? value) => Is(key, value);

    private static string Text(object? value) => value as string ?? KubernetesFields.Text(value);

    private static bool Is(string key, object? value)
    {
        var text = Text(value);
        // the beginning says enough, and a value may have megabytes
        text = text.Length > MostText ? text[..MostText] : text;
        return Known(text)
            || Strength(key) switch
            {
                Word.Password => !Placeholder(text) && !Reference().IsMatch(text),
                Word.Maybe => value is string && !Placeholder(text) && Random(text),
                _ => false,
            };
    }

    private static Word Strength(string key) =>
        key switch
        {
            _ when Password().IsMatch(key) => Word.Password,
            _ when Secret().IsMatch(key) => Word.Maybe,
            _ => Word.None,
        };

    /// <summary>A text that is a credential by its form, or has one in it, whatever its key.</summary>
    private static bool Known(string text) =>
        text.Length >= 8
        && Form()
            .Matches(text.Length > MostText ? text[..MostText] : text)
            .Any(match => !Placeholder(match.Groups["value"].Value));

    /// <summary>What stands for a value that comes from elsewhere, or that everybody has to change.</summary>
    private static bool Placeholder(string text) =>
        string.IsNullOrWhiteSpace(text) || Empty().IsMatch(text.Trim().Trim('"', '\''));

    /// <summary>Letters and digits mixed as a generator does, not words joined to a name.</summary>
    private static bool Random(string text)
    {
        if (text.Length < 16 || text.Any(char.IsWhiteSpace) || Reference().IsMatch(text))
        {
            return false;
        }

        var digits = text.Count(char.IsAsciiDigit);
        // the times it goes from a letter to a digit or back: "service-account-2" once, "9f3aB1x" at every turn
        var turns = 0;
        for (var at = 1; at < text.Length; at++)
        {
            turns += char.IsAsciiDigit(text[at]) != char.IsAsciiDigit(text[at - 1]) ? 1 : 0;
        }

        return digits >= 2 && turns >= 4 && text.Distinct().Count() >= 8;
    }

    /// <summary>
    /// The lines of a YAML file or template without the credentials in them, for whoever shows a piece of the file.
    /// It hides rather too much: every value under a key that a credential may have.
    /// </summary>
    public static string[] Hide(string[] lines)
    {
        var redaction = new Redaction(Read(lines));
        return Array.ConvertAll(lines, redaction.Line);
    }

    /// <summary>The credentials of the lines read as one YAML file.</summary>
    private static List<(string Key, string Value)> Read(string[] lines)
    {
        List<(string Key, string Value)> values = [];
        try
        {
            var budget = new HelmBudget(new() { Time = TimeSpan.FromSeconds(2) }, CancellationToken.None);
            // a template is no YAML, and then only the lines themselves are looked at
            foreach (var one in Find(HelmYamlReader.Read(string.Join('\n', lines), budget), "", false))
            {
                values.Add((one.Key, one.Value));
            }
        }
        catch (HelmException)
        {
            // as above
        }

        return values;
    }

    /// <summary>Hides the credentials line by line, in order: what a line starts can go on in the next ones.</summary>
    private sealed class Redaction
    {
        private readonly string[] _pieces;
        private readonly HashSet<string> _keys;
        private readonly (string Key, string Value)[] _small;

        /// <summary>The line before named a variable that holds a credential.</summary>
        private bool _variable;

        /// <summary>Inside a private key written out between its BEGIN and END lines.</summary>
        private bool _armoured;

        /// <summary>The indent of the key whose text block is hidden; -1 outside one.</summary>
        private int _block = -1;

        public Redaction(List<(string Key, string Value)> values)
        {
            _pieces = values
                .SelectMany(one => one.Value.Split('\n'))
                .Select(piece => piece.Trim())
                .Where(piece => piece.Length >= Telling)
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(piece => piece.Length)
                .ToArray();
            _keys = values
                .Select(one => one.Key)
                .Where(key => key is not ("" or "value"))
                .ToHashSet(StringComparer.Ordinal);
            // too short to be looked for everywhere: the whole line of the key goes
            _small = values.Where(one => one.Key.Length > 0 && one.Value.Trim().Length < Telling).ToArray();
        }

        public string Line(string line)
        {
            var indent = line.Length - line.AsSpan().TrimStart().Length;
            if (_armoured)
            {
                _armoured = !line.Contains("-----END", StringComparison.Ordinal);
                return line[..indent] + Hidden;
            }

            // the lines of a text under a key whose value was hidden
            if (_block >= 0 && (string.IsNullOrWhiteSpace(line) || indent > _block))
            {
                return line[..indent] + (string.IsNullOrWhiteSpace(line) ? "" : Hidden);
            }

            _block = -1;
            if (HasShortValue(line))
            {
                return line[..indent] + Hidden;
            }

            line = WithoutPieces(line);
            if (line.Contains("-----BEGIN", StringComparison.Ordinal) && line.Contains("KEY", StringComparison.Ordinal))
            {
                _armoured = !line.Contains("-----END", StringComparison.Ordinal);
                return line[..line.IndexOf("-----BEGIN", StringComparison.Ordinal)] + Hidden;
            }

            return WithoutEntry(WithoutForms(line), indent);
        }

        private bool HasShortValue(string line) =>
            Array.Exists(_small, one =>
                line.Contains(one.Key, StringComparison.Ordinal)
                && line.Contains(one.Value.Trim(), StringComparison.Ordinal)
            );

        private string WithoutPieces(string line)
        {
            foreach (var piece in _pieces)
            {
                line = line.Replace(piece, Hidden, StringComparison.Ordinal);
            }

            return line;
        }

        /// <summary>Without what is a credential by its form.</summary>
        private static string WithoutForms(string line) =>
            Form()
                .Replace(line, match =>
                    match.Groups["value"] is { Success: true } group
                        ? match.Value[..(group.Index - match.Index)]
                            + Hidden
                            + match.Value[(group.Index - match.Index + group.Length)..]
                        : Hidden
                );

        /// <summary>Without the value of a <c>key: value</c> line whose key may have a credential.</summary>
        private string WithoutEntry(string line, int indent)
        {
            if (Entry().Match(line) is not { Success: true } entry)
            {
                return line;
            }

            var (key, value) = (entry.Groups["key"].Value, entry.Groups["value"].Value);
            var hide = MayHold(key, value);
            // the name of a variable tells of the value on the next line
            _variable = key is Name && Strength(value.Trim().Trim('"', '\'')) is not Word.None;
            if (!hide || value.Length is 0 || value.StartsWith("{{", StringComparison.Ordinal))
            {
                return line;
            }

            _block = value[0] is '|' or '>' ? indent : -1;
            return _block >= 0 ? line : line[..entry.Groups["value"].Index] + Hidden;
        }

        /// <summary>Whether what stands under this key on this line is to be taken for a credential.</summary>
        private bool MayHold(string key, string value) =>
            _keys.Contains(key)
            || (_variable && key is "value")
            || Strength(key) switch
            {
                Word.Password => true,
                Word.Maybe => Random(value.Trim('"', '\'')),
                _ => false,
            };
    }

    /// <summary>A key or name as it may be repeated: one that looks like a credential itself is not.</summary>
    private static string Shown(string key) =>
        key.Length > MostKey || Known(key) || Random(key) || !Plain().IsMatch(key) ? "…" : key;

    [GeneratedRegex(@"\A[\w./@ -]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Plain();

    /// <summary>Ends with a word for a password; <c>passwordKey</c> or <c>passwordSecretName</c> only names one.</summary>
    [GeneratedRegex(
        @"(?:pass(?:word|wd|phrase)s?|pwd|(?:\A|[_.-])pass|(?-i:(?<=[a-z0-9])Pass))\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Password();

    [GeneratedRegex(
        @"(?:secret|token|credentials?|(?:api|access|secret|private|encryption|signing|master|shared|account|license)[_.-]?key|dsn)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Secret();

    /// <summary>A table under such a key says which key of a Secret to take.</summary>
    [GeneratedRegex(
        @"(?:secretKeys?|keys|remoteRefs?|secretKeyRef|(?:key)?mappings?|existing\w*|external-?secrets?)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Naming();

    /// <summary>
    /// Private keys, tokens with a known beginning, a login in an address, and a password in a connection string.
    /// </summary>
    [GeneratedRegex(
        @"-----BEGIN [A-Z ]*PRIVATE KEY(?: BLOCK)?-----(?<value>[^-]{16,})"
            + @"|(?<value>\bgh[pousr]_[A-Za-z0-9]{30,}|\bgithub_pat_\w{30,}|\bglpat-[\w-]{20,}|\bxox[abprs]-[\w-]{10,})"
            + @"|(?<value>\bsk-[A-Za-z0-9_-]{20,}|\beyJ[\w-]{8,}\.eyJ[\w-]{8,}\.[\w-]{8,})"
            + @"|://[^/\s:@]+:(?<value>[^/\s@]+)@"
            + @"|(?i:\b(?:password|pwd|accountkey|sharedaccesskey))\s*=\s*(?<value>[^;\s""']{3,})",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Form();

    [GeneratedRegex(
        @"\A(?:[$%<{].*|.*(?:\$[({]|\{\{).*|ENC\[.*|(?:vault|ref\+\w+|op|secretref|awssm|gcpsm)[:+].*"
            + @"|[x*._ -]+|null|none|tbd|(?:.*[-_ ])?(?:change[-_ ]?(?:me|it|this)|replace|placeholder|example|dummy|redacted|todo|hidden)(?:[-_ ].*)?"
            + @"|(?:your|insert|enter)[-_ ].*|\(hidden\)|(?:set|provided|injected|managed)[-_ ].*)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline
    )]
    private static partial Regex Empty();

    /// <summary>A file or a path in a store of secrets, or the name of a variable.</summary>
    [GeneratedRegex(
        @"\A(?:[./~]?/?[a-z0-9._-]+(?:/[a-z0-9._#-]+)+|/[\w./-]+|[A-Z][A-Z0-9]*(?:_[A-Z0-9]+)+)\z",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Reference();

    [GeneratedRegex(
        """\A\s*(?:-\s+)?["']?(?<key>[\w.\-]+)["']?\s*:(?:\s+(?<value>\S.*))?\z""",
        RegexOptions.CultureInvariant
    )]
    private static partial Regex Entry();
}
