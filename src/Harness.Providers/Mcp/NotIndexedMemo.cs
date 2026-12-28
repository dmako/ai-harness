using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Harness.Providers.Mcp;

/// <summary>
/// Remembers, per provider and repository, that the provider answered it does not know the repository, so a sync
/// does not start the provider again only to hear the same (TASK-0103). An answer counts while its fingerprint (the
/// provider's configuration and the names of the files in its index directory) is unchanged and for at most
/// <see cref="Lifetime"/>.
/// </summary>
public sealed class NotIndexedMemo(string directory, TimeProvider? clock = null)
{
    /// <summary>
    /// How long an answer counts without any other signal: the provider may index a repository through a channel
    /// harness cannot see (its own MCP tool called by an agent, a CLI run, an index directory harness does not know).
    /// </summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

    /// <summary>codebase-memory cuts a name at 200 characters and ends it in a hash: a longer root matches any file.</summary>
    private const int LongestName = 190;

    private readonly ProviderMemo _memo = new(directory);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The remembered answer, or null when there is none, it is older than a day or anything changed.</summary>
    public RememberedNotIndexed? Recall(string provider, string root, string fingerprint)
    {
        if (
            _memo.Read(provider, root) is not { } node
            || ProviderMemo.Text(node, "fingerprint") != fingerprint
            || !DateTimeOffset.TryParse(
                ProviderMemo.Text(node, "at"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var at
            )
        )
        {
            return null;
        }

        var age = _clock.GetUtcNow() - at;
        return age < TimeSpan.Zero || age >= Lifetime
            ? null
            : new(ProviderMemo.Text(node, "message"), ProviderMemo.Text(node, "fix"), at);
    }

    public void Remember(string provider, string root, string fingerprint, string message, string fix) =>
        _memo.Write(
            provider,
            root,
            new JsonObject
            {
                ["fingerprint"] = fingerprint,
                ["at"] = _clock.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                ["message"] = message,
                ["fix"] = fix,
            }
        );

    public void Forget(string provider, string root) => _memo.Delete(provider, root);

    /// <summary>
    /// What decides whether the provider can know the repository now: its configuration (command, arguments,
    /// how it is asked) and the files in its index directory, by name: a repository indexed since adds one. With
    /// <paramref name="roots"/> (the repository's path, as given and resolved) the files are named after the paths of
    /// their repositories, and only one that can be this repository's counts (TASK-0323).
    /// </summary>
    public static string Fingerprint(
        string configuration,
        string? indexDirectory,
        IReadOnlyCollection<string>? roots = null
    )
    {
        var text = new StringBuilder(configuration).Append('\n');
        if (indexDirectory is { Length: > 0 })
        {
            text.Append(indexDirectory).Append('\n');
            try
            {
                foreach (
                    var name in Directory
                        .EnumerateFileSystemEntries(indexDirectory)
                        .Select(Path.GetFileName)
                        .Where(name =>
                            name is { Length: > 0 }
                            && !Transient(name)
                            && (roots is null || roots.Any(root => MayBeOf(name, root)))
                        )
                        .Order(StringComparer.Ordinal)
                )
                {
                    text.Append(name).Append('\n');
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                text.Append("(unreadable)\n");
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// Whether an index file can be the repository's: <c>C-repos-app.db</c> is that of <c>C:\repos\app</c>. The letters
    /// and digits of the path are compared, whatever stands for the rest; more may stand before them, a link's target
    /// (<c>/private/var</c> for <c>/var</c>).
    /// </summary>
    private static bool MayBeOf(string file, string root)
    {
        var path = Letters(root);
        return path.Length > LongestName
            || Letters(Path.GetFileNameWithoutExtension(file)).EndsWith(path, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>ASCII letters and digits as they are and other characters' UTF-8 bytes in hex, as codebase-memory names them.</summary>
    private static string Letters(string text)
    {
        var letters = new StringBuilder(text.Length);
        foreach (var value in Encoding.UTF8.GetBytes(text))
        {
            if (value >= 0x80)
            {
                letters.Append(value.ToString("x2", CultureInfo.InvariantCulture));
            }
            else if (char.IsAsciiLetterOrDigit((char)value))
            {
                letters.Append((char)value);
            }
        }

        return letters.ToString();
    }

    /// <summary>Files a provider creates and deletes while it merely runs (SQLite sidecars, temporary files).</summary>
    private static bool Transient(string name) =>
        name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A provider's remembered answer that it does not know a repository, with how to fix it and when.</summary>
public sealed record RememberedNotIndexed(string Message, string Fix, DateTimeOffset At);
