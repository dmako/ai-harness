using System.Text.RegularExpressions;
using Harness.Core.Architecture;

namespace Harness.Infrastructure.Architecture.Mutations;

/// <summary>
/// The C# types a mutation provider is asked about (TASK-0283), read from source: each class, record and struct
/// declared at the start of a line, with the line and column of its name. Interfaces, enums and delegates hold no
/// state, nor do static classes (find_type_mutations answers nothing for them), so they are not asked. Comments are
/// skipped; a match inside a multi-line string is asked too, and the provider leaves it out.
/// </summary>
public static partial class MutationTargets
{
    [GeneratedRegex(
        @"^\s*(?:\[[^\]]*\]\s*)*(?<modifiers>(?:(?:public|internal|private|protected|sealed|abstract|partial|readonly|ref|unsafe|file|new|static)\s+)*)(?:class|struct|record(?:\s+(?:class|struct))?)\s+(?<name>@?[A-Za-z_]\w*)",
        RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture,
        1000
    )]
    private static partial Regex Declaration { get; }

    /// <summary>
    /// Whether a sync asks about this file's types: C# source harness reads (no tests, generated or vendored code).
    /// harness ui shows Architecture › Side effects only where a file passes.
    /// </summary>
    public static bool Reads(string file) =>
        file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && Clones.CloneExtractor.Reads(file);

    /// <summary>The types declared in one file's text, in order.</summary>
    public static IReadOnlyList<MutationTarget> Read(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<MutationTarget> types = [];
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var comment = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (comment)
            {
                var end = line.IndexOf("*/", StringComparison.Ordinal);
                if (end < 0)
                {
                    continue;
                }

                comment = false;
                line = new string(' ', end + 2) + line[(end + 2)..];
            }

            var open = line.IndexOf("/*", StringComparison.Ordinal);
            if (open >= 0 && line.IndexOf("*/", open + 2, StringComparison.Ordinal) < 0)
            {
                comment = !line[..open].Contains("//", StringComparison.Ordinal);
                line = line[..open];
            }

            if (Declaration.Match(line) is not { Success: true } match)
            {
                continue;
            }

            if (
                match
                    .Groups["modifiers"]
                    .Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Contains("static", StringComparer.Ordinal)
            )
            {
                continue;
            }

            var name = match.Groups["name"];
            types.Add(new(path, index + 1, name.Index + 1, name.Value.TrimStart('@')));
        }

        return types;
    }
}
