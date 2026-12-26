using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Projects;

namespace Harness.Providers.Mcp;

/// <summary>
/// What is remembered per provider and repository: one small JSON file each, written whole, so concurrent processes of
/// other repositories never share one. A file that cannot be read or written is as good as none.
/// </summary>
internal sealed class ProviderMemo(string directory)
{
    /// <summary>The remembered object, or null when there is none or it is another provider's or repository's.</summary>
    internal JsonObject? Read(string provider, string root)
    {
        try
        {
            return
                JsonNode.Parse(File.ReadAllText(PathFor(provider, root))) is JsonObject node
                && Text(node, "provider") == provider
                && string.Equals(Text(node, "root"), root, PathIdentity.Comparison)
                ? node
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { /* Nothing remembered (or unreadable): the provider is asked. */
            return null;
        }
    }

    internal void Write(string provider, string root, JsonObject node)
    {
        node["provider"] = provider;
        node["root"] = root;
        var path = PathFor(provider, root);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(temporary, node.ToJsonString());
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* Not remembered: the provider is asked again, as before. */
            TryDelete(temporary);
        }
    }

    internal void Delete(string provider, string root) => TryDelete(PathFor(provider, root));

    /// <summary>A text member; "" when it is missing or something else.</summary>
    internal static string Text(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>One file per provider and repository, whichever spelling of the root (c:\ or C:\ on Windows).</summary>
    private string PathFor(string provider, string root)
    {
        var key = OperatingSystem.IsWindows() ? root.ToUpperInvariant() : root;
        return Path.Combine(
            directory,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "\n" + key)))[..32] + ".json"
        );
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { /* What stays is checked before it is used, or expires. */
        }
    }
}
