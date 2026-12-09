using System.Text.Json.Nodes;
using Harness.Core.Serialization;
using Tomlyn;
using Tomlyn.Parsing;

namespace Harness.Infrastructure.Configuration;

public static partial class ConfigurationExample
{
    /// <summary>
    /// Sets keys of one table in a config.toml line by line, keeping everything else as written (comments, other
    /// tables, the table's other keys and its commented examples): a key the table has is rewritten on its line, a
    /// missing one is added after the table's last key, and a missing table is added at the end. A key that already
    /// has the value is left alone, so setting the same keys twice changes nothing. Added lists the keys set
    /// ("table.key"); a file that is not valid TOML is left alone with a Problem.
    /// </summary>
    public static ConfigurationUpdate SetTable(
        string text,
        string table,
        IReadOnlyList<(string Key, string Value)> keys
    )
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(keys);
        if (SyntaxParser.Parse(text).HasErrors)
        {
            return new(text, [], [], "not valid TOML: fix it first");
        }

        var (newline, ending, lines) = SplitLines(text);
        var output = lines.Select(line => line.Source).ToList();
        var start = lines.FindIndex(line => line.Kind is Kind.Header && line.Table == table);
        var set = start < 0 ? AddTable(output, table, keys) : EditTable(lines, output, start, table, keys);
        if (set.Count is 0)
        {
            return new(text, [], []);
        }

        var updated = string.Join(newline, output) + (ending ? newline : "");
        return SyntaxParser.Parse(updated).HasErrors
            ? new(text, [], [], "could not be changed safely; it is left as it was")
            : new(updated, set, []);
    }

    /// <summary>
    /// The file's line break, whether it ends with one (a file that does keeps it; a new file gets one) and its lines
    /// classified, without the empty one after the last break.
    /// </summary>
    private static (string Newline, bool Ending, List<Line> Lines) SplitLines(string text)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string[] raw = text.Length is 0 ? [] : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var ending = raw.Length is 0 || raw[^1].Length is 0;
        return (newline, ending, Classify(raw.Length > 0 && raw[^1].Length is 0 ? raw[..^1] : raw));
    }

    /// <summary>A missing table goes at the end, after a blank line, with every key; returns the keys set.</summary>
    private static List<string> AddTable(
        List<string> output,
        string table,
        IReadOnlyList<(string Key, string Value)> keys
    )
    {
        if (output.Count > 0 && output[^1].Trim().Length > 0)
        {
            output.Add("");
        }

        output.Add("[" + table + "]");
        List<string> set = [];
        foreach (var (key, value) in keys)
        {
            output.Add($"{key} = {value}");
            set.Add(table + "." + key);
        }

        return set;
    }

    /// <summary>
    /// Rewrites the keys the table has (unless they already have the value) and adds the others after its last key;
    /// returns the keys set.
    /// </summary>
    private static List<string> EditTable(
        List<Line> lines,
        List<string> output,
        int start,
        string table,
        IReadOnlyList<(string Key, string Value)> keys
    )
    {
        var stop = TableEnd(lines, start);
        // edits from the bottom up keep the indexes above them valid
        List<(int At, int Length, string[] Text)> edits = [];
        List<string> appended = [];
        List<string> set = [];
        foreach (var (key, value) in keys)
        {
            var at = KeyAt(lines, start, stop, key);
            if (at < 0)
            {
                appended.Add($"{key} = {value}");
                set.Add(table + "." + key);
                continue;
            }

            var length = ValueLength(lines, at);
            var current = string.Join("\n", lines.Skip(at).Take(length).Select(line => line.Source));
            if (SameValue(current, $"{key} = {value}"))
            {
                continue;
            }

            edits.Add((at, length, [$"{Indent(lines[at].Source)}{key} = {value}"]));
            set.Add(table + "." + key);
        }

        if (appended.Count > 0)
        {
            edits.Add((LastKey(lines, start, stop) + 1, 0, [.. appended]));
        }

        foreach (var (at, length, replacement) in edits.OrderByDescending(edit => edit.At))
        {
            output.RemoveRange(at, length);
            output.InsertRange(at, replacement);
        }

        return set;
    }

    /// <summary>Where the table ends: the next header, or a commented one, else the end of the file.</summary>
    private static int TableEnd(List<Line> lines, int start)
    {
        var stop = start + 1;
        while (stop < lines.Count && !(lines[stop].Kind is Kind.Header || IsTableComment(lines[stop])))
        {
            stop++;
        }

        return stop;
    }

    /// <summary>The table's last key or continuation line; its header when it has none.</summary>
    private static int LastKey(List<Line> lines, int start, int stop)
    {
        var last = start;
        for (var index = start + 1; index < stop; index++)
        {
            if (lines[index].Kind is Kind.Key or Kind.Continuation)
            {
                last = index;
            }
        }

        return last;
    }

    /// <summary>The line that sets the key in the table; -1 when it does not.</summary>
    private static int KeyAt(List<Line> lines, int start, int stop, string key)
    {
        for (var index = start + 1; index < stop; index++)
        {
            if (lines[index].Kind is Kind.Key && lines[index].Key == key)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>How many lines a key's value takes: its own and the continuations after it.</summary>
    private static int ValueLength(List<Line> lines, int at)
    {
        var length = 1;
        while (at + length < lines.Count && lines[at + length].Kind is Kind.Continuation)
        {
            length++;
        }

        return length;
    }

    private static string Indent(string source) => source[..(source.Length - source.TrimStart().Length)];

    /// <summary>A commented table header ends the table above it as far as an edit goes: keys go above it.</summary>
    private static bool IsTableComment(Line line) => line.Kind is Kind.CommentedHeader;

    /// <summary>Whether two "key = value" snippets give the key the same value.</summary>
    private static bool SameValue(string current, string wanted)
    {
        try
        {
            return JsonNode.DeepEquals(Node(current), Node(wanted));
        }
        catch (TomlException)
        {
            return false;
        }
    }

    private static JsonNode? Node(string snippet) =>
        HarnessJson.SerializeToNode(TomlSerializer.Deserialize(snippet, ConfigurationTomlContext.Default.TomlTable));

    /// <summary>The lines of a change, as 'harness doctor --fix' and Health show it before it is written.</summary>
    public static IReadOnlyList<string> Changes(string before, string after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        var old = Split(before);
        var updated = Split(after);
        var prefix = 0;
        while (prefix < old.Length && prefix < updated.Length && old[prefix] == updated[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        while (
            suffix < old.Length - prefix
            && suffix < updated.Length - prefix
            && old[^(suffix + 1)] == updated[^(suffix + 1)]
        )
        {
            suffix++;
        }

        var text = new List<string>();
        text.AddRange(old[prefix..^suffix].Select(line => "- " + line));
        text.AddRange(updated[prefix..^suffix].Select(line => "+ " + line));
        return text;

        static string[] Split(string value)
        {
            var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            return lines.Length > 0 && lines[^1].Length is 0 ? lines[..^1] : lines;
        }
    }
}
