namespace Harness.Scm;

/// <summary>A token a server just made in place of the old one: shown once, so it must be saved. Never shown as text.</summary>
/// <param name="Expiry">When it expires, as the server says; null when it does not say.</param>
public sealed record ScmReplacedToken(string Token, ScmTokenExpiry? Expiry)
{
    public override string ToString() => $"ScmReplacedToken {{ Token = {ScmTokens.Mask(Token)}, Expiry = {Expiry} }}";
}

/// <summary>
/// Replaces the token it is connected with by a new one, on servers that let a token do that (GitLab). Apart from
/// <see cref="IScmClient" />, so that nothing agents call can reach it. Dispose it when done.
/// </summary>
public interface IScmTokenRenewer : IDisposable
{
    /// <summary>
    /// Why the server would not let this token renew itself, in plain words, or null when it may. Changes nothing;
    /// throws <see cref="ScmException" /> when the server cannot be asked.
    /// </summary>
    Task<string?> ObstacleAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the token: from then on the old one no longer works anywhere. Asked at most once, and never cancelled:
    /// the new token comes only with this answer. A failure is a refusal, which leaves the old token as it was, unless
    /// <see cref="ScmException.OutcomeUnknown" /> says that nobody can tell.
    /// </summary>
    /// <param name="expires">The day from which the new token no longer works.</param>
    Task<ScmReplacedToken> ReplaceAsync(DateOnly expires);
}
