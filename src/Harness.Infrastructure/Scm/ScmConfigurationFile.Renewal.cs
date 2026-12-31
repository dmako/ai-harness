using System.Security.Cryptography;
using Harness.Scm;

namespace Harness.Infrastructure.Scm;

/// <summary>
/// Replacing a stored token by the one the server makes in its place. Only here, not on
/// <see cref="IScmConfiguration" />: what agents call works with that.
/// </summary>
public sealed partial class ScmConfigurationFile
{
    /// <summary>
    /// Replaces the token of the SCM <paramref name="expected" /> names, holding the file's lock from before the server
    /// is asked until the new token is saved, so no other renewal or change comes between. Before
    /// <paramref name="replace" /> runs, the stored token is still the expected one and the file has been written, so
    /// everything saving needs is known to work. From then on nothing is cancelled. Throws
    /// <see cref="ScmConfigurationException" /> or what <paramref name="replace" /> throws with nothing changed here, and
    /// <see cref="ScmTokenLostException" /> when the new token could not be saved.
    /// </summary>
    /// <param name="check">The last look before the replacement; what it throws ends the renewal.</param>
    /// <param name="replace">Asks the server for the new token.</param>
    /// <param name="fallback">The expiry to store when the server's answer has none.</param>
    public async Task<ScmEntry> ReplaceTokenAsync(
        ScmConnection expected,
        Func<CancellationToken, Task> check,
        Func<Task<ScmReplacedToken>> replace,
        ScmTokenExpiry fallback,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(replace);
        await using var lease = await LockAsync(cancellationToken).ConfigureAwait(false);
        var (records, choices) = LoadAll();
        var index = records.FindIndex(entry => Same(entry.Name, expected.Endpoint.Name));
        if (index < 0 || records[index].TokenEnv is not null || !IsFor(records[index], expected))
        {
            throw new ScmConfigurationException(
                $"SCM '{expected.Endpoint.Name}' or its token was changed meanwhile, perhaps by another renewal; this one "
                    + "changed nothing."
            );
        }

        await check(cancellationToken).ConfigureAwait(false);
        await ProveSavableAsync(records, choices, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var replaced = await replace().ConfigureAwait(false);
        records[index] = records[index] with
        {
            Token = replaced.Token,
            Protected = null,
            Expiry = replaced.Expiry ?? fallback,
        };
        return await SaveReplacedAsync(records, choices, expected.Endpoint.Name, replaced.Token).ConfigureAwait(false)
            ? Saved(records, expected.Endpoint.Name)
            : throw new ScmTokenLostException();
    }

    /// <summary>Ends once nobody holds the file's lock, at the latest after <paramref name="limit" />.</summary>
    public async Task UnlockedAsync(TimeSpan limit)
    {
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetElapsedTime(since) < limit)
        {
            try
            {
                await using var lease = await LockAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
            catch (ScmConfigurationException)
            { /* Still held: its own wait has passed. */
            }
        }
    }

    /// <summary>
    /// Does everything saving a new token does, with the tokens there are: encrypts, writes beside the file and replaces
    /// it. It leaves the file saying what it said.
    /// </summary>
    private async Task ProveSavableAsync(
        List<Record> records,
        Dictionary<string, string> choices,
        CancellationToken cancellationToken
    )
    {
        const string Probe = "harness checks that it can encrypt";
        try
        {
            if (Protector.Unprotect(Protector.Protect(Probe), "probe") is not Probe)
            {
                throw new CryptographicException("what was encrypted does not decrypt");
            }

            await WriteAsync(records, choices, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new ScmConfigurationException(
                $"A new token could not be saved in {FilePath}, so none was asked for: {FirstLine(exception.Message)}",
                exception
            );
        }
    }

    /// <summary>
    /// Saves the new token, which exists nowhere else yet, trying twice; true once the file holds it, whatever a step
    /// after that said.
    /// </summary>
    private async Task<bool> SaveReplacedAsync(
        List<Record> records,
        Dictionary<string, string> choices,
        string name,
        string token
    )
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await WriteAsync(records, choices, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            { /* What the file holds decides. */
            }

            try
            {
                if (Resolve(name).Token == token)
                {
                    return true;
                }
            }
            catch (Exception)
            { /* Not saved. */
            }
        }

        return false;
    }

    private bool IsFor(Record record, ScmConnection connection) =>
        Same(record.Name, connection.Endpoint.Name)
        && record.Kind == connection.Endpoint.Kind
        && record.Url == connection.Endpoint.BaseUrl
        && Token(record) == connection.Token;
}

/// <summary>The server replaced the token, and the new one could not be saved: neither works any more here.</summary>
public sealed class ScmTokenLostException : Exception
{
    public ScmTokenLostException()
        : this("The token was replaced, but the new one could not be saved.") { }

    public ScmTokenLostException(string message)
        : base(message) { }

    public ScmTokenLostException(string message, Exception inner)
        : base(message, inner) { }
}
