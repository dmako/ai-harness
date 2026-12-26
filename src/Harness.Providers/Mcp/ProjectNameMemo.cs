using System.Text.Json.Nodes;

namespace Harness.Providers.Mcp;

/// <summary>
/// Remembers, per provider and repository, the name the provider's index gave the repository (TASK-0323), so a new
/// process does not list every project to find it: codebase-memory's list_projects takes 3 to 4 s. A remembered name is
/// never trusted as it is: the provider's <c>resolve.check</c> call says whether it still is this repository's.
/// </summary>
public sealed class ProjectNameMemo(string directory)
{
    private readonly ProviderMemo _memo = new(directory);

    /// <summary>The directory next to the global config: providers/projects.</summary>
    public static string DirectoryFor(string globalConfigurationPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(globalConfigurationPath))!, "providers", "projects");

    /// <summary>The remembered name, or "".</summary>
    public string Recall(string provider, string root) =>
        _memo.Read(provider, root) is { } node ? ProviderMemo.Text(node, "name") : "";

    public void Remember(string provider, string root, string name) =>
        _memo.Write(provider, root, new JsonObject { ["name"] = name });

    public void Forget(string provider, string root) => _memo.Delete(provider, root);
}
