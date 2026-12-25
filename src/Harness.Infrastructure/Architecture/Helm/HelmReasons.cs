using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Table = System.Collections.Generic.Dictionary<string, object?>;

namespace Harness.Infrastructure.Architecture.Helm;

/// <summary>
/// Keeps values that may be secret out of the reasons why a template failed. A reason is mostly the chart's or
/// harness's own words, but <c>fail</c>, <c>required</c> or <c>tpl</c> can put a value into them. A reason that shares a
/// piece with such a value, which is not also in the text of the templates, loses everything after its place.
/// </summary>
internal sealed partial class HelmReasons
{
    /// <summary>A piece this long tells something of a value; a shorter value is looked for as a whole.</summary>
    private const int Piece = 6;
    private const int Shortest = 3;

    /// <summary>The longest reason that is given, and how many are looked at.</summary>
    private const int MostText = 500;
    private const int Most = 500;

    private const string LeftOut = "the reason is left out, because it quotes a value that may be secret";

    [Flags]
    private enum Seen
    {
        None = 0,
        Template = 1,
        Secret = 2,
        Value = 4,
    }

    private readonly Dictionary<string, Seen> _pieces = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _short = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _shortSecret = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="failures">What to clean; the same list is returned when there is nothing to hide.</param>
    /// <param name="templates">The text of each template by its file, partial ones included.</param>
    /// <param name="values">What the chart was rendered with.</param>
    /// <param name="secrets">Values of the Secrets that did render.</param>
    public static List<HelmFailure> Clean(
        IReadOnlyList<HelmFailure> failures,
        IReadOnlyDictionary<string, string> templates,
        Table values,
        IEnumerable<string> secrets
    )
    {
        if (failures.Count is 0)
        {
            return [];
        }

        var reasons = new HelmReasons();
        List<(HelmFailure Failure, string Place, string Text)> parts =
        [
            .. failures.Select(failure =>
            {
                var place = Place().Match(failure.Reason).Value;
                var text = failure.Reason[place.Length..];
                return (failure, place, text.Length > MostText ? text[..MostText] + "…" : text);
            }),
        ];
        foreach (var (_, _, text) in parts.Take(Most))
        {
            for (var at = 0; at + Piece <= text.Length; at++)
            {
                reasons._pieces.TryAdd(text.Substring(at, Piece), Seen.None);
            }
        }

        foreach (var text in templates.Values)
        {
            reasons.Mark(text, Seen.Template);
        }

        reasons.Look(values, "", false);
        foreach (var secret in secrets)
        {
            reasons.Look(secret, true);
        }

        return
        [
            .. parts.Select(
                (part, at) =>
                {
                    // whatever a template that writes a Secret quotes may be a value of it
                    var secret = templates
                        .GetValueOrDefault(part.Failure.File, "")
                        .Contains("secret", StringComparison.OrdinalIgnoreCase);
                    return part.Failure with
                    {
                        Reason =
                            part.Place
                            + (at >= Most || reasons.Quotes(part.Text, secret, templates) ? LeftOut : part.Text),
                    };
                }
            ),
        ];
    }

    private bool Quotes(string text, bool any, IReadOnlyDictionary<string, string> templates)
    {
        var mark = any ? Seen.Secret | Seen.Value : Seen.Secret;
        for (var at = 0; at + Piece <= text.Length; at++)
        {
            var seen = _pieces[text.Substring(at, Piece)];
            if ((seen & mark) is not Seen.None && (seen & Seen.Template) is Seen.None)
            {
                return true;
            }
        }

        return (any ? _short : _shortSecret).Any(value =>
            text.Contains(value, StringComparison.OrdinalIgnoreCase)
            && !templates.Values.Any(template => template.Contains(value, StringComparison.OrdinalIgnoreCase))
        );
    }

    private void Look(object? value, string key, bool secret)
    {
        HelmBudget.Stack();
        switch (value)
        {
            case Table table:
                foreach (var (name, inner) in table)
                {
                    Look(inner, name, secret || Sensitive().IsMatch(name));
                }

                break;
            case List<object?> list:
                foreach (var inner in list)
                {
                    Look(inner, key, secret);
                }

                break;
            case string text:
                // an address with a login
                Look(
                    text,
                    secret
                        || (
                            text.Contains("://", StringComparison.Ordinal)
                            && text.Contains('@', StringComparison.Ordinal)
                        )
                );
                break;
            case double number:
                Look(HelmYamlReader.Number(number), secret);
                break;
        }
    }

    private void Look(string text, bool secret)
    {
        if (text.Length is >= Shortest and < Piece)
        {
            _short.Add(text);
            if (secret)
            {
                _shortSecret.Add(text);
            }
        }

        var mark = secret ? Seen.Secret : Seen.Value;
        Mark(text, mark);
        Mark(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), mark);
    }

    private void Mark(string text, Seen mark)
    {
        var pieces = _pieces.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var at = 0; at + Piece <= text.Length; at++)
        {
            var piece = text.AsSpan(at, Piece);
            if (pieces.TryGetValue(piece, out var seen) && (seen & mark) is Seen.None)
            {
                pieces[piece] = seen | mark;
            }
        }
    }

    /// <summary><c>templates/app.yaml:12: </c></summary>
    [GeneratedRegex(@"\A[^\s:]+:[0-9]+: ")]
    private static partial Regex Place();

    [GeneratedRegex(
        "passw|pwd|passphrase|secret|token|credential|api_?-?key|key$|private|dsn|connection_?-?string|auth",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Sensitive();
}
