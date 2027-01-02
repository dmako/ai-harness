using Harness.Core.Serialization;
using Harness.Scm;
using Harness.Scm.Forgejo;
using Harness.Scm.Github;
using Harness.Scm.Gitlab;

namespace Harness.Cli.Scm;

/// <summary>The SCM providers harness ships, and the connection test every front end runs.</summary>
internal static class ScmProviders
{
    /// <summary>A connection test waits at most this long per request, so a page or doctor stays responsive.</summary>
    internal static ScmLimits TestLimits { get; } = ScmLimits.Default with { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// A renewal waits longer for each answer: the new token comes only with it, and a request GitLab still works on
    /// after harness gave up costs the user the token.
    /// </summary>
    internal static ScmLimits RenewalLimits { get; } = ScmLimits.Default with { Timeout = TimeSpan.FromSeconds(60) };

    internal static ScmProviderRegistry Registry(HttpMessageHandler? handler = null, ScmLimits? limits = null) =>
        new([
            new GitlabProvider(handler, limits),
            new ForgejoProvider(handler, limits),
            new GithubProvider(handler, limits),
        ]);

    /// <summary>How to create a token on a server for a level; null for a type without a link for it (GitHub).</summary>
    internal static ScmNewToken? NewToken(ScmEndpoint endpoint, ScmTokenLevel level) =>
        Registry().For(endpoint.Kind).NewToken(endpoint, level);

    /// <summary>The same for every level, as harness ui gets it.</summary>
    internal static List<JsonObjectMap> NewTokens(ScmEndpoint endpoint) =>
        [
            .. from level in ScmTokenLevels.All
            let created = NewToken(endpoint, level)
            where created is not null
            select new JsonObjectMap
            {
                ["level"] = ScmTokenLevels.Name(level),
                ["link"] = created.Link.AbsoluteUri,
                ["page"] = created.Page.AbsoluteUri,
                ["scopes"] = created.Scopes,
                ["note"] = created.Note,
            },
        ];

    /// <summary>Tests one connection; never throws for a failed check.</summary>
    internal static async Task<ScmConnectionTest> TestAsync(
        ScmConnection connection,
        CancellationToken cancellationToken,
        HttpMessageHandler? handler = null
    )
    {
        using var client = Registry(handler, TestLimits).Connect(connection);
        return await client.TestConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Tests a connection and keeps the expiry date it found with the saved SCM it is (if it is one). A file that cannot
    /// be written only loses the date: the test stands.
    /// </summary>
    internal static async Task<ScmConnectionTest> TestAsync(
        IScmConfiguration store,
        ScmConnection connection,
        CancellationToken cancellationToken,
        HttpMessageHandler? handler = null
    )
    {
        var test = await TestAsync(connection, cancellationToken, handler).ConfigureAwait(false);
        await RecordAsync(store, connection, test, cancellationToken).ConfigureAwait(false);
        return test;
    }

    internal static async Task RecordAsync(
        IScmConfiguration store,
        ScmConnection connection,
        ScmConnectionTest test,
        CancellationToken cancellationToken
    )
    {
        if (test.Expiry is not { } expiry)
        {
            return;
        }

        try
        {
            await store.RecordExpiryAsync(connection, expiry, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception is ScmConfigurationException or IOException or UnauthorizedAccessException)
        { /* The date is read again by the next test. */
        }
    }

    /// <summary>A test result as the UI and --json show it: never the token.</summary>
    internal static Dictionary<string, object?> Wire(ScmConnectionTest test, DateTimeOffset at) =>
        new(StringComparer.Ordinal)
        {
            ["ok"] = test.Ok,
            ["version"] = test.Version,
            ["user"] = test.User?.Username,
            ["failure"] = test.Failure is { } failure ? ScmErrors.Name(failure) : null,
            ["message"] = test.Message,
            ["hint"] = test.Hint,
            ["at"] = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["access"] = test.Access is { } access
                ? new JsonObjectMap
                {
                    ["level"] = access.Level,
                    ["read"] = Verdict(access.Read),
                    ["write"] = Verdict(access.Write),
                    ["missing_read"] = access.MissingToRead,
                    ["missing_write"] = access.MissingToWrite,
                    ["summary"] = access.Summary,
                }
                : null,
            ["note"] = test.Ok ? ScmTokenAccess.RoleNote : null,
            ["expiry"] = Wire(test.Expiry, at),
        };

    /// <summary>
    /// A token's expiry: <c>state</c> tells a date (expires, expired) from none (never) and from one nobody could read
    /// (unknown); <c>warn</c> is on from <see cref="ScmTokenExpiry.WarnDays" /> days before.
    /// </summary>
    internal static JsonObjectMap Wire(ScmTokenExpiry? expiry, DateTimeOffset now) =>
        new()
        {
            ["state"] = expiry switch
            {
                null => "unknown",
                { At: null } => "never",
                _ => expiry.Expired(now) ? "expired" : "expires",
            },
            ["date"] = expiry?.Date,
            ["days_left"] = expiry?.DaysLeft(now),
            ["warn"] = expiry?.Warns(now) is true,
            ["text"] = ScmTokenExpiry.Describe(expiry, now),
        };

    private static string Verdict(ScmVerdict verdict) =>
        verdict switch
        {
            ScmVerdict.Yes => "yes",
            ScmVerdict.No => "no",
            _ => "not_verified",
        };
}
