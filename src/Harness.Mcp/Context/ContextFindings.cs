using System.Text.RegularExpressions;
using Harness.Core.Architecture;
using Harness.Core.Findings;
using Harness.Mcp.Architecture;

namespace Harness.Mcp.Context;

internal static partial class ContextFindings
{
    internal static void Add(
        Dictionary<string, object?> output,
        IReadOnlyList<FindingContextGroup> groups,
        string task,
        int budget
    )
    {
        var files = ((List<Dictionary<string, object?>>)output["code"]!)
            .Select(file => (string)file["path"]!)
            .ToHashSet(StringComparer.Ordinal);
        var touching = groups
            .SelectMany(g => g.Findings.Select(f => Touching(f, g, files, task)))
            .OfType<Dictionary<string, object?>>()
            .OrderBy(f =>
                f["level"] switch
                {
                    "problem" => 0,
                    "warn" => 1,
                    _ => 2,
                }
            )
            .ToArray();
        if (touching.Length is 0)
        {
            return;
        }

        List<object> kept = [];
        output["findings"] = kept;
        output["findings_rule"] = FindingsTools.Rule;
        foreach (var finding in touching)
        {
            kept.Add(finding);
            if (ContextJson.Size(output) + 20 > budget)
            {
                kept.RemoveAt(kept.Count - 1);
                break;
            }
        }
        if (kept.Count is 0)
        {
            output.Remove("findings");
            output.Remove("findings_rule");
        }
        if (kept.Count < touching.Length)
        {
            output["omitted"] = (output.GetValueOrDefault("omitted") as int? ?? 0) + touching.Length - kept.Count;
        }
    }

    private static Dictionary<string, object?>? Touching(
        Finding f,
        FindingContextGroup group,
        HashSet<string> files,
        string task
    )
    {
        var see = SeenIn(f, group.Member, files);
        see = see.Length is 0 ? OfChart(f, group, task) : see;
        if (see.Length is 0)
        {
            return null;
        }

        Dictionary<string, object?> result = new()
        {
            ["key"] = f.Key,
            ["kind"] = f.Kind,
            ["level"] = f.Level,
            ["basis"] = f.Basis,
            ["source"] = (f.Source.Provider + " " + f.Source.Tool).Trim(),
            ["title"] = f.Title,
            ["see"] = see,
        };
        ContextWire.Add(result, "where", group.Where);
        ContextWire.Add(result, "status", f.Status ?? "");
        if (f.Confidence is not 0)
        {
            result["confidence"] = f.Confidence;
        }

        if (f.Rule is { } rule)
        {
            result["rule"] = rule.Line + " (" + rule.Memory + ")";
        }

        if (f.Mark is { } mark)
        {
            ContextWire.Add(result, "mark", MarkText(mark));
        }

        return result;
    }

    /// <summary>
    /// The file of a chart's finding for a task about the chart: the context's code hardly ever has a template or a
    /// value file. The task names the file or its folder, or Helm or Kubernetes, or there is nothing else than charts.
    /// </summary>
    private static string OfChart(Finding f, FindingContextGroup group, string task)
    {
        if (f.Source.Tool is not DeploymentFindings.Tool || group.Member.Length > 0)
        {
            return "";
        }

        var places = (f.Evidence ?? []).Select(e => FileOf(e, "")).Where(file => file.Length > 0).ToArray();
        var named = Array.Find(places, file => Names(file) || Names(Path.GetFileName(file)));
        var folder = f.Project is { Length: > 1 } project && Names(project + "/");
        return named
            ?? (
                folder
                || Deploying().IsMatch(task)
                || group.Findings.All(one => one.Source.Tool is DeploymentFindings.Tool)
                    ? places.FirstOrDefault() ?? ""
                    : ""
            );

        bool Names(string text) => task.Contains(text, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\b(?:helm|kubernetes|k8s)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Deploying();

    /// <summary>
    /// The context file the finding is about: one its evidence names, else, for the project's own findings only,
    /// one in the finding's project folder; "" when it touches none.
    /// </summary>
    private static string SeenIn(Finding f, string member, HashSet<string> files)
    {
        var cited = (f.Evidence ?? []).Select(e => FileOf(e, member)).FirstOrDefault(files.Contains) ?? "";
        return cited.Length > 0 || member.Length > 0 ? cited : FirstInArea(f.Project ?? "", files);
    }

    // A project file, package.json or pubspec.yaml stands for the folder it is in.
    private static string FirstInArea(string project, HashSet<string> files)
    {
        var area = project.TrimEnd('/');
        if (
            Path.GetExtension(area).EndsWith("proj", StringComparison.Ordinal)
            || Path.GetExtension(area) is ".json"
            || Path.GetFileName(area) is "pubspec.yaml"
        )
        {
            area = Path.GetDirectoryName(area)?.Replace('\\', '/') ?? "";
        }

        if (area.Length is 0)
        {
            return "";
        }

        return files
                .Where(file => file.StartsWith(area + "/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .FirstOrDefault()
            ?? "";
    }

    private static string MarkText(FindingMark mark) =>
        mark.State switch
        {
            "by_design" => "by design: " + mark.Reason,
            "review" => "back for review (" + mark.ReviewReason + "); by design: " + mark.Reason,
            "task" => "task " + mark.TaskId,
            _ => "",
        };

    private static string FileOf(string evidence, string member)
    {
        if (member.Length > 0)
        {
            if (!evidence.StartsWith(member + ": ", StringComparison.Ordinal))
            {
                return "";
            }

            evidence = evidence[(member.Length + 2)..];
        }
        var file =
            evidence.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(':')[0] ?? "";
        return Path.GetExtension(file).Length > 0 ? file : "";
    }
}
