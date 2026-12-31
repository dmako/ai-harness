namespace Harness.Scm;

/// <summary>What agents may do with a token: read merge requests, or also write (comment, edit, approve, create).</summary>
public enum ScmTokenLevel
{
    ReadOnly,
    ReadWrite,
}

/// <summary>
/// How the user creates a token for a level: the server's form with everything filled in, and what to select by hand
/// where a server does not fill it in.
/// </summary>
/// <param name="Link">The server's new token form with the name and scopes in its query.</param>
/// <param name="Page">The server's token page, without filling anything in.</param>
/// <param name="Scopes">The scopes to select.</param>
/// <param name="Note">What else to know, in plain words.</param>
public sealed record ScmNewToken(Uri Link, Uri Page, IReadOnlyList<string> Scopes, string Note)
{
    /// <summary>The name a new token gets on the server.</summary>
    public const string TokenName = "harness";

    /// <summary>
    /// An address below an SCM's base URL, a path of its instance kept. Values are percent-encoded; ':' and ',' stay
    /// readable, as a query allows them.
    /// </summary>
    public static Uri Address(ScmEndpoint endpoint, string path, params (string Name, string Value)[] query)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var address = endpoint.BaseUrl.AbsoluteUri.TrimEnd('/') + "/" + path;
        return new Uri(
            query.Length is 0
                ? address
                : address + "?" + string.Join('&', query.Select(q => q.Name + "=" + Escape(q.Value)))
        );
    }

    private static string Escape(string value) =>
        Uri.EscapeDataString(value)
            .Replace("%3A", ":", StringComparison.Ordinal)
            .Replace("%2C", ",", StringComparison.Ordinal);
}

/// <summary>The names of <see cref="ScmTokenLevel" /> in JSON, as <see cref="ScmTokenAccess.Level" /> has them.</summary>
public static class ScmTokenLevels
{
    public static IReadOnlyList<ScmTokenLevel> All { get; } = [ScmTokenLevel.ReadOnly, ScmTokenLevel.ReadWrite];

    public static string Name(ScmTokenLevel level) => level is ScmTokenLevel.ReadOnly ? "read_only" : "read_write";

    public static string Display(ScmTokenLevel level) =>
        level is ScmTokenLevel.ReadOnly ? "Read only" : "Read and write";
}
