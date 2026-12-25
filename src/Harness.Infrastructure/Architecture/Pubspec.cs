using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// A dependency of a pubspec.yaml: its version constraint ("" without one), where pub takes it from (hosted, sdk,
/// path or git), whether it is a dev dependency, and its line.
/// </summary>
internal sealed record PubDependency(string Name, string Version, string Source, bool Dev, int Line);

/// <summary>
/// What harness reads of a Dart package's pubspec.yaml: its name and version, the member folders its pub workspace
/// lists, and its direct dependencies.
/// </summary>
internal sealed record Pubspec(
    string Name,
    string Version,
    IReadOnlyList<string> Workspace,
    IReadOnlyList<PubDependency> Dependencies
)
{
    /// <summary>
    /// Reads the file from YAML events, without building nodes: sections harness does not know are skipped however
    /// deep they nest, and what was read before a syntax error stays.
    /// </summary>
    public static Pubspec Parse(string text)
    {
        var name = "";
        var version = "";
        List<string> workspace = [];
        List<PubDependency> dependencies = [];
        try
        {
            var parser = new Parser(new StringReader(text.TrimStart('\uFEFF')));
            parser.Consume<StreamStart>();
            if (parser.TryConsume<DocumentStart>(out _) && parser.Accept<MappingStart>(out _))
            {
                foreach (var key in Keys(parser))
                {
                    switch (key.Value)
                    {
                        case "name":
                            name = Text(parser);
                            break;
                        case "version":
                            version = Text(parser);
                            break;
                        case "workspace":
                            workspace.AddRange(Items(parser));
                            break;
                        case "dependencies":
                            dependencies.AddRange(Section(parser, dev: false));
                            break;
                        case "dev_dependencies":
                            dependencies.AddRange(Section(parser, dev: true));
                            break;
                        default:
                            parser.SkipThisAndNestedEvents();
                            break;
                    }
                }
            }
        }
        catch (YamlException)
        { /* An unreadable rest supplies no evidence. */
        }
        return new(name, version, workspace, dependencies);
    }

    /// <summary>The scalar keys of the mapping that comes next; the caller consumes each key's value.</summary>
    private static IEnumerable<Scalar> Keys(Parser parser)
    {
        parser.Consume<MappingStart>();
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            if (parser.TryConsume<Scalar>(out var key))
            {
                yield return key;
            }
            else
            {
                parser.SkipThisAndNestedEvents();
                parser.SkipThisAndNestedEvents();
            }
        }
    }

    /// <summary>The scalar that comes next; "" for null and for anything but a scalar, which is skipped.</summary>
    private static string Text(Parser parser)
    {
        if (!parser.TryConsume<Scalar>(out var scalar))
        {
            parser.SkipThisAndNestedEvents();
            return "";
        }

        return scalar.Style is ScalarStyle.Plain && scalar.Value is "~" or "null" ? "" : scalar.Value.Trim();
    }

    private static List<string> Items(Parser parser)
    {
        List<string> items = [];
        if (!parser.TryConsume<SequenceStart>(out _))
        {
            parser.SkipThisAndNestedEvents();
            return items;
        }

        while (!parser.TryConsume<SequenceEnd>(out _))
        {
            if (Text(parser) is { Length: > 0 } item)
            {
                items.Add(item);
            }
        }
        return items;
    }

    private static List<PubDependency> Section(Parser parser, bool dev)
    {
        List<PubDependency> dependencies = [];
        if (!parser.Accept<MappingStart>(out _))
        {
            parser.SkipThisAndNestedEvents();
            return dependencies;
        }

        foreach (var key in Keys(parser))
        {
            var line = checked((int)key.Start.Line);
            var (version, source) = parser.Accept<MappingStart>(out _) ? Source(parser) : (Text(parser), "hosted");
            dependencies.Add(new(key.Value, version, source, dev, line));
        }
        return dependencies;
    }

    /// <summary>A dependency written as a mapping: <c>foo: {git: {url: …, path: packages/foo}}</c>.</summary>
    private static (string Version, string Source) Source(Parser parser)
    {
        var version = "";
        var source = "hosted";
        foreach (var key in Keys(parser).Select(key => key.Value))
        {
            if (key is "version")
            {
                version = Text(parser);
                continue;
            }

            if (key is "sdk" or "path" or "git")
            {
                source = key;
            }

            parser.SkipThisAndNestedEvents();
        }
        return (version, source);
    }
}
