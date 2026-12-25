using System.Diagnostics.CodeAnalysis;
using Harness.Infrastructure.Architecture.Helm;
using Harness.Infrastructure.Scm;

namespace Harness.Infrastructure.Architecture.Argo;

/// <summary>Compares the addresses under which Git, a registry and an application know a repository.</summary>
internal static class RepositoryAddress
{
    /// <summary>
    /// <c>host/path</c> in lower case, without scheme, login, port and <c>.git</c>, so that the address for ssh and the
    /// one for https are the same; empty for what names no host.
    /// </summary>
    [SuppressMessage(
        "Globalization",
        "CA1308:Normalize strings to uppercase",
        Justification = "The parts are shown and compared as hosts usually are written."
    )]
    public static string Of(string address)
    {
        var text = HelmSource.Strip(address.Trim());
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        text = scheme < 0 ? text : text[(scheme + 3)..];
        var slash = text.IndexOf('/', StringComparison.Ordinal);
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && (slash < 0 || colon < slash))
        {
            var after = text[(colon + 1)..(slash < 0 ? text.Length : slash)];
            // host:8443/path has a port, host:group/path is how ssh is written
            var port = after.Length > 0 && after.All(char.IsAsciiDigit);
            text = text[..colon] + "/" + text[(port ? colon + 1 + after.Length : colon + 1)..].TrimStart('/');
        }

        text = text.TrimEnd('/').ToLowerInvariant();
        text = text.EndsWith(".git", StringComparison.Ordinal) ? text[..^4] : text;
        return text.Contains('/', StringComparison.Ordinal) ? text : "";
    }

    public static string Last(string address) => address[(address.AsSpan().LastIndexOf('/') + 1)..];

    /// <summary>The addresses of a working copy's remotes, read from its configuration without starting git.</summary>
    public static IReadOnlyList<string> Remotes(string root)
    {
        try
        {
            return
            [
                .. GitConfigFile
                    .Read(Path.Combine(Common(root), "config"))
                    .Where(entry => entry is { Section: "REMOTE", Key: "URL" })
                    .Select(entry => Of(entry.Value))
                    .Where(address => address.Length > 0)
                    .Distinct(StringComparer.Ordinal),
            ];
        }
        catch (Exception error)
            when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>The folder with the configuration; a worktree has a file that leads there.</summary>
    private static string Common(string root)
    {
        var git = Path.Combine(root, ".git");
        if (!File.Exists(git))
        {
            return git;
        }

        const string Mark = "gitdir:";
        var line = File.ReadLines(git).FirstOrDefault("");
        if (!line.StartsWith(Mark, StringComparison.Ordinal))
        {
            return git;
        }

        var folder = Path.GetFullPath(line[Mark.Length..].Trim(), root);
        var common = Path.Combine(folder, "commondir");
        return File.Exists(common) ? Path.GetFullPath(File.ReadAllText(common).Trim(), folder) : folder;
    }
}
