using System.Globalization;
using System.Text.Json.Nodes;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Core.Web;
using Harness.Core.Workspaces;
using Harness.Infrastructure.Architecture;
using Harness.Infrastructure.Architecture.Complexity;
using Harness.Infrastructure.Architecture.Metrics;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Findings;

namespace Harness.Cli.Ui;

internal sealed partial class UiReadService
{
    /// <summary>
    /// How every member's cyclomatic complexity is distributed, per enabled language, with that language's
    /// thresholds: the data to choose thresholds from. Exact C# values replace the count where a sync measured them.
    /// Every function is kept (in the view cache), most complex first, with its complexity finding and that
    /// finding's mark; <see cref="ComplexityPage"/> answers a page of them.
    /// </summary>
    private async Task<JsonNode?> ComplexityAsync(JsonObject project, CancellationToken token)
    {
        var id = UiProjectCatalog.Text(project, "id");
        var root = UiProjectCatalog.Text(project, "root");
        var member = new WorkspaceMember("", id, root, UiProjectCatalog.Text(project, "db_path"));
        ComplexityConfiguration complexity;
        try
        {
            complexity = ConfigurationLoader
                .LoadFiles(lifecycle.GlobalConfigurationPath, ConfigurationPaths.ProjectPath(root))
                .Value.Architecture.Complexity;
        }
        catch (InvalidDataException)
        { /* The findings keep the default thresholds too. */
            complexity = new();
        }

        var languages = complexity.Thresholds();
        var exact = complexity.Metrics.Enabled && id.Length > 0 ? Exact(id) : null;
        var reader = new ArchitectureReader([member]);
        var values = await reader.ComplexityValuesAsync(member, languages, exact, token);
        var findings = ComplexityFindings(
            project,
            await reader.ComplexityAsync(member, languages, exact, token),
            token
        );
        JsonArray output = [];
        foreach (var (language, thresholds) in languages.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var own = values.Where(value => value.Member.Language == language).ToArray();
            if (own.Length is 0)
            {
                continue;
            }

            output.Add((JsonNode)Distribution(language, thresholds, own, findings));
        }

        return new JsonObject { ["languages"] = output, ["bin_width"] = BinWidth };
    }

    /// <summary>
    /// The complexity findings by their evidence ("path:line (name)"), with their marks when the project's state is
    /// readable: a function's row shows the task its finding is linked to, or offers to make one.
    /// </summary>
    private static Dictionary<string, Finding> ComplexityFindings(
        JsonObject project,
        IReadOnlyList<ArchitectureFinding> found,
        CancellationToken token
    )
    {
        IReadOnlyList<Finding> annotated;
        if (Live(project))
        {
            using var database = Open(project);
            annotated = new FindingStore(database).Annotate(found, token).Findings;
        }
        else
        {
            annotated = FindingStore.Merge(found).Select(finding => new Finding(finding)).ToArray();
        }

        Dictionary<string, Finding> byPlace = new(StringComparer.Ordinal);
        foreach (var finding in annotated.Where(finding => finding.Status is not "gone"))
        {
            foreach (var place in finding.Evidence ?? [])
            {
                byPlace.TryAdd(place, finding);
            }
        }
        return byPlace;
    }

    /// <summary>
    /// A page of each language's functions, most complex first: <c>offset</c> (default 0) and <c>limit</c> (default
    /// <see cref="TopFunctions"/>) of them as <c>top</c>, with <c>more</c> when functions remain after the page;
    /// <c>language</c> answers that language alone.
    /// </summary>
    private static JsonNode? ComplexityPage(JsonNode? all, UiReadRequest request)
    {
        if (all is not JsonObject answer || answer["languages"] is not JsonArray languages)
        {
            return all;
        }

        var offset = Count(request, "offset", 0, 0, int.MaxValue);
        var limit = Count(request, "limit", TopFunctions, 1, MaxFunctions);
        var only = request.Parameter("language");
        foreach (var language in languages.OfType<JsonObject>().ToArray())
        {
            if (only.Length > 0 && (string?)language["language"] != only)
            {
                languages.Remove(language);
                continue;
            }

            var functions = language["all"]?.AsArray() ?? [];
            language.Remove("all");
            var page = functions.Skip(offset).Take(limit).Select(function => function?.DeepClone()).ToArray();
            language["top"] = new JsonArray(page);
            language["more"] = (long)offset + page.Length < functions.Count;
        }
        return answer;
    }

    private static int Count(UiReadRequest request, string name, int fallback, int min, int max)
    {
        var value = request.Parameter(name);
        if (value.Length is 0)
        {
            return fallback;
        }

        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            ? Math.Clamp(count, min, max)
            : throw new ArgumentException($"{name} must be a whole number");
    }

    private const int BinWidth = 5;
    private const int TopFunctions = 5;
    private const int MaxFunctions = 500;

    /// <summary>
    /// One language's functions in bins of five from 1 to the most complex (every bin, empty ones too), all its
    /// functions most complex first (each with its finding, if it has one; paged into <c>top</c> as answered) and each
    /// file's most complex one, as harness ui draws them beside the change coupling.
    /// </summary>
    private static JsonObject Distribution(
        string language,
        ComplexityThresholds thresholds,
        (ComplexityMember Member, bool Measured)[] own,
        Dictionary<string, Finding> findings
    )
    {
        var max = own.Max(value => value.Member.Complexity);
        var counts = new int[Math.Max(1, (max - 1) / BinWidth + 1)];
        foreach (var (member, _) in own)
        {
            counts[Math.Max(0, member.Complexity - 1) / BinWidth]++;
        }

        JsonObject files = [];
        foreach (
            var file in own.GroupBy(value => value.Member.Path).OrderBy(group => group.Key, StringComparer.Ordinal)
        )
        {
            files[file.Key] = file.Max(value => value.Member.Complexity);
        }

        return new JsonObject
        {
            ["language"] = language,
            ["thresholds"] = new JsonObject
            {
                ["note"] = thresholds.Note,
                ["warn"] = thresholds.Warn,
                ["problem"] = thresholds.Problem,
            },
            ["functions"] = own.Length,
            ["max"] = max,
            ["measured"] = own.Count(value => value.Measured),
            ["bins"] = new JsonArray(
                counts
                    .Select(
                        (count, index) =>
                            (JsonNode)
                                new JsonObject
                                {
                                    ["from"] = index * BinWidth + 1,
                                    ["to"] = (index + 1) * BinWidth,
                                    ["count"] = count,
                                }
                    )
                    .ToArray()
            ),
            ["all"] = new JsonArray(
                own.Select(value => value.Member)
                    .OrderByDescending(member => member.Complexity)
                    .ThenBy(member => member.Path, StringComparer.Ordinal)
                    .ThenBy(member => member.Line)
                    .Select(member => (JsonNode)Function(member, findings))
                    .ToArray()
            ),
            ["files"] = files,
        };
    }

    /// <summary>A function as listed, with its complexity finding when it has one (past the note threshold).</summary>
    private static JsonObject Function(ComplexityMember member, Dictionary<string, Finding> findings)
    {
        JsonObject function = new()
        {
            ["name"] = member.Name,
            ["path"] = member.Path,
            ["line"] = member.Line,
            ["complexity"] = member.Complexity,
        };
        if (findings.TryGetValue(ComplexityReader.Place(member), out var finding))
        {
            function["finding"] = UiJson.Node(finding);
        }
        return function;
    }

    /// <summary>The exact C# values the last sync stored (TASK-0245); null when none are.</summary>
    private IReadOnlyList<MeasuredMember>? Exact(string id) =>
        ComplexityStore.For(lifecycle.GlobalConfigurationPath, id).Load()?.AllMembers();
}
