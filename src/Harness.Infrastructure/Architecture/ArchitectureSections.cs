using Harness.Core.Retrieval;

namespace Harness.Infrastructure.Architecture;

/// <summary>
/// What a repository has that decides which sections of its Architecture harness ui lists, told from its files alone:
/// what it deploys and whether it has code (TASK-0306). Side effects are decided by
/// <see cref="Mutations.MutationTargets.Reads"/>.
/// </summary>
public static class ArchitectureSections
{
    /// <summary>The repository has a Helm chart.</summary>
    public const string Helm = "helm";

    /// <summary>It has Argo CD applications or plain Kubernetes manifests, and no chart.</summary>
    public const string Kubernetes = "kubernetes";

    private const string ChartFile = "Chart.yaml";

    /// <summary>
    /// Source files of programming languages, also of those harness reads no structure of: their history and links are
    /// still worth showing. Shell scripts are not among them, as a repository of charts often has some.
    /// </summary>
    private static readonly HashSet<string> Code = new(StringComparer.OrdinalIgnoreCase)
    {
        ".c",
        ".cc",
        ".cjs",
        ".clj",
        ".cpp",
        ".cs",
        ".cxx",
        ".dart",
        ".erl",
        ".ex",
        ".exs",
        ".fs",
        ".go",
        ".h",
        ".hpp",
        ".hs",
        ".java",
        ".jl",
        ".js",
        ".jsx",
        ".kt",
        ".kts",
        ".lua",
        ".m",
        ".mjs",
        ".mm",
        ".php",
        ".pl",
        ".py",
        ".r",
        ".rb",
        ".rs",
        ".scala",
        ".svelte",
        ".swift",
        ".ts",
        ".tsx",
        ".vb",
        ".vue",
        ".zig",
    };

    /// <summary>
    /// What the repository deploys: <see cref="Helm"/>, <see cref="Kubernetes"/>, or empty for nothing harness can draw.
    /// </summary>
    public static string Deployment(AnalysisRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (repository.Files.Any(IsChart))
        {
            return Helm;
        }

        return repository.Manifests.Any ? Kubernetes : "";
    }

    /// <summary>
    /// Whether there is code besides what is deployed: a source file that is no test, vendored or generated, and not one
    /// that a chart only carries along (in its <c>files/</c> or <c>templates/</c>).
    /// </summary>
    public static bool HasCode(AnalysisRepository repository)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var carried = repository
            .Files.Where(IsChart)
            .Select(file => file[..^ChartFile.Length])
            .SelectMany(folder => new[] { folder + "files/", folder + "templates/", folder + "charts/" })
            .ToArray();
        return repository.Files.Any(file =>
            Code.Contains(Path.GetExtension(file))
            && !TaskParsing.IsTestFile(file)
            && !ChangeCoupling.Generated(file)
            && !file.Split('/')
                .Any(part => part is "node_modules" or "vendor" || part.StartsWith('.', StringComparison.Ordinal))
            && !Array.Exists(carried, folder => file.StartsWith(folder, StringComparison.Ordinal))
        );
    }

    private static bool IsChart(string file) =>
        file is ChartFile || file.EndsWith("/" + ChartFile, StringComparison.Ordinal);
}
