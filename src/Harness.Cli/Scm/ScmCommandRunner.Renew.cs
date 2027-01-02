using System.Globalization;
using Harness.Scm;

namespace Harness.Cli.Scm;

/// <summary>'harness scm renew': replaces a GitLab token after asking the user (<see cref="ScmRenewals" />).</summary>
internal sealed partial class ScmCommandRunner
{
    public Task<int> RenewAsync(ScmRenewSettings settings, CancellationToken token) =>
        GuardAsync("renew", () => RenewEntryAsync(settings, token));

    private async Task<int> RenewEntryAsync(ScmRenewSettings settings, CancellationToken token)
    {
        var expires = ScmRenewals.Date(settings.Expires, DateTimeOffset.UtcNow);
        if (!settings.Yes)
        {
            // what rules it out comes before the question
            if (
                await ScmRenewals.RefusalAsync(Store, settings.Name, http.Handler, token).ConfigureAwait(false) is
                { } refusal
            )
            {
                return await NotRenewedAsync(refusal).ConfigureAwait(false);
            }

            if (!await ConfirmedAsync(settings.Name, expires, token).ConfigureAwait(false))
            {
                await error.Writer.WriteLineAsync(
                    "harness scm renew: not confirmed, nothing was changed (--yes renews without asking).",
                    CancellationToken.None
                );
                return 1;
            }
        }

        var renewal = await ScmRenewals
            .RenewAsync(Store, settings.Name, expires, http.Handler, token)
            .ConfigureAwait(false);
        if (renewal.Entry is not { } entry)
        {
            return await NotRenewedAsync(renewal).ConfigureAwait(false);
        }

        // said also after Ctrl+C, which came too late to stop it: only the test is left out then
        return await DoneAsync(
                settings,
                "Renewed the token of",
                entry,
                test: !token.IsCancellationRequested,
                CancellationToken.None
            )
            .ConfigureAwait(false);
    }

    /// <summary>Asks on standard error, so --json output stays JSON; only y or yes renews.</summary>
    private async Task<bool> ConfirmedAsync(string name, DateOnly expires, CancellationToken token)
    {
        await error.Writer.WriteLineAsync(ScmRenewals.Warning, CancellationToken.None);
        await error.Writer.WriteAsync(
            string.Create(
                    CultureInfo.InvariantCulture,
                    $"Renew the token of SCM {name}, to expire on {expires:yyyy-MM-dd}? [y/N] "
                )
                .AsMemory(),
            CancellationToken.None
        );
        await error.Writer.FlushAsync(CancellationToken.None);
        var answer = await Task.Run(() => input.Open().ReadLine(), CancellationToken.None)
            .WaitAsync(token)
            .ConfigureAwait(false);
        return answer?.Trim().ToUpperInvariant() is "Y" or "YES";
    }

    private async Task<int> NotRenewedAsync(ScmRenewal renewal)
    {
        await error.Writer.WriteLineAsync("harness scm renew: " + renewal.Message, CancellationToken.None);
        if (renewal.Page is { } page)
        {
            await error.Writer.WriteLineAsync("Token page: " + page.AbsoluteUri, CancellationToken.None);
        }

        return 1;
    }
}
