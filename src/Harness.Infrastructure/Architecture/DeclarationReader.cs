using System.Text;
using System.Text.RegularExpressions;
using Harness.Core.Retrieval;
using Harness.Core.Workspaces;

namespace Harness.Infrastructure.Architecture;

public static partial class DeclarationReader
{
    [GeneratedRegex(
        @"^\s*public\s+(?:(?:sealed|static|abstract|partial|readonly|ref)\s+)*(record\s+struct|record\s+class|class|interface|record|struct|enum)\s+([A-Za-z_]\w*)",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex CSharp { get; }

    [GeneratedRegex(@"^(?:type\s+([A-Z]\w*)|func\s+([A-Z]\w*)\s*[\[(])", EcosystemReader.RxOptions, 1000)]
    private static partial Regex Go { get; }

    [GeneratedRegex(
        @"^export\s+(?:default\s+)?(?:declare\s+)?(?:abstract\s+)?(class|interface|function|type|enum|const)\s+([A-Za-z_$][\w$]*)",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex TypeScript { get; }

    [GeneratedRegex(
        @"^\s*(?:<[^>{]*>)?\s*(?:\([^){]*\))?\s*:\s*([^{]+?)\s*(?:\bwhere\b|\{|$)",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex CSharpBases { get; }

    [GeneratedRegex(@"\b(?:extends|implements)\s+([^{]+)", EcosystemReader.RxOptions, 1000)]
    private static partial Regex TypeScriptBases { get; }

    // a class, mixin, enum, extension or extension type, whatever modifiers it has; private names start with _
    [GeneratedRegex(
        @"^((?:(?:abstract|base|final|interface|sealed|mixin)\s+)*class|(?:base\s+)?mixin|enum|extension\s+type|extension)\s+(?:const\s+)?([A-Za-z$][\w$]*)",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex Dart { get; }

    // typedef Name<T> = ...; and the older typedef void Name(...);
    [GeneratedRegex(
        @"^typedef\s+(?:([A-Za-z$][\w$]*)\s*(?:<.*>)?\s*=|[^=(]*?([A-Za-z$][\w$]*)\s*(?:<[^(]*>)?\s*\()",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex DartTypedef { get; }

    [GeneratedRegex(
        @"\b(?:extends|with|implements|on)\s+(.*?)(?=\b(?:extends|with|implements|on)\s|$)",
        EcosystemReader.RxOptions,
        1000
    )]
    private static partial Regex DartBases { get; }

    public static IReadOnlyList<DeclaredType> Read(AnalysisRepository repository)
    {
        List<DeclaredType> result = [];
        foreach (var file in repository.Files)
        {
            if (DeclarationPattern(file) is not { } regex)
            {
                continue;
            }

            var lines = AnalysisRepository.Lines(repository.Read(file));
            for (var index = 0; index < lines.Length; index++)
            {
                if (regex == Dart)
                {
                    if (DartDeclaration(lines, file, index) is { } declared)
                    {
                        result.Add(declared);
                    }
                }
                else if (regex.Match(lines[index]) is { Success: true } match)
                {
                    result.Add(Declaration(regex, match, lines[index], file, index + 1));
                }
            }
        }
        return result;
    }

    /// <summary>The language's declaration pattern; null for tests, vendored and declaration-only files.</summary>
    private static Regex? DeclarationPattern(string file)
    {
        var regex = Path.GetExtension(file).ToUpperInvariant() switch
        {
            ".CS" => CSharp,
            ".GO" => Go,
            ".TS" or ".TSX" or ".JS" or ".MJS" => TypeScript,
            ".DART" when !BuildReader.DartSkipped(file) && !BuildReader.DartGenerated(file) => Dart,
            _ => null,
        };
        return
            regex is null
            || TaskParsing.IsTestFile(file)
            || EcosystemReader.Vendored(file)
            || file.EndsWith(".d.ts", StringComparison.Ordinal)
            ? null
            : regex;
    }

    private static DeclaredType Declaration(Regex regex, Match match, string text, string file, int line)
    {
        // Go's pattern captures a type's name and a function's name apart, and Go declares no bases.
        if (regex == Go)
        {
            var type = match.Groups[1].Length > 0;
            return new(match.Groups[type ? 1 : 2].Value, type ? "type" : "func", file, line, null);
        }

        var kind = string.Join(' ', match.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var bases = Bases(regex, text[match.Length..]);
        return new(match.Groups[2].Value, kind, file, line, bases.Count is 0 ? null : bases);
    }

    /// <summary>A Dart declaration, whose header dart format breaks over lines when it is long.</summary>
    private static DeclaredType? DartDeclaration(string[] lines, string file, int index)
    {
        if (DartTypedef.Match(lines[index]) is { Success: true } alias)
        {
            var name = alias.Groups[1].Length > 0 ? alias.Groups[1].Value : alias.Groups[2].Value;
            return new(name, "typedef", file, index + 1, null);
        }

        // "extension on String" has no name
        if (
            Dart.Match(lines[index]) is not { Success: true } match
            || match.Groups[1].Value is "extension" && match.Groups[2].Value is "on"
        )
        {
            return null;
        }

        var words = match.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var kind = words is ["extension", "type"] ? "extension type" : words[^1];
        var bases = DartBasesOf(DartHeader(lines, index, match.Length));
        return new(match.Groups[2].Value, kind, file, index + 1, bases.Count is 0 ? null : bases);
    }

    /// <summary>
    /// The text after a declaration's name up to its body, without comments, type arguments and parameters.
    /// </summary>
    private static string DartHeader(string[] lines, int index, int start)
    {
        StringBuilder header = new();
        var depth = 0;
        for (var line = index; line < lines.Length && line < index + 40; line++)
        {
            var text = line == index ? lines[line][start..] : lines[line];
            var comment = text.IndexOf("//", StringComparison.Ordinal);
            foreach (var character in comment < 0 ? text : text[..comment])
            {
                switch (character)
                {
                    case '<' or '(' or '[':
                        depth++;
                        break;
                    case '>' or ')' or ']':
                        depth--;
                        break;
                    case '{' or ';' when depth is 0:
                        return header.ToString();
                    case var _ when depth is 0:
                        // class A = B with C; names its base after the equals sign
                        header.Append(character is '=' ? " extends " : character.ToString());
                        break;
                }
            }
            header.Append(' ');
        }
        return header.ToString();
    }

    private static List<string> DartBasesOf(string header) =>
        DartBases
            .Matches(header)
            .SelectMany(match => BaseNames(match.Groups[1].Value))
            .Select(name => name.TrimEnd('?'))
            .ToList();

    /// <summary>The base types named in the rest of a C# or script declaration's line.</summary>
    private static List<string> Bases(Regex regex, string rest)
    {
        if (regex == CSharp)
        {
            return CSharpBases.Match(rest) is { Success: true } cs ? BaseNames(cs.Groups[1].Value) : [];
        }

        return TypeScriptBases
            .Matches(rest)
            .SelectMany(ts =>
                BaseNames(
                    ts.Groups[1]
                        .Value.Replace("implements", ",", StringComparison.Ordinal)
                        .Replace("extends", ",", StringComparison.Ordinal)
                )
            )
            .ToList();
    }

    private static List<string> BaseNames(string list)
    {
        List<string> result = [];
        var depth = 0;
        var start = 0;
        for (var index = 0; index < list.Length; index++)
        {
            switch (list[index])
            {
                case '<' or '(':
                    depth++;
                    break;
                case '>' or ')':
                    depth--;
                    break;
                case ',' when depth is 0:
                    Add(list[start..index]);
                    start = index + 1;
                    break;
            }
        }

        Add(list[start..]);
        return result;
        void Add(string text)
        {
            text = text.Trim();
            var end = text.IndexOfAny(['<', '(', ' ']);
            if (end >= 0)
            {
                text = text[..end];
            }

            text = text[(text.LastIndexOf('.', StringComparison.Ordinal) + 1)..];
            if (text.Length > 0 && text is not ("implements" or "extends"))
            {
                result.Add(text);
            }
        }
    }
}
