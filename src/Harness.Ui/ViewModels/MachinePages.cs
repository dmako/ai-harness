using System.Collections.ObjectModel;
using Avalonia.Styling;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Navigation;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>This page's settings kept for its user: the theme and the view a project opens on (app.js store).</summary>
public static class PageSettings
{
    public static readonly IReadOnlyList<Choice> Themes =
    [
        new("system", "System"),
        new("light", "Light"),
        new("dark", "Dark"),
    ];

    /// <summary>Applies the stored theme to the application (System follows the operating system).</summary>
    public static void ApplyTheme(IPreferences preferences)
    {
        if (Avalonia.Application.Current is { } app)
        {
            app.RequestedThemeVariant = preferences.Get("theme") switch
            {
                "light" => ThemeVariant.Light,
                "dark" => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
    }

    /// <summary>The view a project opens on from the sidebar (Overview unless chosen).</summary>
    public static string ProjectView(IPreferences preferences) =>
        preferences.Get("projectView") is { Length: > 0 } view && Route.ProjectViews.Any(v => v.View == view)
            ? view
            : "overview";
}

/// <summary>An SCM connection as Machine lists it (app.js scmConnections row).</summary>
public sealed partial class ScmRow(ScmEntry entry) : ObservableObject
{
    private static readonly Dictionary<string, string> Failures = new(StringComparer.Ordinal)
    {
        ["unreachable"] = "Unreachable",
        ["tls"] = "TLS failed",
        ["unauthorized"] = "Token rejected",
        ["forbidden"] = "Not permitted",
        ["not_found"] = "Not found",
        ["wrong_server"] = "Wrong server type",
        ["invalid"] = "Refused",
        ["rate_limited"] = "Rate limited",
        ["server"] = "Server error",
    };

    public ScmEntry Entry { get; private set; } = entry;

    /// <summary>A reload's copy of the connection: the row stays and shows what changed, its last test too.</summary>
    public void Update(ScmEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Lists.Same(entry, Entry, UiJsonContext.Default.ScmEntry))
        {
            return;
        }
        Entry = entry;
        Test = entry.LastTest;
        Expiry = entry.Expiry;
        foreach (
            var name in new[]
            {
                nameof(Entry),
                nameof(TypeLabel),
                nameof(HasAliases),
                nameof(Aliases),
                nameof(TokenLine),
                nameof(CanRenew),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }

    public string TypeLabel => ScmTypes.Label(Entry.Type);

    /// <summary>Whether its token can be replaced by a new one here: a GitLab token with an expiry date.</summary>
    public bool CanRenew => Entry.RenewUntil is not null;
    public bool HasAliases => Entry.Aliases.Count > 0;
    public string Aliases => "Also cloned from " + string.Join(", ", Entry.Aliases);

    /// <summary>Where its token comes from and whether it is there, never the token itself.</summary>
    public string TokenLine
    {
        get
        {
            if (Entry.TokenSource is "env")
            {
                return $"token from ${Entry.TokenEnv}" + (Entry.TokenAvailable ? $" ({Entry.Token})" : " (not set)");
            }
            if (Entry.TokenError is { Length: > 0 })
            {
                return "token cannot be decrypted: store it again";
            }
            return $"token {Entry.Token}" + (Entry.TokenEncrypted is false ? " (unencrypted)" : "");
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(TestLine),
        nameof(TestOk),
        nameof(TestFailed),
        nameof(TestHint),
        nameof(HasTestHint)
    )]
    public partial ScmTest? Test { get; set; } = entry.LastTest;

    /// <summary>When its token expires: as stored, or as a test just found.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ExpiryLine), nameof(ExpiryWarns))]
    public partial ScmExpiry? Expiry { get; private set; } = entry.Expiry;

    public string? ExpiryLine => Line(Expiry);
    public bool ExpiryWarns => Expiry?.Warn is true;

    /// <summary>"Token: expires 2027-03-01 (61 days left)"; null when the server says nothing about it.</summary>
    public static string? Line(ScmExpiry? expiry) => expiry?.Text is { Length: > 0 } text ? "Token: " + text : null;

    /// <summary>Shows a test's result, with the expiry date when it found one.</summary>
    public void Tested(ScmTest test)
    {
        ArgumentNullException.ThrowIfNull(test);
        Test = test;
        if (test.Expiry is { Known: true } found)
        {
            Expiry = found;
        }
    }

    [ObservableProperty]
    public partial bool Testing { get; set; }

    public bool TestOk => Test?.Ok is true;
    public bool TestFailed => Test is { Ok: false };

    public string TestLine
    {
        get
        {
            if (Testing)
            {
                return "Testing…";
            }
            if (Test is not { } t)
            {
                return "Not tested yet.";
            }
            if (t.Ok)
            {
                return "Connected"
                    + (t.Version is { Length: > 0 } v ? $" to version {v}" : "")
                    + (t.User is { Length: > 0 } u ? $" as {u}" : "")
                    + "."
                    + (t.Access?.Summary is { Length: > 0 } access ? " " + access : "")
                    + (t.Note is { Length: > 0 } note ? " " + note : "");
            }
            var failure = t.Failure is { } f ? Failures.GetValueOrDefault(f, "Failed") : "Failed";
            return t.Message is { Length: > 0 } m ? $"{failure}: {m}" : failure;
        }
    }

    public string? TestHint => Test is { Ok: false } t ? t.Hint : null;
    public bool HasTestHint => TestHint is { Length: > 0 };

    partial void OnTestingChanged(bool value) => OnPropertyChanged(nameof(TestLine));
}

/// <summary>The SCM server types and their names.</summary>
public static class ScmTypes
{
    public static readonly IReadOnlyList<Choice> All =
    [
        new("gitlab", "GitLab"),
        new("forgejo", "Forgejo"),
        new("github", "GitHub"),
    ];

    public static string Label(string type) => All.FirstOrDefault(c => c.Value == type)?.Label ?? type;
}

/// <summary>A shared provider server: its solution, state, detail and actions.</summary>
public sealed record SharedServerRow(SharedServer Server)
{
    public string Solution =>
        Server.ProjectName is { Length: > 0 } name
            ? name
            : Path.GetFileName(Server.Root.Replace('\\', '/').TrimEnd('/'));
    public string Href => Server.ProjectId is { } id ? Route.ProjectHref(id, "agents", "tools") : "";
    public bool HasProject => Server.ProjectId is not null;
    public string StateWord => (Server.Summary ?? Server.State ?? "").Split(", ")[0];

    /// <summary>"roslyn-backed-mcp · 2 sessions · 1.2 GB": the provider, then the summary after the state.</summary>
    public string Detail => string.Join(" · ", (Server.Summary ?? "").Split(", ").Skip(1).Prepend(Server.Provider));
    public string Line => Server.Provider + ": " + (Server.Summary ?? Server.State ?? "");

    /// <summary>"workspace ready: Harness.slnx loaded in 8.3 s, 21 projects", or nothing for a server without one.</summary>
    public string WorkspaceLine =>
        Server.Workspace is { } workspace ? "workspace " + workspace.State + ": " + workspace.Detail : "";

    public bool HasWorkspace => Server.Workspace is not null;
    public bool WorkspaceWarns => Server.Workspace is { Level: not "ok" };
    public bool Ready => StateWord is "ready";

    /// <summary>No server runs for it (TASK-0264): stopped, being started, or failed to start.</summary>
    public bool Stopped => Server.State is "stopped" or "starting" or "failed";

    /// <summary>A running server: Restart and Stop; a stopped one has Start instead.</summary>
    public bool Running => !Stopped;
    public bool Startable => Server.Startable;

    /// <summary>Start, or Retry after a start that failed.</summary>
    public string StartLabel => Server.State is "failed" ? "Retry" : "Start";
    public string StartName => StartLabel + " " + Server.Provider + " for " + Solution;
    public bool Idle => Server.State is "stopped";
    public bool Loading => !Ready && !Idle && Server.State is not "failed" && StateWord is not "stopping";
    public bool Bad => !Ready && !Loading && !Idle;

    /// <summary>Whether a start under way has ended: the server ready with its workspace loaded, or failed.</summary>
    internal bool Settled =>
        Server.State is "failed"
        || Server.Workspace?.State is "failed"
        || (Ready && Server.Workspace?.State is not ("loading" or "reloading" or "not loaded"));

    internal bool Failed => Server.State is "failed" || Server.Workspace?.State is "failed";

    public string Icon
    {
        get
        {
            if (Ready)
            {
                return "st-ok";
            }
            if (Idle)
            {
                return "st-backlog";
            }
            return Loading ? "st-warn" : "st-fail";
        }
    }
}

/// <summary>
/// The Machine page (app.js renderMachine): this page's settings, the Board's defaults, SCM connections, the developer
/// telemetry opt-in, the shared provider servers, where the machine's state lives, and the build.
/// </summary>
public sealed partial class MachinePage : PageViewModel
{
    private readonly UiServices _services;

    public MachinePage(UiServices services)
    {
        _services = services;
        Info = new MachineState(services);
        Update = new UpdateSection(services);
        Board = new BoardDefaultsSection(services);
        Scm = new ScmSection(services);
        Tools = new MachineToolsSection(services);
        Telemetry = new TelemetrySection(services, Info);
        Servers = new SharedServerSection(services, null);
        Theme = PageSettings.Themes.First(t => t.Value == (services.Host.Preferences.Get("theme") ?? "system"));
        ProjectView = ProjectViews.First(v => v.Value == PageSettings.ProjectView(services.Host.Preferences));
        foreach (var section in new SectionViewModel[] { Info, Update, Board, Tools, Scm, Servers })
        {
            section.Follow(services.Live);
            _ = section.LoadAsync();
        }
    }

    public MachineState Info { get; }
    public UpdateSection Update { get; }
    public BoardDefaultsSection Board { get; }
    public ScmSection Scm { get; }
    public MachineToolsSection Tools { get; }
    public TelemetrySection Telemetry { get; }
    public SharedServerSection Servers { get; }
    public static IReadOnlyList<Choice> Themes => PageSettings.Themes;
    public IReadOnlyList<Choice> ProjectViews { get; } =
    [.. Route.ProjectViews.Select(v => new Choice(v.View, v.Label))];

    [ObservableProperty]
    public partial Choice Theme { get; set; }

    [ObservableProperty]
    public partial Choice ProjectView { get; set; }

    partial void OnThemeChanged(Choice value)
    {
        _services.Host.Preferences.Set("theme", value.Value);
        PageSettings.ApplyTheme(_services.Host.Preferences);
    }

    partial void OnProjectViewChanged(Choice value)
    {
        _services.Host.Preferences.Set("projectView", value.Value);
        Route.DefaultProjectView = value.Value;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Info.Dispose();
            Update.Dispose();
            Board.Dispose();
            Scm.Dispose();
            Tools.Dispose();
            Servers.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>Where the machine's state lives and the build (GET /api/machine); Telemetry shows its opt-in.</summary>
public sealed partial class MachineState(UiServices services)
    : SectionViewModel("State", null, ["registry", "workspaces"])
{
    [ObservableProperty]
    public partial MachineInfo? Machine { get; private set; }

    public ObservableCollection<Fact> Paths { get; } = [];

    [ObservableProperty]
    public partial string BuildLine { get; private set; } = "";

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var m = await services.Api.MachineAsync(token);
        Machine = m;
        var global = m.Paths.Global;
        string Inside(string? path) =>
            path is { Length: > 0 } p && p.StartsWith(global, StringComparison.Ordinal) && p.Length > global.Length
                ? p[(global.Length + 1)..]
                : path ?? "";
        Lists.Sync(
            Paths,
            new[]
            {
                new Fact("Global folder", global),
                new Fact("Project registry", Inside(m.Paths.Registry)),
                new Fact("Workspaces", Inside(m.Paths.Workspaces)),
                new Fact("Workspace and user knowledge", Inside(m.Paths.Knowledge)),
            }.Where(f => f.Value.Length > 0)
        );
        var b = m.Build;
        BuildLine =
            $"harness {b.Version}"
            + (b.Commit is { Length: >= 12 } c ? $" · {c[..12]}" : "")
            + (b.Date is { Length: >= 10 } d ? $" · built {d[..10]}" : "")
            + (b.Platform is { Length: > 0 } p ? $" · {p}" : "")
            + (b.Runtime is { Length: > 0 } r ? $" · {r}" : "");
    }
}

/// <summary>
/// Whether GitHub has a newer harness release (GET /api/update, asked at most daily): up to date, or the version
/// available with its release notes' link and Update, which installs it over the running harness (after a confirm)
/// and says to restart.
/// </summary>
public sealed partial class UpdateSection(UiServices services) : SectionViewModel("Updates", null, [])
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(Heading),
        nameof(Note),
        nameof(Url),
        nameof(HasUrl),
        nameof(CanApply),
        nameof(Available),
        nameof(HasStatus),
        nameof(IsUpToDate),
        nameof(VersionLine),
        nameof(ApplyLabel),
        nameof(StatusIcon),
        nameof(ShowBanner),
        nameof(BannerTitle),
        nameof(BannerLine),
        nameof(Notes),
        nameof(HasNotes),
        nameof(CanCheck),
        nameof(ShowsCheck)
    )]
    public partial UpdateInfo? Info { get; private set; }

    /// <summary>Check for updates is running: the state badge says so, and it cannot be started again.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Heading), nameof(StatusIcon), nameof(CanCheck))]
    public partial bool Checking { get; private set; }

    /// <summary>
    /// No newer release known (up to date, unknown or not checked): the state badge, pointed at or focused, offers
    /// Check for updates, which asks GitHub now (TASK-0252).
    /// </summary>
    public bool CanCheck => ShowsCheck && !Checking;

    /// <summary>The state badge is the Check for updates button (also while its check runs, so focus stays on it).</summary>
    public bool ShowsCheck => Info is not null && !Available && Applied is null && !Applying;

    /// <summary>Asks GitHub now rather than taking the day's kept answer, then shows what it said.</summary>
    [RelayCommand]
    private async Task CheckAsync()
    {
        if (!CanCheck)
        {
            return;
        }
        Checking = true;
        try
        {
            Info = await services.Api.UpdateAsync(CancellationToken.None, refresh: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail("Could not check for updates", exception.Message);
        }
        finally
        {
            Checking = false;
        }
    }

    /// <summary>Shown in the page header once the answer is there.</summary>
    public bool HasStatus => Info is not null;

    public bool IsUpToDate => Info is { Newer: false, Latest: not null, Check: true } && Applied is null;

    public string StatusIcon =>
        (IsUpToDate, Available) switch
        {
            _ when Checking => "refresh",
            (true, _) => "st-ok",
            (_, true) when Applied is null => "up",
            _ => "level-info",
        };

    /// <summary>A newer release, or one just installed: the banner under the heading.</summary>
    public bool ShowBanner => Available || Applied is not null;

    public string BannerTitle
    {
        get
        {
            if (Applied is not null)
            {
                return "Restart to finish the update";
            }
            return Info is { Latest: { } latest } ? $"harness {latest} is ready to install" : "";
        }
    }

    public string BannerLine
    {
        get
        {
            if (Applied is { } applied)
            {
                return applied;
            }
            if (Info is not { } info)
            {
                return "";
            }
            var line =
                (
                    DateTimeOffset.TryParse(
                        info.Published,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal,
                        out var date
                    )
                        ? $"Published {date.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)} · "
                        : ""
                ) + $"you have {info.Current}";
            return info.CanApply || info.ApplyNote is not { Length: > 0 } why ? line : $"{line}. {why}";
        }
    }

    /// <summary>The newer release's notes as GitHub has them, Markdown, rendered in the banner; null once installed.</summary>
    public string? Notes => Applied is null && Available && Info?.Notes is { Length: > 0 } notes ? notes : null;

    public bool HasNotes => Notes is not null;

    /// <summary>"harness 0.13.0": the running version, beside its update state.</summary>
    public string VersionLine => Info is { } info ? "harness " + info.Current : "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApply), nameof(ApplyLabel), nameof(CanCheck), nameof(ShowsCheck))]
    public partial bool Applying { get; private set; }

    /// <summary>What the update did and that harness ui must be restarted; null until it ran.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(CanApply),
        nameof(Heading),
        nameof(IsUpToDate),
        nameof(StatusIcon),
        nameof(ShowBanner),
        nameof(BannerTitle),
        nameof(BannerLine),
        nameof(Notes),
        nameof(HasNotes),
        nameof(CanCheck),
        nameof(ShowsCheck)
    )]
    public partial string? Applied { get; private set; }

    public bool Available => Info?.Newer is true;

    public string Heading =>
        Info switch
        {
            null => "",
            _ when Checking => "Checking…",
            _ when Applied is not null => "Restart to finish the update",
            { Check: false } => "Not checked",
            { Newer: true } => $"{Info.Latest} available",
            { Newer: false } => "Up to date",
            { Latest: null } => "Unknown",
            _ => $"Newest release {Info.Latest}",
        };

    public string Note
    {
        get
        {
            if (Info is not { } info)
            {
                return "";
            }
            var published = info.Published is { Length: >= 10 } date ? $", published {date[..10]}" : "";
            return info switch
            {
                { Check: false } =>
                    $"This is harness {info.Current}. [update] check = false in the global config keeps GitHub from being asked; 'harness update --check' asks.",
                { Newer: true } => $"This is harness {info.Current}; {info.Latest}{published} is newer."
                    + (info.ApplyNote is { Length: > 0 } why ? " " + why : ""),
                { Newer: false } => $"This is harness {info.Current}; the newest release is {info.Latest}{published}.",
                { Latest: null } =>
                    $"This is harness {info.Current}. GitHub could not be asked ({info.Error ?? "no release found"}); harness tries again later.",
                _ => $"This build ({info.Current}) is not a release version, so it is not compared.",
            };
        }
    }

    /// <summary>The newest release's page on GitHub, with its notes.</summary>
    public Uri? Url => Info?.Url is { IsAbsoluteUri: true, Scheme: "https" or "http" } url ? url : null;

    public bool HasUrl => Url is not null;

    public bool CanApply => Info is { Newer: true, CanApply: true } && !Applying && Applied is null;

    public string ApplyLabel =>
        (Applying, Info?.Latest) switch
        {
            (true, _) => "Updating…",
            (_, { Length: > 0 } latest) => $"Update to {latest}",
            _ => "Update",
        };

    protected override async Task LoadCoreAsync(CancellationToken token) =>
        Info = await services.Api.UpdateAsync(token);

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (Info is not { } info || !CanApply)
        {
            return;
        }
        var confirm = new ConfirmDialog
        {
            Title = $"Update harness to {info.Latest}?",
            Sub = $"From {info.Current}",
            Message =
                "• The release for this platform is downloaded from GitHub and checked against its SHA256SUMS.\n"
                + "• The executables beside the running harness are replaced; the old ones are put back if anything fails.\n"
                + "• Restart harness ui afterwards to use the new version.",
            AcceptLabel = "Update",
        };
        if (!await services.Dialogs.ConfirmAsync(confirm))
        {
            return;
        }
        Applying = true;
        try
        {
            var applied = await services.Api.ApplyUpdateAsync(CancellationToken.None);
            Applied =
                $"harness {applied.Version} is installed. Restart harness ui (and the desktop app) to use it, then run 'harness migrate'.";
            services.Toasts.Show($"Updated to {applied.Version}: restart harness ui");
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail("Not updated", exception.Message);
        }
        finally
        {
            Applying = false;
        }
    }
}

/// <summary>The Board's defaults for projects without their own (app.js boardDefaults): sort and done-age.</summary>
public sealed partial class BoardDefaultsSection(UiServices services) : SectionViewModel("Board", null, [])
{
    private bool _applying;

    public IReadOnlyList<Choice> Sorts { get; } =
    [
        new("priority", "Priority"),
        new("id", "Id"),
        new("name", "Name"),
        new("created", "Created"),
        new("changed", "Last changed"),
    ];

    public IReadOnlyList<Choice> Ages { get; } =
    [
        .. new[] { 1, 3, 7, 14 }.Select(n => new Choice(
            n.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Shell.Plural(n, "day")
        )),
    ];

    [ObservableProperty]
    public partial Choice? Sort { get; set; }

    [ObservableProperty]
    public partial Choice? Age { get; set; }

    protected override async Task LoadCoreAsync(CancellationToken token) =>
        Show((await services.Api.BoardDefaultsAsync(token)).Defaults);

    partial void OnSortChanged(Choice? value)
    {
        if (!_applying && value is not null)
        {
            _ = SaveAsync(new BoardDefaultsChange { Sort = value.Value });
        }
    }

    partial void OnAgeChanged(Choice? value)
    {
        if (!_applying && value is not null)
        {
            _ = SaveAsync(
                new BoardDefaultsChange
                {
                    HideDoneDays = int.Parse(value.Value, System.Globalization.CultureInfo.InvariantCulture),
                }
            );
        }
    }

    private void Show(BoardDefaults defaults)
    {
        _applying = true;
        Sort = Sorts.FirstOrDefault(c => c.Value == defaults.Sort);
        Age = Ages.FirstOrDefault(c =>
            c.Value == defaults.HideDoneDays.ToString(System.Globalization.CultureInfo.InvariantCulture)
        );
        _applying = false;
    }

    private async Task SaveAsync(BoardDefaultsChange change)
    {
        try
        {
            Show(await services.Api.SetBoardDefaultsAsync(change, CancellationToken.None));
            services.Toasts.Show("Board default saved");
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }
}

/// <summary>This machine's SCM connections (app.js scmConnections): each with its test, edit and remove; Add.</summary>
public sealed partial class ScmSection(UiServices services) : SectionViewModel("SCM connections", null, [])
{
    public ObservableCollection<ScmRow> Rows { get; } = [];

    [ObservableProperty]
    public partial string? File { get; private set; }

    public bool IsEmpty => Rows.Count is 0;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var list = await services.Api.ScmAsync(token);
        Lists.Sync(Rows, list.Scm, e => e.Name, r => r.Entry.Name, e => new ScmRow(e), (r, e) => r.Update(e));
        File = list.File;
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private async Task TestAsync(ScmRow row)
    {
        row.Testing = true;
        try
        {
            row.Tested(
                await services.Api.TestScmAsync(
                    new ScmForm
                    {
                        Name = row.Entry.Name,
                        Type = "",
                        Address = "",
                    },
                    CancellationToken.None
                )
            );
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            row.Test = new ScmTest { Ok = false, Message = exception.Message };
        }
        finally
        {
            row.Testing = false;
        }
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        var form = ScmFormDialog.For(services, null);
        if (await services.Dialogs.ShowAsync(form))
        {
            await SavedAsync(form.Name.Trim());
        }
    }

    /// <summary>
    /// A saved connection is tested at once: the list says what its token can do, and the token's expiry date is stored.
    /// </summary>
    private async Task SavedAsync(string name)
    {
        await RefreshAsync(force: true);
        if (Rows.FirstOrDefault(r => string.Equals(r.Entry.Name, name, StringComparison.OrdinalIgnoreCase)) is { } row)
        {
            await TestAsync(row);
        }
    }

    [RelayCommand]
    private async Task EditAsync(ScmRow row)
    {
        if (await services.Dialogs.ShowAsync(ScmFormDialog.For(services, row.Entry)))
        {
            await SavedAsync(row.Entry.Name);
        }
    }

    /// <summary>
    /// Replaces the row's token. However it ends the list is read again; a renewal without a clear end is shown in a
    /// dialog of its own, since the form must not send it again.
    /// </summary>
    [RelayCommand]
    private async Task RenewAsync(ScmRow row)
    {
        if (await services.Dialogs.ShowAsync(ScmRenewDialog.For(services, row.Entry)) is not { } renewal)
        {
            return;
        }
        if (renewal.State is ScmRenewDialog.Renewed)
        {
            services.Toasts.Show($"Token of SCM {row.Entry.Name} renewed");
            await RefreshAsync(force: true);
            return;
        }
        await services.Dialogs.ShowAsync(ScmRenewalDialog.For(row.Entry.Name, renewal));
        await SavedAsync(row.Entry.Name);
    }

    [RelayCommand]
    private async Task RemoveAsync(ScmRow row)
    {
        var confirm = new ConfirmDialog
        {
            Title = $"Remove SCM {row.Entry.Name}?",
            Sub = row.Entry.Address,
            Message =
                "• Its token is deleted from this machine.\n• Projects on this server lose the merge request tools until it is added again.",
            AcceptLabel = "Remove",
            Danger = true,
            Trash = true,
        };
        if (!await services.Dialogs.ConfirmAsync(confirm))
        {
            return;
        }
        try
        {
            await services.Api.RemoveScmAsync(row.Entry.Name, CancellationToken.None);
            services.Toasts.Show($"Removed SCM {row.Entry.Name}");
            await RefreshAsync(force: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }
}

/// <summary>
/// Adding an SCM or editing one (app.js scmForm): name, type, URL, token (empty keeps the stored one on an edit) and
/// aliases; Test connection checks the values as typed before they are saved. For GitLab and Forgejo it also guides the
/// user through creating the token (ScmFormDialog.NewToken.cs).
/// </summary>
public sealed partial class ScmFormDialog : FormDialog<bool>
{
    private readonly UiServices _services;
    private readonly ScmEntry? _entry;
    private int _testRun;

    private ScmFormDialog(UiServices services, ScmEntry? entry)
    {
        _services = services;
        _entry = entry;
        Name = entry?.Name ?? "";
        ReadOnlyLevel = entry?.LastTest?.Access?.Level is ReadOnlyName;
        Type = entry is null ? null : ScmTypes.All.FirstOrDefault(c => c.Value == entry.Type);
        Address = entry?.Address ?? "";
        Aliases = [.. (entry?.Aliases ?? []).Select(a => new LineItem(a))];
    }

    public static ScmFormDialog For(UiServices services, ScmEntry? entry) =>
        new(services, entry)
        {
            Title = entry is null ? "Add an SCM" : $"Edit SCM {entry.Name}",
            Sub = "GitLab (API v4), Forgejo (API v1) or GitHub (REST API), authenticated with an access token.",
            Wide = true,
            AcceptLabel = entry is null ? "Add SCM" : "Save",
        };

    public static IReadOnlyList<Choice> Types => ScmTypes.All;
    public bool Editing => _entry is not null;
    public string TokenHint =>
        (Editing, Guided) switch
        {
            (true, true) => "Leave empty to keep the stored token, or paste a new one: harness tests it at once.",
            (true, false) => "Leave empty to keep the stored token.",
            (false, true) => "Paste the token here: harness tests it at once.",
            _ =>
                "A personal or project access token with API access (GitLab: api; GitHub: pull requests read and write).",
        };
    public string TokenPlaceholder => Editing ? "(unchanged)" : "";
    public ObservableCollection<LineItem> Aliases { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Guided), nameof(TokenHint))]
    public partial Choice? Type { get; set; }

    [ObservableProperty]
    public partial string Address { get; set; } = "";

    [ObservableProperty]
    public partial string Token { get; set; } = "";

    [ObservableProperty]
    public partial string? TestLine { get; private set; }

    [ObservableProperty]
    public partial bool TestOk { get; private set; }

    /// <summary>When the tested token expires, warning when that is close or past.</summary>
    [ObservableProperty]
    public partial string? TestExpiry { get; private set; }

    [ObservableProperty]
    public partial bool TestExpiryWarns { get; private set; }

    [RelayCommand]
    private void AddAlias() => Aliases.Add(new LineItem(""));

    [RelayCommand]
    private void RemoveAlias(LineItem alias) => Aliases.Remove(alias);

    /// <summary>Tests the values as typed (a saved one's own token when the field is left empty).</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task TestAsync()
    {
        ForgetTest();
        var run = _testRun;
        TestLine = "Testing…";
        Error = null;
        try
        {
            var test = await _services.Api.TestScmAsync(Form(), CancellationToken.None);
            if (run != _testRun)
            {
                return;
            }
            TestedAccess = test.Access;
            TestOk = test.Ok;
            TestLine = new ScmRow(
                new ScmEntry
                {
                    Name = Name,
                    Type = Type?.Value ?? "",
                    Address = Address,
                    LastTest = test,
                }
            ).TestLine;
            TestExpiry = ScmRow.Line(test.Expiry);
            TestExpiryWarns = test.Expiry?.Warn is true;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (run == _testRun)
            {
                TestLine = null;
                Error = exception.Message;
            }
        }
    }

    /// <summary>What was tested changed: its result goes, and one still on its way is not shown.</summary>
    private void ForgetTest()
    {
        _testRun++;
        TestLine = null;
        TestExpiry = null;
        TestExpiryWarns = false;
        TestedAccess = null;
    }

    protected override string? Validate()
    {
        if (Name.Trim().Length is 0)
        {
            return "Name: how projects and the CLI refer to it.";
        }
        if (Type is null)
        {
            return "Type: choose GitLab, Forgejo or GitHub.";
        }
        return Address.Trim().Length is 0 ? "URL: the server's base address." : null;
    }

    protected override async Task<bool> SendAsync(CancellationToken token)
    {
        var form = Form();
        await _services.Api.SaveScmAsync(
            _entry?.Name,
            new ScmForm
            {
                Name = form.Name,
                Type = form.Type,
                Address = form.Address,
                Token = form.Token,
                Aliases = [.. Aliases.Select(a => a.Text.Trim()).Where(a => a.Length > 0)],
            },
            token
        );
        _services.Toasts.Show(_entry is null ? $"SCM {Name.Trim()} added" : $"SCM {Name.Trim()} saved");
        return true;
    }

    private ScmForm Form() =>
        new()
        {
            Name = _entry?.Name ?? Name.Trim(),
            Type = Type?.Value ?? "",
            Address = Address.Trim(),
            Token = Token.Trim(),
        };
}

/// <summary>The developer telemetry opt-in as a switch (app.js telemetryCard): on asks for the collector's endpoint.</summary>
public sealed partial class TelemetrySection : ObservableObject
{
    private readonly UiServices _services;
    private readonly MachineState _machine;

    public TelemetrySection(UiServices services, MachineState machine)
    {
        _services = services;
        _machine = machine;
        // the opt-in shown is the server's once the machine's state is read
        machine.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MachineState.Machine))
            {
                Notify();
            }
        };
    }

    [ObservableProperty]
    public partial bool Editing { get; private set; }

    [ObservableProperty]
    public partial string Endpoint { get; set; } = "";

    [ObservableProperty]
    public partial string Token { get; set; } = "";

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial TelemetryState? Saved { get; private set; }

    private TelemetryState? State => Saved ?? _machine.Machine?.Telemetry;
    public bool Enabled => State?.Enabled is true;
    public string Heading => Enabled ? "Sharing" : "Not sharing";

    public string Note
    {
        get
        {
            if (!Enabled)
            {
                return "Turn on to send a daily report to a harness-collect server.";
            }
            var sent = State!.LastSent is { Length: > 0 } last ? "last sent " + Shell.Ago(last) : "nothing sent yet";
            return $"To {State.Endpoint}; {sent}, at most daily after a sync.";
        }
    }

    public string SaveLabel => Enabled ? "Save" : "Turn on";
    public string TokenPlaceholder =>
        State?.Endpoint is { Length: > 0 } ? "(unchanged)" : "if the collector asks for one";
    public bool CanChange => Enabled && !Editing;

    /// <summary>The switch: on opens the form, off stops sending.</summary>
    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (Enabled)
        {
            await SendAsync(new TelemetryChange { Enabled = false });
        }
        else
        {
            Edit();
        }
    }

    [RelayCommand]
    private void Edit()
    {
        Endpoint = State?.Endpoint ?? "";
        Token = "";
        Error = null;
        Editing = true;
        Notify();
    }

    [RelayCommand]
    private void Cancel()
    {
        Editing = false;
        Notify();
    }

    [RelayCommand]
    private Task SaveAsync() =>
        SendAsync(
            new TelemetryChange
            {
                Enabled = true,
                Endpoint = Endpoint.Trim(),
                Token = Token,
            }
        );

    private async Task SendAsync(TelemetryChange change)
    {
        try
        {
            Saved = await _services.Api.SetTelemetryAsync(change, CancellationToken.None);
            Editing = false;
            Error = null;
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Error = exception.Message;
        }
        Notify();
    }

    private void Notify()
    {
        foreach (
            var name in new[]
            {
                nameof(Enabled),
                nameof(Heading),
                nameof(Note),
                nameof(SaveLabel),
                nameof(TokenPlaceholder),
                nameof(CanChange),
            }
        )
        {
            OnPropertyChanged(name);
        }
    }
}

/// <summary>The shared provider servers (shared = true), the machine's or one project's.</summary>
public sealed partial class SharedServerSection(UiServices services, string? projectId)
    : SectionViewModel("C# sessions", projectId, [])
{
    public ObservableCollection<SharedServerRow> Rows { get; } = [];

    public bool IsEmpty => Rows.Count is 0;
    public bool ForProject => ProjectId is not null;

    public string EmptyText =>
        ForProject ? "No shared provider server serves this project." : "No C# sessions on this machine.";

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var answer = await services.Api.SharedServersAsync(ProjectId, token);
        Lists.Sync(Rows, answer.Servers.Select(s => new SharedServerRow(s)));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private Task RefreshNowAsync() => RefreshAsync(force: true);

    [RelayCommand]
    private Task RestartAsync(SharedServerRow row) =>
        ActAsync("restart", new SharedServerAction { Server = row.Server.Id });

    [RelayCommand]
    private Task StopAsync(SharedServerRow row) => ActAsync("stop", new SharedServerAction { Server = row.Server.Id });

    /// <summary>The longest a start is followed before the section stops polling it (a large solution loads for minutes).</summary>
    public static readonly TimeSpan StartFollowed = TimeSpan.FromMinutes(20);

    /// <summary>
    /// Starts a stopped shared provider for its project (TASK-0264): the server answers at once and starts it in the
    /// background; the row then follows it (starting, loading, ready) until it is ready or failed, a failure also as a
    /// toast.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task StartAsync(SharedServerRow row)
    {
        var provider = row.Server.Provider;
        // a second click while the first is under way starts nothing; another row's Start still works
        if (row.Server.ProjectId is not { } project || !row.Startable || !_starting.Add(project + "\n" + provider))
        {
            return;
        }
        try
        {
            await StartAndFollowAsync(project, provider);
        }
        finally
        {
            _starting.Remove(project + "\n" + provider);
        }
    }

    private readonly HashSet<string> _starting = new(StringComparer.Ordinal);

    private async Task StartAndFollowAsync(string project, string provider)
    {
        try
        {
            await services.Api.SharedServerAsync(
                "start",
                new SharedServerAction { Project = project, Provider = provider },
                CancellationToken.None
            );
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail("Starting " + provider + " failed", exception.Message);
            return;
        }

        // a broker does not say when its server's state changes: follow the row until the start settles
        var poll =
            services.Host.SessionSettle > TimeSpan.Zero ? services.Host.SessionSettle : TimeSpan.FromMilliseconds(50);
        var until = DateTime.UtcNow + StartFollowed;
        while (!_disposed && DateTime.UtcNow < until)
        {
            await RefreshAsync(force: true);
            var now = Rows.FirstOrDefault(r => r.Server.ProjectId == project && r.Server.Provider == provider);
            if (now is null || now.Settled)
            {
                if (now?.Failed is true)
                {
                    services.Toasts.Fail(
                        "Starting " + provider + " failed",
                        now.Server.Workspace?.Detail is { Length: > 0 } detail ? detail : now.Server.Summary
                    );
                }
                return;
            }
            await Task.Delay(poll);
        }
    }

    private bool _disposed;

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        base.Dispose(disposing);
    }

    private async Task ActAsync(string action, SharedServerAction body)
    {
        try
        {
            await services.Api.SharedServerAsync(action, body, CancellationToken.None);
            // a server takes a moment to change state
            await Task.Delay(services.Host.SessionSettle);
            await RefreshAsync(force: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }
}

/// <summary>A kind of search result, its words, what it is searched by, and whether it is shown.</summary>
public sealed partial class SearchKind(string kind, string label, string hint, Action changed) : ObservableObject
{
    public string Kind { get; } = kind;
    public string Label { get; } = label;
    public string Hint { get; } = hint;

    [ObservableProperty]
    public partial int Count { get; set; }

    [ObservableProperty]
    public partial bool On { get; set; } = true;

    partial void OnOnChanged(bool value) => changed();
}

/// <summary>A search result (app.js hitRow): what it is, where it lives, and the page it leads to.</summary>
public sealed record HitRow(SearchHit Hit)
{
    public string Href =>
        Hit.Kind switch
        {
            "project" => Route.ProjectHref(Hit.ProjectId ?? "", "overview"),
            "workspace" => Route.WorkspaceHref(Hit.Workspace ?? Hit.Title),
            "task" => Route.ProjectHref(Hit.ProjectId ?? "", "work", Hit.Ref),
            "blueprint" => Route.ProjectHref(Hit.ProjectId ?? "", "work"),
            _ when Hit.ProjectId is { } id => Route.ProjectHref(id, "knowledge"),
            _ when Hit.Workspace is { } w => Route.WorkspaceHref(w, "knowledge"),
            _ => "#/knowledge",
        };

    public string Where
    {
        get
        {
            if (Hit.Kind is "project" or "workspace")
            {
                return Hit.Detail ?? "";
            }
            if (Hit.Project is { Length: > 0 } project)
            {
                return project;
            }
            return Hit.Workspace is { Length: > 0 } w ? "workspace · " + w : "you · all your projects";
        }
    }

    public bool HasTag => Hit.Kind is "memory" or "task";
    public string Tag => Hit.Detail ?? "";
    public string? Brush => Hit.Kind is "memory" ? MemoryTypes.Brush(Hit.Detail ?? "") : null;
    public bool HasBrush => Brush is not null;
}

/// <summary>A kind's results.</summary>
public sealed record HitGroup(string Label, string Count, IReadOnlyList<HitRow> Hits);

/// <summary>
/// Search (app.js renderSearch): projects, workspaces, knowledge, tasks and blueprints across the machine, by the
/// address (#/search?q=…); kinds toggle; with fewer than two characters, what each kind is searched by.
/// </summary>
public sealed partial class SearchPage : PageViewModel
{
    private readonly UiServices _services;
    private SearchAnswer? _answer;

    public SearchPage(UiServices services, Route route)
    {
        _services = services;
        Kinds =
        [
            new("project", "Projects", "by name or folder", Draw),
            new("workspace", "Workspaces", "by name", Draw),
            new("memory", "Memories", "decisions, conventions, warnings… by their words", Draw),
            new("task", "Tasks", "by id or title", Draw),
            new("blueprint", "Blueprints", "by id, title or goal", Draw),
        ];
        Show(route);
    }

    public IReadOnlyList<SearchKind> Kinds { get; }
    public ObservableCollection<HitGroup> Groups { get; } = [];
    public IEnumerable<SearchKind> Present => Kinds.Where(k => k.Count > 0);

    [ObservableProperty]
    public partial string Query { get; set; } = "";

    [ObservableProperty]
    public partial string Searched { get; private set; } = "";

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial string? Nothing { get; private set; }

    [ObservableProperty]
    public partial bool Loading { get; private set; }

    public bool ShowsKinds => Searched.Length < 2;

    /// <summary>The address's query: searched when it has two characters or more.</summary>
    public void Show(Route route)
    {
        Query = route.Query;
        if (route.Query == Searched && _answer is not null)
        {
            return;
        }
        Searched = route.Query;
        OnPropertyChanged(nameof(ShowsKinds));
        Groups.Clear();
        _answer = null;
        if (Searched.Length >= 2)
        {
            _ = LoadAsync();
        }
    }

    [RelayCommand]
    private void Submit() => _services.Host.Navigation.Go(new Route { Page = "search", Query = Query.Trim() }.Href);

    private async Task LoadAsync()
    {
        Loading = true;
        try
        {
            _answer = await _services.Api.SearchAsync(Searched, CancellationToken.None);
            Error = null;
            foreach (var kind in Kinds)
            {
                kind.Count = _answer.Hits.Count(h => h.Kind == kind.Kind);
            }
            OnPropertyChanged(nameof(Present));
            Draw();
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Error = exception.Message;
        }
        finally
        {
            Loading = false;
        }
    }

    private void Draw()
    {
        if (_answer is not { } answer)
        {
            return;
        }
        var groups = Kinds
            .Where(k => k.On && k.Count > 0)
            .Select(k =>
            {
                var hits = answer.Hits.Where(h => h.Kind == k.Kind).Select(h => new HitRow(h)).ToArray();
                return new HitGroup(
                    k.Label,
                    hits.Length >= answer.PerKind
                        ? $"{hits.Length}+"
                        : hits.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    hits
                );
            })
            .ToArray();
        Groups.Clear();
        foreach (var group in groups)
        {
            Groups.Add(group);
        }
        Nothing = groups.Length is 0 ? $"Nothing matches “{Searched}”" : null;
    }
}

/// <summary>A docs section in the list beside the text.</summary>
public sealed partial class DocLink(string slug, string title) : ObservableObject
{
    public string Slug { get; } = slug;
    public string Title { get; } = title;

    /// <summary>Whether it is the section shown.</summary>
    [ObservableProperty]
    public partial bool Current { get; set; }

    public string Href => "#/docs/" + Uri.EscapeDataString(Slug);
}

/// <summary>A document's sections; its first section is its introduction, opened by the document's heading.</summary>
public sealed record DocGroup(string Title, DocLink? Intro, IReadOnlyList<DocLink> Items)
{
    public bool HasIntro => Intro is not null;
}

/// <summary>
/// Docs (app.js renderDocs): the guide and the reference this harness carries, one section at a time (#/docs/slug),
/// the list beside it, and the sections before and after to read on.
/// </summary>
public sealed partial class DocsPage : PageViewModel
{
    private readonly UiServices _services;
    private DocList? _list;

    public DocsPage(UiServices services, Route route)
    {
        _services = services;
        _ = ShowAsync(route);
    }

    public ObservableCollection<DocGroup> Groups { get; } = [];

    [ObservableProperty]
    public partial DocText? Doc { get; private set; }

    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    public partial DocLink? Previous { get; private set; }

    [ObservableProperty]
    public partial DocLink? Next { get; private set; }

    public async Task ShowAsync(Route route)
    {
        var slug = route.Item.Length > 0 ? route.Item : "guide";
        try
        {
            var list = _list is null ? _services.Api.DocsAsync(CancellationToken.None) : Task.FromResult(_list);
            var text = _services.Api.DocAsync(slug, CancellationToken.None);
            _list = await list;
            try
            {
                Doc = await text;
                Error = null;
            }
            catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
            {
                Doc = null;
                Error = exception.Message;
            }
            Draw(slug);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            Error = exception.Message;
        }
    }

    private void Draw(string slug)
    {
        var list = _list!;
        string Title(string doc) =>
            list.Docs.FirstOrDefault(d => d.Name.Equals(doc, StringComparison.OrdinalIgnoreCase))?.Title ?? doc;
        // the list is read once: another section only moves its mark
        if (Groups.Count is 0)
        {
            foreach (var g in list.Sections.GroupBy(s => s.Doc))
            {
                var items = g.Select(s => new DocLink(s.Slug, s.Title)).ToList();
                var intro = items.Count > 0 && items[0].Title == Title(g.Key) ? items[0] : null;
                Groups.Add(new DocGroup(Title(g.Key), intro, [.. items.Where(i => i != intro)]));
            }
        }
        foreach (var link in Groups.SelectMany(g => g.Intro is { } intro ? g.Items.Prepend(intro) : g.Items))
        {
            link.Current = link.Slug == slug;
        }
        var at = list.Sections.ToList().FindIndex(s => s.Slug == slug);
        Previous = at > 0 ? new DocLink(list.Sections[at - 1].Slug, list.Sections[at - 1].Title) : null;
        Next =
            at >= 0 && at < list.Sections.Count - 1
                ? new DocLink(list.Sections[at + 1].Slug, list.Sections[at + 1].Title)
                : null;
    }
}

/// <summary>One tool on this machine (GET /api/tools): its state in words, where it is, and what to do about it.</summary>
public sealed partial class MachineToolRow(ToolEntry entry) : ObservableObject
{
    private static readonly string[] Derived =
    [
        nameof(Entry),
        nameof(KindLabel),
        nameof(StateLabel),
        nameof(IsConfigured),
        nameof(IsBroken),
        nameof(IsInfo),
        nameof(IsAvailable),
        nameof(IsMissing),
        nameof(SetUpLabel),
        nameof(SetUpTip),
        nameof(HasHint),
        nameof(HasHomepage),
        nameof(IsProvider),
        nameof(IsOn),
        nameof(ShowsButton),
        nameof(SwitchName),
        nameof(SwitchTip),
        nameof(CanSetUp),
        nameof(CanSwitch),
        nameof(HasPin),
        nameof(HasVersionLine),
        nameof(FollowsReleases),
        nameof(PinLine),
        nameof(ReleaseFix),
        nameof(HasReleaseFix),
        nameof(ShowsUpdate),
        nameof(CanUpdate),
        nameof(UpdateLabel),
    ];

    public ToolEntry Entry { get; private set; } = entry;

    /// <summary>A reload's copy of the tool: the row stays (its controls with it) and shows what changed.</summary>
    public void Update(ToolEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Lists.Same(entry, Entry, UiJsonContext.Default.ToolEntry))
        {
            return;
        }
        Entry = entry;
        foreach (var name in Derived)
        {
            OnPropertyChanged(name);
        }
    }

    public string KindLabel =>
        Entry.Kind switch
        {
            "client" => "Agent",
            "provider" => "Provider",
            _ => "Search",
        };

    /// <summary>
    /// The state as a word; not being set up with one is an option, never a problem; only a broken one (still
    /// configured, but it cannot run) is.
    /// </summary>
    public string StateLabel =>
        Entry.State switch
        {
            "configured" => "Set up",
            "available" => "Detected",
            "off" => "Off",
            "broken" => "Broken",
            _ => "Not installed",
        };

    public bool IsConfigured => Entry.State is "configured";
    public bool IsBroken => Entry.State is "broken";
    public bool IsInfo => !IsConfigured && !IsBroken;
    public bool IsAvailable => Entry.State is "available" or "off";
    public bool IsMissing => Entry.State is "missing";

    public string SetUpLabel =>
        (Entry.State, Entry.Kind) switch
        {
            ("off", _) => "Turn on",
            ("broken", _) => "Turn off",
            (_, "client") => "Add harness",
            _ => "Set up",
        };

    /// <summary>What setting it up does, as the button's tooltip.</summary>
    public string SetUpTip =>
        (Entry.State, Entry.Kind) switch
        {
            ("off", _) => "Switch it back on in the global config",
            ("broken", _) => $"Set enabled = false in [providers.{Entry.Name}] in the global config",
            (_, "client") => $"Add the harness MCP server to {Entry.Title}'s user configuration",
            _ => $"Add [providers.{Entry.Name}] with this command to the global config",
        };

    public bool HasHint => (IsMissing || IsBroken) && Entry.Hint is { Length: > 0 };
    public bool HasHomepage => Entry.Homepage is { Length: > 0 };

    /// <summary>A provider has a switch, as telemetry does: on or off whatever its state, once it is installed.</summary>
    public bool IsProvider => Entry.Kind is "provider";

    /// <summary>The switch's position: set up or broken is on; off, detected or not installed is off.</summary>
    public bool IsOn => Entry.On;

    /// <summary>The set-up button, for what has no switch (agents, search).</summary>
    public bool ShowsButton => Entry.CanSetUp && !IsProvider;

    public string SwitchName => $"Use {Entry.Title}";

    /// <summary>What the switch does, as its tooltip.</summary>
    public string SwitchTip =>
        (IsOn, Entry.State) switch
        {
            (true, _) => "Switch it off in the global config (enabled = false)",
            (_, "available") when Entry.Name is "roslyn-backed-mcp" =>
                $"Add [providers.{Entry.Name}] to the global config: C# projects then start it with dnx",
            (_, "available") => $"Add [providers.{Entry.Name}] with this command to the global config",
            (_, "missing") => "Not installed: install it first",
            _ => "Switch it back on in the global config",
        };

    [ObservableProperty]
    public partial bool Busy { get; set; }

    public bool CanSetUp => Entry.CanSetUp && !Busy;
    public bool CanSwitch => IsProvider && !IsMissing && !Busy;

    /// <summary>A provider started through dnx with its package pinned: it shows the version and can be updated.</summary>
    public bool HasPin => Entry.Package is { Length: > 0 } && Entry.Version is { Length: > 0 };

    /// <summary>The newest stable version of the pinned package above the configured one; null when there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(PinLine),
        nameof(CanUpdate),
        nameof(ShowsUpdate),
        nameof(UpdateLabel),
        nameof(ReleaseFix),
        nameof(HasReleaseFix)
    )]
    public partial string? Latest { get; set; }

    /// <summary>
    /// A tool harness does not pin but follows the releases of (codebase-memory-mcp found here, TASK-0279): the
    /// versions request says which version it prints and how to update it when a newer release is out.
    /// </summary>
    public bool FollowsReleases => Entry.Name is "codebase-memory" && Entry.Path is { Length: > 0 } && !HasPin;

    /// <summary>The version such a tool prints, from the versions request; null until it answers.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinLine), nameof(HasVersionLine), nameof(ReleaseFix), nameof(HasReleaseFix))]
    public partial ToolVersion? Released { get; set; }

    /// <summary>The version line: a pinned package's, or the version a followed tool prints.</summary>
    public bool HasVersionLine => HasPin || FollowsReleases && Released is not null;

    /// <summary>How to update a followed tool to its newer release (harness does not install it); null when none is out.</summary>
    public string? ReleaseFix => FollowsReleases && Latest is { Length: > 0 } ? Released?.Fix : null;

    public bool HasReleaseFix => ReleaseFix is { Length: > 0 };

    /// <summary>"Darylmcd.RoslynMcp 5.5.0 · 5.6.0 available": the pinned package and version, and a newer one.</summary>
    public string PinLine
    {
        get
        {
            if (!HasPin)
            {
                if (!FollowsReleases || Released is not { } released)
                {
                    return "";
                }
                var found = $"{released.Package} {released.Version}";
                return Latest is { Length: > 0 } newer ? $"{found} · {newer} available" : found;
            }
            var pinned = $"{Entry.Package} {Entry.Version}";
            if (Latest is { Length: > 0 } latest)
            {
                return $"{pinned} · {latest} available";
            }
            return Entry.DefaultVersion is { Length: > 0 } harness && harness != Entry.Version
                ? $"{pinned} · harness uses {harness}"
                : pinned;
        }
    }

    public bool ShowsUpdate => HasPin && Latest is { Length: > 0 };
    public bool CanUpdate => ShowsUpdate && !Busy;
    public string UpdateLabel => Latest is { Length: > 0 } latest ? "Update to " + latest : "Update";

    /// <summary>After an update: shared servers still run the old version, and Restart stops them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRestart))]
    public partial bool RestartOffered { get; set; }

    public bool CanRestart => RestartOffered && !Busy;

    partial void OnBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanSetUp));
        OnPropertyChanged(nameof(CanSwitch));
        OnPropertyChanged(nameof(CanUpdate));
        OnPropertyChanged(nameof(CanRestart));
    }
}

/// <summary>
/// The agent clients and provider tools harness detects on this machine (Claude Code, Codex, ripgrep, fd, ripwire,
/// codebase-memory-mcp, Roslyn-Backed-MCP): each set up, detected (offered: one click sets it up), off or not installed (with how to
/// install it). Not using one is a choice, so none of those is shown as a warning; a broken one (still configured,
/// but it cannot run: a removed pack) is, with what to do instead and a button that turns it off.
/// </summary>
public sealed partial class MachineToolsSection(UiServices services)
    : SectionViewModel("Agents and providers", null, [])
{
    public ObservableCollection<MachineToolRow> Rows { get; } = [];

    [ObservableProperty]
    public partial string? Config { get; private set; }

    /// <summary>"2 detected and ready to set up": the offer, or null when there is nothing to offer.</summary>
    public string? Offer =>
        Rows.Count(r => r.Entry.State is "available") switch
        {
            0 => null,
            1 => "1 detected and ready to set up",
            var n => $"{n} detected and ready to set up",
        };

    public bool HasOffer => Offer is not null;

    /// <summary>
    /// The newest version of each pinned package, and the version and newest release of each followed tool, kept
    /// across reloads: it is asked for once a load.
    /// </summary>
    private Dictionary<string, ToolVersion> _versions = new(StringComparer.Ordinal);

    /// <summary>The package sources the newest versions could not be read from, each with why and how to fix it.</summary>
    public ObservableCollection<PackageSourceFailure> Problems { get; } = [];

    public bool HasProblems => Problems.Count > 0;

    /// <summary>The versions request of the last load, while it runs (tests wait for it).</summary>
    public Task Versions { get; private set; } = Task.CompletedTask;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        var list = await services.Api.ToolsAsync(token);
        Show(list.Tools, list.Config);
        // the package sources are slow: the list is shown first and the versions arrive after it
        if (Rows.Any(row => row.HasPin || row.FollowsReleases))
        {
            Versions = LoadVersionsAsync(token);
        }
    }

    private async Task LoadVersionsAsync(CancellationToken token)
    {
        try
        {
            var versions = await services.Api.ToolVersionsAsync(token);
            _versions = versions.Versions.ToDictionary(v => v.Name, StringComparer.Ordinal);
            Lists.Sync(Problems, versions.Problems);
            OnPropertyChanged(nameof(HasProblems));
            foreach (var row in Rows)
            {
                row.Released = Released(row.Entry);
                row.Latest = Latest(row.Entry);
            }
        }
        catch (Exception exception)
            when (exception is HarnessApiException or HttpRequestException or OperationCanceledException)
        {
            // no newer version is offered when the sources cannot be read; the rows stay as they are
        }
    }

    /// <summary>
    /// The newest version known for a tool, when it is above the version it pins now (or, for a followed tool, the
    /// version it prints).
    /// </summary>
    private string? Latest(ToolEntry tool) =>
        _versions.GetValueOrDefault(tool.Name) is { Latest: { } latest } known
        && (tool.Version ?? known.Version) is { } version
        && Compare(latest, version) > 0
            ? latest
            : null;

    /// <summary>What the versions request says about a tool harness does not pin; null for a pinned one.</summary>
    private ToolVersion? Released(ToolEntry tool) =>
        tool.Package is null ? _versions.GetValueOrDefault(tool.Name) : null;

    /// <summary>Compares the numbers of two versions ("5.6.0" above "5.5.0"); labels are not compared.</summary>
    private static int Compare(string left, string right)
    {
        static long[] Numbers(string text) =>
            [
                .. text.Split('-', 2)[0]
                    .Split('+', 2)[0]
                    .Split('.')
                    .Select(part => long.TryParse(part, out var n) ? n : 0),
            ];
        var (a, b) = (Numbers(left), Numbers(right));
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var x = i < a.Length ? a[i] : 0;
            var y = i < b.Length ? b[i] : 0;
            if (x != y)
            {
                return x.CompareTo(y);
            }
        }
        return 0;
    }

    private void Show(IReadOnlyList<ToolEntry> tools, string? config, string? restart = null)
    {
        Lists.Sync(
            Rows,
            tools,
            t => t.Name,
            r => r.Entry.Name,
            t => new MachineToolRow(t)
            {
                Released = Released(t),
                Latest = Latest(t),
                RestartOffered = t.Name == restart,
            },
            (r, t) =>
            {
                r.Update(t);
                r.Released = Released(t);
                r.Latest = Latest(t);
                r.RestartOffered = t.Name == restart;
            }
        );
        Config = config ?? Config;
        OnPropertyChanged(nameof(Offer));
        OnPropertyChanged(nameof(HasOffer));
    }

    /// <summary>
    /// Pins a provider's package to the newest version in the global config; when shared servers of it still run
    /// the old version, its row then offers Restart.
    /// </summary>
    [RelayCommand]
    private async Task UpdateAsync(MachineToolRow row)
    {
        if (!row.CanUpdate || row.Latest is not { } version)
        {
            return;
        }
        row.Busy = true;
        try
        {
            var answer = await services.Api.UpdateToolAsync(row.Entry.Name, version, CancellationToken.None);
            services.Toasts.Show(answer.Result.Message);
            Show(answer.Tools, null, answer.Running > 0 ? row.Entry.Name : null);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail($"Could not update {row.Entry.Title}", exception.Message);
        }
        finally
        {
            row.Busy = false;
        }
    }

    /// <summary>Stops the provider's running shared servers, so the next question starts the version pinned now.</summary>
    [RelayCommand]
    private async Task RestartAsync(MachineToolRow row)
    {
        if (!row.CanRestart)
        {
            return;
        }
        row.Busy = true;
        try
        {
            var answer = await services.Api.RestartToolAsync(row.Entry.Name, CancellationToken.None);
            services.Toasts.Show(answer.Result.Message);
            Show(answer.Tools, null);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail($"Could not restart {row.Entry.Title}", exception.Message);
        }
        finally
        {
            row.Busy = false;
        }
    }

    [RelayCommand]
    private async Task SetUpAsync(MachineToolRow row)
    {
        if (!row.CanSetUp)
        {
            return;
        }
        row.Busy = true;
        try
        {
            var answer = await services.Api.SetUpToolAsync(row.Entry.Name, CancellationToken.None);
            services.Toasts.Show(answer.Result.Message);
            Show(answer.Tools, null);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail($"Could not set up {row.Entry.Title}", exception.Message);
        }
        finally
        {
            row.Busy = false;
        }
    }

    /// <summary>Switches a provider the other way (on or off) in the global config, whatever its state.</summary>
    [RelayCommand]
    private async Task SwitchAsync(MachineToolRow row)
    {
        if (!row.CanSwitch)
        {
            return;
        }
        var on = !row.IsOn;
        row.Busy = true;
        try
        {
            var answer = await services.Api.SwitchToolAsync(row.Entry.Name, on, CancellationToken.None);
            services.Toasts.Show(answer.Result.Message);
            Show(answer.Tools, null);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail($"Could not turn {row.Entry.Title} {(on ? "on" : "off")}", exception.Message);
            // the switch moved on its own when clicked: a new row puts it back where the configuration is
            var at = Rows.IndexOf(row);
            if (at >= 0)
            {
                Rows[at] = new MachineToolRow(row.Entry) { Latest = row.Latest, RestartOffered = row.RestartOffered };
            }
        }
        finally
        {
            row.Busy = false;
        }
    }
}
