using System.Globalization;

namespace Harness.Scm.Gitlab;

/// <summary>
/// Renews a GitLab token with <c>POST /personal_access_tokens/self/rotate</c>: GitLab revokes the old one and makes the
/// new one in one transaction, so a refusal leaves the old one working. Asking again with a replaced token would make
/// GitLab revoke the new one too, so the token is read first (<see cref="ObstacleAsync" />, which has no such effect)
/// and the POST is sent once.
/// </summary>
internal sealed class GitlabTokenRenewer(ScmConnection connection, HttpMessageHandler handler, ScmLimits limits)
    : IScmTokenRenewer
{
    private const string Self = "api/v4/personal_access_tokens/self";

    private readonly ScmHttpClient _http = new(connection, handler, limits, headers =>
        headers.Add("PRIVATE-TOKEN", connection.Token)
    );

    private static GitlabJsonContext Json => GitlabJsonContext.Default;

    public async Task<string?> ObstacleAsync(CancellationToken cancellationToken)
    {
        GlToken token;
        try
        {
            token = (await _http.GetAsync(Self, Json.GlToken, cancellationToken).ConfigureAwait(false)).Value;
        }
        catch (ScmException exception) when (exception.Kind is ScmErrorKind.Unauthorized)
        {
            return "GitLab rejects the token: it is expired or revoked.";
        }
        catch (ScmException exception)
            when (exception.Kind is ScmErrorKind.Invalid or ScmErrorKind.NotFound or ScmErrorKind.Forbidden)
        {
            return "GitLab does not show this token's details, so harness cannot tell whether it may renew itself.";
        }
        catch (ScmException exception) when ((int?)exception.Status is >= 300 and < 400)
        {
            throw new ScmException(
                ScmErrorKind.WrongServer,
                $"{connection.Endpoint.BaseUrl.AbsoluteUri.TrimEnd('/')} redirects to another address: set the "
                    + "connection's URL to that address.",
                exception.Status,
                exception
            );
        }

        if (token.Granular is true || token.Scopes?.Contains("granular") is true)
        {
            return "The token is fine-grained, and harness cannot tell whether it may renew itself.";
        }

        if (
            token.Scopes is not { } scopes
            || !(scopes.Contains(GitlabProvider.WriteScope) || scopes.Contains(GitlabProvider.RenewScope))
        )
        {
            return $"The token may not renew itself: it has neither the `{GitlabProvider.RenewScope}` nor the "
                + $"`{GitlabProvider.WriteScope}` scope.";
        }

        return GitlabClient.Expiry(token.ExpiresAt) switch
        {
            { At: null } => "The token has no expiry date, so there is nothing to renew.",
            { } expiry when expiry.Expired(DateTimeOffset.UtcNow) => $"The token expired on {expiry.Date}.",
            _ => null,
        };
    }

    public async Task<ScmReplacedToken> ReplaceAsync(DateOnly expires)
    {
        var rotated = await _http
            .PostOnceAsync(
                Self + "/rotate",
                new GlRotateBody(expires.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                Json.GlRotateBody,
                Json.GlRotated
            )
            .ConfigureAwait(false);
        return rotated.Token?.Trim() is { Length: > 0 } token
            ? new ScmReplacedToken(token, GitlabClient.Expiry(rotated.ExpiresAt))
            : throw new ScmException(
                ScmErrorKind.Server,
                $"{connection.Endpoint.BaseUrl.Host}: its answer has no new token."
            )
            {
                OutcomeUnknown = true,
            };
    }

    public void Dispose() => _http.Dispose();
}
