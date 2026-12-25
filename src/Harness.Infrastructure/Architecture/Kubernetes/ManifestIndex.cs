using System.Text;
using System.Text.RegularExpressions;
using Harness.Infrastructure.Architecture.Helm;

namespace Harness.Infrastructure.Architecture.Kubernetes;

/// <summary>A file with manifests that belong to no chart.</summary>
/// <param name="Documents">How many of its documents are resources.</param>
internal sealed record ManifestFile(string Path, int Documents)
{
    public string Folder => ManifestIndex.FolderOf(Path);
}

/// <summary>
/// Which files of a repository hold Kubernetes manifests and Argo CD applications without being part of a chart, told by
/// the <c>apiVersion</c> and <c>kind</c> at the start of a line, without reading YAML. It keeps paths and counts and none
/// of the text, and an <see cref="AnalysisRepository"/> makes it once: every structure answer asks whether there is any.
/// </summary>
internal sealed partial class ManifestIndex
{
    private const string Argo = "argoproj.io";

    /// <summary>A longer file is no manifest that somebody wrote.</summary>
    private const int MostBytes = 5 * 1024 * 1024;

    /// <summary>Files of other tools that are YAML and may have both fields.</summary>
    [GeneratedRegex(
        @"\A(?:Chart|requirements|values(?:[-_.].*)?|.*[-_.]values|kustomization|(?:docker-)?compose(?:[-_.].*)?|mkdocs|openapi|swagger)\.ya?ml\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant
    )]
    private static partial Regex Other();

    /// <summary>
    /// API groups of files that a command line tool or a component reads, and that nobody applies to a cluster:
    /// clusters to be made, kubectl's and kustomize's own configuration, tests, catalogues.
    /// </summary>
    private static readonly HashSet<string> Tools = new(StringComparer.Ordinal)
    {
        "apiserver.config.k8s.io",
        "audit.k8s.io",
        "backstage.io",
        "chainsaw.kyverno.io",
        "client.authentication.k8s.io",
        "config.k8s.io",
        "ctlptl.dev",
        "eksctl.io",
        "k0s.k0sproject.io",
        "k0sctl.k0sproject.io",
        "k3d.io",
        "kind.x-k8s.io",
        "krew.googlecontainertools.github.com",
        "kubeadm.k8s.io",
        "kubelet.config.k8s.io",
        "kubeproxy.config.k8s.io",
        "kubescheduler.config.k8s.io",
        "kustomize.config.k8s.io",
        "kuttl.dev",
        "scorecard.operatorframework.io",
    };

    /// <summary>The groups of Kubernetes itself without a dot; any other without one is a tool's.</summary>
    private static readonly HashSet<string> Short = new(StringComparer.Ordinal)
    {
        "apps",
        "autoscaling",
        "batch",
        "extensions",
        "policy",
    };

    private static readonly string[] Vendored = ["node_modules", "vendor"];

    private readonly List<ManifestFile> _manifests = [];
    private readonly List<string> _applications = [];
    private readonly Dictionary<string, List<string>> _tools = new(StringComparer.Ordinal);

    private enum Document
    {
        /// <summary>No resource at all.</summary>
        None,
        Manifest,
        Definition,
        Application,
        Tool,
    }

    /// <summary>By path; without folders that hold nothing but definitions of kinds, which code carries as data.</summary>
    public IReadOnlyList<ManifestFile> Manifests => _manifests;

    /// <summary>The files that declare an <c>Application</c> or <c>ApplicationSet</c>, by path.</summary>
    public IReadOnlyList<string> Applications => _applications;

    public bool Any => _manifests.Count > 0 || _applications.Count > 0;

    /// <summary>The files of a folder that look like manifests and are the configuration of a tool.</summary>
    public IReadOnlyList<string> ToolsIn(string folder) => _tools.GetValueOrDefault(folder) ?? [];

    public static string FolderOf(string file)
    {
        var slash = file.AsSpan().LastIndexOf('/');
        return slash < 0 ? "" : file[..slash];
    }

    public static ManifestIndex Read(AnalysisRepository repository)
    {
        var index = new ManifestIndex();
        var charts = repository
            .Files.Where(file => file is "Chart.yaml" || file.EndsWith("/Chart.yaml", StringComparison.Ordinal))
            .Select(FolderOf)
            .ToHashSet(StringComparer.Ordinal);
        Dictionary<string, bool> open = new(StringComparer.Ordinal);
        List<(ManifestFile File, bool Defines)> found = [];
        foreach (var file in repository.Files.Where(IsYaml).Order(StringComparer.Ordinal))
        {
            var folder = FolderOf(file);
            if (!open.TryGetValue(folder, out var counts))
            {
                open[folder] = counts = Counts(folder);
            }

            if (!counts || Other().IsMatch(file[(folder.Length > 0 ? folder.Length + 1 : 0)..]))
            {
                continue;
            }

            var chart = ChartOf(folder, charts);
            // what a chart renders, brings along or reads is its own; an application beside it is not
            if (chart is not null && Own(folder, chart))
            {
                continue;
            }

            var kinds = Headers(repository, file).ToList();
            if (kinds.Contains(Document.Application))
            {
                index._applications.Add(file);
            }

            if (chart is not null)
            {
                continue;
            }

            var manifests = kinds.Count(one => one is Document.Manifest or Document.Definition);
            if (manifests > 0)
            {
                found.Add((new(file, manifests), !kinds.Contains(Document.Manifest)));
            }

            if (kinds.Contains(Document.Tool))
            {
                index._tools.TryAdd(folder, []);
                index._tools[folder].Add(file);
            }
        }

        index._manifests.AddRange(
            found
                .GroupBy(one => one.File.Folder, StringComparer.Ordinal)
                .Where(folder => folder.Any(one => !one.Defines))
                .SelectMany(folder => folder.Select(one => one.File))
        );

        return index;
    }

    /// <summary>Whether a document is a resource that belongs to the manifests of its folder.</summary>
    public static bool IsManifest(string document) => Of(document) is Document.Manifest or Document.Definition;

    /// <summary>Whether a document says of itself what it is; that is asked where nothing else can be meant.</summary>
    public static bool IsResource(string document) => Of(document) is not Document.None;

    public static bool IsApplication(string document) => Of(document) is Document.Application;

    private static bool IsYaml(string file) =>
        file.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
        || file.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Not hidden folders (workflows, a tool's own), vendored ones, and folders of tests and examples, whose charts are
    /// left out of the findings too.
    /// </summary>
    private static bool Counts(string folder) =>
        folder.Length is 0
        || (
            !folder.Split('/').Any(part => part is ['.', ..] || Vendored.Contains(part, StringComparer.Ordinal))
            && ChartProblems.Counts(folder)
        );

    /// <summary>The nearest chart around a folder, or null.</summary>
    private static string? ChartOf(string folder, HashSet<string> charts)
    {
        while (charts.Count > 0)
        {
            if (charts.Contains(folder))
            {
                return folder;
            }

            if (folder.Length is 0)
            {
                break;
            }

            folder = FolderOf(folder);
        }

        return null;
    }

    private static bool Own(string folder, string chart)
    {
        var first = folder[chart.Length..].TrimStart('/').Split('/')[0];
        return first is "templates" or "charts" or "crds" or "files";
    }

    private static IEnumerable<Document> Headers(AnalysisRepository repository, string file)
    {
        byte[] content;
        try
        {
            content = repository.ReadBytes(file, "", MostBytes);
        }
        catch (Exception error)
            when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }

        // most YAML is no manifest: that is told without making text of it
        return content.AsSpan().IndexOf("apiVersion"u8) < 0 || content.AsSpan().IndexOf("kind"u8) < 0
            ? []
            : Split(Text(content)).Select(Of);
    }

    public static string Text(byte[] content) =>
        Encoding.UTF8.GetString(content is [0xEF, 0xBB, 0xBF, ..] ? content.AsSpan(3) : content);

    private static Document Of(string document)
    {
        string? version = null;
        string? kind = null;
        foreach (var field in Field().Matches(document).Select(match => match.Groups))
        {
            if (field[1].ValueSpan is "kind")
            {
                kind ??= field[2].Value;
            }
            else
            {
                version ??= field[2].Value;
            }
        }

        if (version is null || kind is null || !Version().IsMatch(version) || !Kind().IsMatch(kind))
        {
            return Document.None;
        }

        var slash = version.AsSpan().IndexOf('/');
        var group = slash < 0 ? "" : version[..slash];
        return (group, kind) switch
        {
            // how kubectl reaches a cluster
            ("", "Config") => Document.Tool,
            (Argo, "Application" or "ApplicationSet") => Document.Application,
            ("apiextensions.k8s.io", "CustomResourceDefinition") => Document.Definition,
            _ when Tools.Contains(group) => Document.Tool,
            _ when group.Length > 0 && !group.AsSpan().Contains('.') && !Short.Contains(group) => Document.Tool,
            _ => Document.Manifest,
        };
    }

    /// <summary>The documents of a file; what holds only comments and directives is none.</summary>
    public static IEnumerable<string> Split(string text)
    {
        var start = 0;
        var at = 0;
        while (at <= text.Length)
        {
            var length = text.AsSpan(at).IndexOf('\n');
            var end = length < 0 ? text.Length : at + length;
            var line = text.AsSpan(at, end - at);
            if (line.StartsWith("---") && (line.Length is 3 || char.IsWhiteSpace(line[3])))
            {
                if (Filled(text.AsSpan(start, at - start)))
                {
                    yield return text[start..at];
                }

                // a document may begin behind the mark
                start = at + 3;
            }

            at = end + 1;
        }

        if (start < text.Length && Filled(text.AsSpan(start)))
        {
            yield return text[start..];
        }
    }

    private static bool Filled(ReadOnlySpan<char> document)
    {
        foreach (var line in document.EnumerateLines())
        {
            var text = line.Trim();
            if (text.Length > 0 && text[0] is not ('#' or '%'))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A field of the document itself, which stands at the start of its line.</summary>
    [GeneratedRegex(
        """^(apiVersion|kind)[ \t]*:[ \t]+["']?([^\s"'#]+)""",
        RegexOptions.Multiline | RegexOptions.CultureInvariant
    )]
    private static partial Regex Field();

    [GeneratedRegex(@"\A(?:[a-z0-9][a-z0-9.-]*/)?v[0-9]+(?:(?:alpha|beta)[0-9]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Version();

    [GeneratedRegex(@"\A[A-Z][A-Za-z0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex Kind();
}
