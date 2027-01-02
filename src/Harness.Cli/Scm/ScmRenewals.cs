using System.Collections.Concurrent;
using System.Globalization;
using Harness.Infrastructure.Scm;
using Harness.Scm;

namespace Harness.Cli.Scm;

/// <summary>How a renewal ended.</summary>
internal enum ScmRenewalState
{
    /// <summary>The new token is stored.</summary>
    Renewed,

    /// <summary>Nothing changed: the old token is stored and works as before.</summary>
    Refused,

    /// <summary>The old token is replaced, or may be, and harness does not have the new one.</summary>
    TokenLost,
}

/// <summary>A renewal's end in words, never with a token.</summary>
/// <param name="Page">The server's token page, when the user has to create a new token instead.</param>
/// <param name="Entry">The SCM with its new token, when it was renewed.</param>
internal sealed record ScmRenewal(ScmRenewalState State, string Message, Uri? Page = null, ScmEntry? Entry = null);

/// <summary>
/// Renewing a stored GitLab token, as the user asks for it with 'harness scm renew' and in harness ui; doctor only
/// names it and agents have no tool for it. It is asked of GitLab once: a renewal that ends unclear is not repeated,
/// because a second one with a replaced token makes GitLab revoke the new token too.
/// </summary>
internal static class ScmRenewals
{
    /// <summary>
    /// The default lifetime: a year, which is the longest GitLab allows unless set otherwise, less a day for a server
    /// whose date is still yesterday's.
    /// </summary>
    internal const int DefaultDays = 364;

    /// <summary>What the user is told, and confirms, before a renewal.</summary>
    internal const string Warning =
        "The old token stops working at once, everywhere it is used: on other machines, in scripts and in CI too. "
        + "Only harness on this machine gets the new one, and it never shows it.";

    private static readonly ConcurrentDictionary<Task, bool> Running = new();

    internal static DateOnly DefaultDate(DateTimeOffset now) =>
        DateOnly.FromDateTime(now.UtcDateTime).AddDays(DefaultDays);

    /// <summary>Whether Renew is offered: a stored GitLab token with an expiry date.</summary>
    internal static bool Offered(ScmEntry entry) =>
        entry
            is {
                Endpoint.Kind: ScmKind.Gitlab,
                TokenSource: ScmTokenSource.Stored,
                TokenAvailable: true,
                Expiry.At: not null,
            };

    /// <summary>Whether a renewal can still work, as far as the stored date tells.</summary>
    internal static bool CanRenew(ScmEntry entry, DateTimeOffset now) =>
        Offered(entry) && entry.Expiry?.Expired(now) is false;

    /// <summary>A typed expiry date, the default when empty: a day after today (UTC).</summary>
    internal static DateOnly Date(string text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return DefaultDate(now);
        }

        if (
            !DateOnly.TryParseExact(
                text.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var date
            )
        )
        {
            throw new ScmConfigurationException("The expiry date must be a date like 2027-03-01.");
        }

        return date > DateOnly.FromDateTime(now.UtcDateTime)
            ? date
            : throw new ScmConfigurationException("The expiry date must be after today.");
    }

    /// <summary>
    /// Why the SCM's token cannot be renewed, or null when it can: asks the server, and changes nothing there or here.
    /// </summary>
    internal static async Task<ScmRenewal?> RefusalAsync(
        ScmConfigurationFile store,
        string name,
        HttpMessageHandler? handler,
        CancellationToken cancellationToken
    )
    {
        var entry = Find(store, name);
        if (Obstacle(entry) is { } obstacle)
        {
            return obstacle;
        }

        try
        {
            using var renewer = Renewer(store.Resolve(entry.Name), handler);
            return await renewer.ObstacleAsync(cancellationToken).ConfigureAwait(false) is { } found
                ? Refused(entry, found)
                : null;
        }
        catch (ScmException exception)
        {
            return NotAsked(exception);
        }
    }

    /// <summary>
    /// Renews the SCM's token. It can be cancelled until GitLab is asked for the new token; from then on it ends by
    /// itself, with the token saved, even when who asked has gone (<see cref="SettledAsync" />).
    /// </summary>
    internal static async Task<ScmRenewal> RenewAsync(
        ScmConfigurationFile store,
        string name,
        DateOnly expires,
        HttpMessageHandler? handler,
        CancellationToken cancellationToken
    )
    {
        var running = RunAsync(store, name, expires, handler, cancellationToken);
        Running.TryAdd(running, true);
        try
        {
            return await running.ConfigureAwait(false);
        }
        finally
        {
            Running.TryRemove(running, out _);
        }
    }

    /// <summary>Ends when no renewal runs any more in this process: it must not exit before.</summary>
    internal static async Task SettledAsync()
    {
        foreach (var running in Running.Keys)
        {
            await running.ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    private static async Task<ScmRenewal> RunAsync(
        ScmConfigurationFile store,
        string name,
        DateOnly expires,
        HttpMessageHandler? handler,
        CancellationToken cancellationToken
    )
    {
        var entry = Find(store, name);
        if (Obstacle(entry) is { } obstacle)
        {
            return obstacle;
        }

        var connection = store.Resolve(entry.Name);
        using var renewer = Renewer(connection, handler);
        var asked = false;
        string? found = null;
        try
        {
            var renewed = await store
                .ReplaceTokenAsync(
                    connection,
                    async token =>
                    {
                        found = await renewer.ObstacleAsync(token).ConfigureAwait(false);
                        if (found is not null)
                        {
                            throw new ScmConfigurationException(found);
                        }
                    },
                    () =>
                    {
                        asked = true;
                        return renewer.ReplaceAsync(expires);
                    },
                    ScmTokenExpiry.On(new DateTimeOffset(expires, TimeOnly.MinValue, TimeSpan.Zero)),
                    cancellationToken
                )
                .ConfigureAwait(false);
            return new ScmRenewal(
                ScmRenewalState.Renewed,
                $"Renewed the token of SCM {renewed.Name}: it expires {renewed.Expiry?.Date}. The old one no longer works.",
                Entry: renewed
            );
        }
        catch (ScmConfigurationException) when (found is not null)
        {
            return Refused(entry, found);
        }
        catch (ScmException exception) when (exception.OutcomeUnknown)
        {
            return Lost(
                entry,
                $"GitLab's answer was lost ({exception.Message.TrimEnd('.')}), so nobody can tell whether it replaced the token."
            );
        }
        catch (ScmException exception) when (asked && exception.Kind is ScmErrorKind.Unauthorized)
        {
            return Refused(entry, "GitLab rejects the token: it is expired or revoked.");
        }
        catch (ScmException exception)
        {
            return asked && exception.Status is not null
                ? new ScmRenewal(
                    ScmRenewalState.Refused,
                    $"GitLab refused the renewal: {exception.Message}. The old token is still in use."
                )
                : NotAsked(exception);
        }
        catch (ScmConfigurationException exception)
        {
            return new ScmRenewal(ScmRenewalState.Refused, $"The token was not renewed: {exception.Message}");
        }
        catch (Exception exception) when (asked)
        {
            // whatever failed after the request: its text goes no further, it could quote the answer
            return Lost(
                entry,
                exception is ScmTokenLostException
                    ? $"GitLab replaced the token, but the new one could not be saved in {store.FilePath}."
                    : "The renewal failed after GitLab was asked."
            );
        }
    }

    private static ScmEntry Find(ScmConfigurationFile store, string name) =>
        store.Find(name) ?? throw new ScmConfigurationException($"No SCM is named '{name}'.");

    /// <summary>What rules a renewal out without asking the server.</summary>
    private static ScmRenewal? Obstacle(ScmEntry entry) =>
        entry switch
        {
            { Endpoint.Kind: ScmKind.Forgejo } => new ScmRenewal(
                ScmRenewalState.Refused,
                "Forgejo's tokens do not expire: there is nothing to renew."
            ),
            { Endpoint.Kind: ScmKind.Github } => new ScmRenewal(
                ScmRenewalState.Refused,
                "GitHub's tokens can only be renewed on its website (Settings › Developer settings). Regenerate it there, then "
                    + Store(entry)
            ),
            { TokenEnv: { } variable } => new ScmRenewal(
                ScmRenewalState.Refused,
                $"The token comes from the environment variable {variable}, which harness cannot change. {CreateNew(entry)}",
                Page(entry)
            ),
            _ => null,
        };

    private static IScmTokenRenewer Renewer(ScmConnection connection, HttpMessageHandler? handler) =>
        ScmProviders.Registry(handler, ScmProviders.RenewalLimits).For(connection.Endpoint.Kind).Renewer(connection)
        ?? throw new ScmConfigurationException(
            $"{ScmKinds.Display(connection.Endpoint.Kind)} tokens cannot be renewed by harness."
        );

    private static ScmRenewal Refused(ScmEntry entry, string obstacle) =>
        new(ScmRenewalState.Refused, $"{obstacle} harness changed nothing. {CreateNew(entry)}", Page(entry));

    private static ScmRenewal NotAsked(ScmException exception) =>
        new(
            ScmRenewalState.Refused,
            $"The token was not renewed: {exception.Message} {ScmErrors.Hint(exception.Kind)}"
        );

    private static ScmRenewal Lost(ScmEntry entry, string what) =>
        new(
            ScmRenewalState.TokenLost,
            $"{what} The connection needs a new token now. Do not renew this one again: {CreateNew(entry)}",
            Page(entry)
        );

    private static string CreateNew(ScmEntry entry) =>
        "Create a new token on GitLab's token page (a project's or group's own token: in that project's or group's "
        + "settings), then "
        + Store(entry);

    private static string Store(ScmEntry entry) =>
        entry.TokenEnv is { } variable
            ? $"set {variable} to it."
            : $"store it with Edit in harness ui or 'harness scm set {entry.Name} --token-stdin'.";

    private static Uri? Page(ScmEntry entry) => ScmProviders.NewToken(entry.Endpoint, ScmTokenLevel.ReadWrite)?.Page;
}
