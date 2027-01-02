using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// Renewing a GitLab token: the user chooses the new expiry date, then confirms what a renewal breaks. A refusal, which
/// changed nothing, stays in the form for another date; any other end closes it, so that it is not sent again.
/// </summary>
public sealed partial class ScmRenewDialog : FormDialog<ScmRenewal?>
{
    internal const string Renewed = "renewed";
    private const string Refused = "refused";
    private const string DateFormat = "yyyy-MM-dd";

    private readonly UiServices _services;
    private readonly string _name;
    private DateOnly _confirmed;

    private ScmRenewDialog(UiServices services, ScmEntry entry)
    {
        _services = services;
        _name = entry.Name;
        Expires = DateTime.TryParseExact(
            entry.RenewUntil,
            DateFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var until
        )
            ? until
            : null;
    }

    public static ScmRenewDialog For(UiServices services, ScmEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new(services, entry)
        {
            Title = $"Renew the token of SCM {entry.Name}",
            Sub = entry.Address,
            AcceptLabel = "Renew token",
            Danger = true,
        };
    }

    /// <summary>The first day it may expire on: GitLab counts days in UTC, and one that has begun is over.</summary>
    private static DateTime First => DateTime.UtcNow.Date.AddDays(1);

    [ObservableProperty]
    public partial DateTime? Expires { get; set; }

    /// <summary>The server's token page, when a refusal means that the user needs a new token.</summary>
    [ObservableProperty]
    public partial Uri? Page { get; private set; }

    /// <summary>Not while GitLab is asked: how that ends must be seen.</summary>
    public override void Cancel()
    {
        if (!Busy)
        {
            base.Cancel();
        }
    }

    protected override string? Validate()
    {
        if (Reviewing)
        {
            return null; // checked before it was shown
        }
        Page = null;
        if (Expires is not { } expires)
        {
            return "Choose the date the new token expires on.";
        }
        return expires.Date < First ? "The new token must expire after today." : null;
    }

    protected override string Review()
    {
        _confirmed = DateOnly.FromDateTime(Expires!.Value);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"• The old token stops working at once, everywhere it is used: on other machines, in scripts and in CI too.\n• Only harness on this machine gets the new one, and it never shows it.\n• The new token expires on {_confirmed:yyyy-MM-dd}."
        );
    }

    protected override async Task<ScmRenewal?> SendAsync(CancellationToken token)
    {
        ReviewText += "\n\nRenewing… Leave this open until GitLab has answered.";
        ScmRenewal renewal;
        try
        {
            renewal = await _services.Api.RenewScmAsync(_name, _confirmed, token);
        }
        catch (Exception exception)
            when (exception is HttpRequestException or HarnessApiException { Status: 0 or >= 500 })
        {
            // harness ui may still be at it, or have done it: that is not for this form to repeat
            return new ScmRenewal
            {
                State = "unknown",
                Message =
                    $"harness ui did not say how the renewal ended ({exception.Message}). It may still finish. Close this to test the connection: when the token is rejected, create a new one and store it with Edit.",
            };
        }
        if (renewal.State is Refused)
        {
            BackCommand.Execute(null);
            Page = renewal.Page is { Scheme: "http" or "https" } page ? page : null;
            throw new HarnessApiException(renewal.Message);
        }
        return renewal;
    }
}

/// <summary>A renewal that ended without a new token stored, or without a clear end: what to do now.</summary>
public sealed class ScmRenewalDialog : DialogViewModel<bool>
{
    public required string Message { get; init; }
    public Uri? Page { get; init; }

    public static ScmRenewalDialog For(string name, ScmRenewal renewal)
    {
        ArgumentNullException.ThrowIfNull(renewal);
        return new()
        {
            Title = renewal.State is "token_lost"
                ? $"SCM {name} needs a new token"
                : $"SCM {name}: test the connection",
            Message = renewal.Message,
            Page = renewal.Page is { Scheme: "http" or "https" } page ? page : null,
            AcceptLabel = "Close",
            HasCancel = false,
        };
    }

    protected override Task AcceptAsync()
    {
        Close(true);
        return Task.CompletedTask;
    }
}
