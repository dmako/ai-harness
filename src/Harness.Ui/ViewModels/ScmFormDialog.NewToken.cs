using CommunityToolkit.Mvvm.ComponentModel;
using Harness.Ui.Api;

namespace Harness.Ui.ViewModels;

/// <summary>
/// Creating the token: the user chooses what agents may do, Create token opens the server's token page filled in, and
/// the token pasted back is tested at once. The server builds the links (/api/scm/new-token), asked for ahead of the
/// click because a browser opens a new tab only straight from one.
/// </summary>
public sealed partial class ScmFormDialog
{
    private const string ReadOnlyName = "read_only";
    private const string ReadWriteName = "read_write";
    private const string AddressFirst = "Enter the server's URL first.";

    /// <summary>The type and URL the links are for: they are not offered for any other.</summary>
    private (string? Type, string Address) _linksFor;
    private int _asked;

    /// <summary>Whether the type has links to create a token with.</summary>
    public bool Guided => Type?.Value is "gitlab" or "forgejo";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReadWriteLevel))]
    [NotifyPropertyChangedFor(
        nameof(CreateLink),
        nameof(CanCreate),
        nameof(TokenPage),
        nameof(Scopes),
        nameof(ScopesNote),
        nameof(LacksRights),
        nameof(LacksRightsLine)
    )]
    public partial bool ReadOnlyLevel { get; set; }

    public bool ReadWriteLevel
    {
        get => !ReadOnlyLevel;
        set => ReadOnlyLevel = !value;
    }

    /// <summary>The type's links by level; the last ones stay while the URL is typed, for their scopes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CreateLink),
        nameof(CanCreate),
        nameof(TokenPage),
        nameof(Scopes),
        nameof(ScopesNote)
    )]
    private partial ScmNewTokens? Links { get; set; }

    /// <summary>Why there is no link yet.</summary>
    [ObservableProperty]
    public partial string? LinkProblem { get; private set; }

    private ScmNewToken? Chosen =>
        Links?.Levels.FirstOrDefault(l => l.Level == (ReadOnlyLevel ? ReadOnlyName : ReadWriteName));
    private bool Current => _linksFor == (Type?.Value, Address.Trim());

    public Uri? CreateLink => Current && Chosen?.Link is { Scheme: "http" or "https" } link ? link : null;
    public Uri? TokenPage => Current && Chosen?.Page is { Scheme: "http" or "https" } page ? page : null;
    public bool CanCreate => CreateLink is not null;

    public string? Scopes =>
        Chosen is { } chosen ? "Scopes to select, if the page does not: " + string.Join(", ", chosen.Scopes) : null;
    public string? ScopesNote => Chosen?.Note?.Replace("`", "", StringComparison.Ordinal);

    /// <summary>What the tested token's scopes allow.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LacksRights), nameof(LacksRightsLine))]
    private partial ScmAccess? TestedAccess { get; set; }

    /// <summary>The tested token may not do what was chosen: another one is offered.</summary>
    public bool LacksRights =>
        Guided && TestedAccess is { } access && (access.Read is "no" || (ReadWriteLevel && access.Write is "no"));

    public string LacksRightsLine =>
        $"This token cannot do all you chose ({(ReadOnlyLevel ? "Read only" : "Read and write")}). Create another one and paste it above:";

    partial void OnTypeChanged(Choice? value)
    {
        Links = null;
        ForgetTest();
        _ = AskLinksAsync();
    }

    partial void OnAddressChanged(string value)
    {
        ForgetTest();
        _ = AskLinksAsync();
    }

    /// <summary>A pasted token is tested at once; one being typed waits for Test connection.</summary>
    partial void OnTokenChanged(string oldValue, string newValue)
    {
        ForgetTest();
        if (CanCreate && Pasted(oldValue, newValue))
        {
            _ = TestAsync();
        }
    }

    /// <summary>Whether more than one character came in at once, over a selection or not.</summary>
    private static bool Pasted(string before, string after)
    {
        var shorter = Math.Min(before.Length, after.Length);
        var start = 0;
        while (start < shorter && before[start] == after[start])
        {
            start++;
        }
        var end = 0;
        while (end < shorter - start && before[^(end + 1)] == after[^(end + 1)])
        {
            end++;
        }
        return after.Length - start - end > 1 && after.Trim().Length > 0;
    }

    /// <summary>Asks for the links of the type and URL as typed; only the last question's answer counts.</summary>
    private async Task AskLinksAsync()
    {
        var asked = ++_asked;
        var (type, address) = (Type?.Value, Address.Trim());
        NotifyLinks();
        LinkProblem = AddressFirst;
        if (
            !Guided
            || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri is not { Scheme: "http" or "https", Host.Length: > 0 }
        )
        {
            return;
        }
        LinkProblem = null;
        try
        {
            var links = await _services.Api.NewScmTokenAsync(type!, address, CancellationToken.None);
            if (asked == _asked)
            {
                _linksFor = (type, address);
                Links = links;
                NotifyLinks();
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (asked == _asked)
            {
                LinkProblem = exception.Message;
            }
        }
    }

    private void NotifyLinks()
    {
        OnPropertyChanged(nameof(CreateLink));
        OnPropertyChanged(nameof(CanCreate));
        OnPropertyChanged(nameof(TokenPage));
    }
}
