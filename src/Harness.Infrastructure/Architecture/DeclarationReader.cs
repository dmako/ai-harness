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
                if (regex.Match(lines[index]) is { Success: true } match)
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
