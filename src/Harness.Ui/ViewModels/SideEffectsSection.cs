using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// A C# member that changes state in Architecture › Side effects: its type and name, where it is declared, its
/// mutation scopes in words and how many places outside its type call it.
/// </summary>
/// <param name="Member">The member as last answered.</param>
/// <param name="Measuring">Whether the background measurer works on the project now.</param>
public sealed record SideEffectRow(MutatingMemberRow Member, bool Measuring = false)
{
    /// <summary>Equal when the member reads the same, so a reload keeps the row.</summary>
    public bool Equals(SideEffectRow? other) =>
        other is not null
        && Freshness == other.Freshness
        && Lists.Same(Member, other.Member, UiJsonContext.Default.MutatingMemberRow);

    public override int GetHashCode() => HashCode.Combine(Member.Path, Member.Line, Member.Name);

    /// <summary>Which member it is, whatever is known of it.</summary>
    public (string Path, int Line, string Type, string Name) Key =>
        (Member.Path, Member.Line, Member.Type, Member.Name);

    /// <summary>Type.Member, the type by its short name.</summary>
    public string Name =>
        $"{Member.Type[(Member.Type.LastIndexOf('.', StringComparison.Ordinal) + 1)..]}.{Member.Name}";

    /// <summary>The full type name and the member's kind.</summary>
    public string Detail =>
        Member.Kind switch
        {
            "Method" => "method of " + Member.Type,
            "Property" => "property of " + Member.Type,
            "Event" => "event of " + Member.Type,
            "Field" => "field of " + Member.Type,
            "Indexer" => "indexer of " + Member.Type,
            _ => Member.Type,
        };

    public string Place => $"{Member.Path}:{Member.Line.ToString(CultureInfo.InvariantCulture)}";

    public IReadOnlyList<ScopePill> Scopes => [.. Member.Scopes.Select(scope => new ScopePill(scope))];

    public string Callers =>
        Member.Callers switch
        {
            0 => "no outside caller",
            1 => Member.Later is 1 ? "1 caller, after construction" : "1 caller, constructing",
            _ => $"{Member.Callers} callers, {Member.Later} after construction",
        };

    public bool IsProblem => Member.Level is "problem";
    public bool IsWarn => Member.Level is "warn";
    public bool IsNote => Member.Level is "info";

    /// <summary>Its finding's level in words; empty when its scopes are not reported.</summary>
    public string Level =>
        Member.Level switch
        {
            "problem" => "problem",
            "warn" => "warning",
            "info" => "note",
            _ => "",
        };

    public bool HasLevel => Level.Length > 0;

    /// <summary>Whether the counts are being updated or may be outdated (TASK-0338); empty when they are current.</summary>
    public string Freshness =>
        (Member.Updating, Measuring) switch
        {
            (false, _) => "",
            (_, true) => "updating",
            _ => "may be outdated",
        };

    public bool IsLast => Freshness.Length > 0;

    public string AccessibleName =>
        $"{Name}: {string.Join(", ", Scopes.Select(scope => scope.Words))}; {Callers}"
        + (IsLast ? $" ({Freshness})" : "");
}

/// <summary>A mutation scope as a pill: its short label, and in words what it writes to.</summary>
public sealed record ScopePill(string Scope)
{
    public string Label => Labels.TryGetValue(Scope, out var known) ? known.Label : Scope;
    public string Words => Labels.TryGetValue(Scope, out var known) ? known.Words : Scope;

    private static readonly Dictionary<string, (string Label, string Words)> Labels = new(StringComparer.Ordinal)
    {
        ["FieldWrite"] = ("fields", "writes its type's fields"),
        ["CollectionWrite"] = ("collection", "changes a collection its type holds"),
        ["IO"] = ("files", "writes files (IO)"),
        ["Network"] = ("network", "talks to the network"),
        ["Process"] = ("process", "starts or controls processes"),
        ["Database"] = ("database", "writes to a database"),
    };
}

/// <summary>
/// Side effects (TASK-0283): the C# members that change state, as Roslyn-Backed-MCP's find_type_mutations reported
/// them to the last syncs, the highest level first; a chip per mutation scope shows only its members, Load more the
/// next ones. While the background measurer asks, it says how many files are done and follows them (TASK-0301), and
/// members whose callers are counted again keep their last counts and say so (TASK-0338); what was
/// cut short can be asked again from here. Without answers it says why (turned off, no provider, no sync yet, a failure) and what fixes it; without
/// the provider it offers to enable it (TASK-0291).
/// </summary>
public sealed partial class SideEffectsSection(UiServices services, string projectId)
    : SectionViewModel("Side effects", projectId, ["sync", "findings", "measuring"])
{
    /// <summary>The members shown at first, and added by each Load more.</summary>
    public const int PageSize = 20;

    private bool _taking;
    private string? _scope;

    public ObservableCollection<SideEffectRow> Rows { get; } = [];

    /// <summary>A chip per scope with members; one on shows only its members.</summary>
    public ObservableCollection<FilterChip> Chips { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMeasuring), nameof(HasProgress), nameof(AskLabel))]
    public partial string State { get; private set; } = "";

    /// <summary>The C# files asked about, and how many there are.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial int Files { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    public partial int Total { get; private set; }

    /// <summary>Whether what is missing can be asked for from here.</summary>
    [ObservableProperty]
    public partial bool Askable { get; private set; }

    /// <summary>Why the last Ask now or Stop failed; null when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAskError))]
    public partial string? AskError { get; private set; }

    /// <summary>The background measurer works on the project, or will in its turn.</summary>
    public bool IsMeasuring => State is "measuring";

    /// <summary>Files are asked about; callers counted again are told in words, as their files are all done.</summary>
    public bool HasProgress => IsMeasuring && Files < Total;
    public string AskLabel => State is "failed" ? "Ask again" : "Ask now";
    public bool HasAskError => AskError is { Length: > 0 };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReason))]
    public partial string? Reason { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFix))]
    public partial string? Fix { get; private set; }

    /// <summary>The provider switch the answer offers; null when there is none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEnable), nameof(CanEnable))]
    public partial SideEffectsEnable? Offer { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnable))]
    public partial bool Enabling { get; private set; }

    /// <summary>Why the last switch failed; null when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEnableError))]
    public partial string? EnableError { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial bool More { get; private set; }

    public bool HasReason => Reason is { Length: > 0 };
    public bool HasFix => Fix is { Length: > 0 };
    public bool HasEnable => Offer is not null;
    public bool CanEnable => HasEnable && !Enabling;
    public bool HasEnableError => EnableError is { Length: > 0 };
    public bool HasChips => Chips.Count > 0;
    public bool HasRows => Rows.Count > 0;

    /// <summary>Asked and nothing found: no member changes state.</summary>
    public bool IsEmpty => Rows.Count is 0 && State is "ready" or "partial" or "failed";

    public bool HasSummary => Summary.Length > 0;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        // a reload asks as many as are loaded, so the rows stay
        var answer = await services.Api.SideEffectsAsync(ProjectId!, 0, Math.Max(PageSize, Rows.Count), _scope, token);
        Show(answer, Page(answer));
    }

    private void Show(SideEffectsAnswer answer, IReadOnlyList<SideEffectRow> rows)
    {
        State = answer.State;
        (Files, Total, Askable) = (answer.Files, answer.Total, answer.Askable);
        Reason = answer.Reason;
        Fix = answer.Fix;
        Offer = answer.Enable;
        if (Offer is null)
        {
            EnableError = null;
        }
        var cut = answer.Cut > 0 ? $" · {Shell.Plural(answer.Cut, "type")} listed only in part" : "";
        Summary =
            answer.State is "off" or "unavailable" or "waiting" || (IsMeasuring && answer.Total is 0)
                ? ""
                : $"{Shell.Plural(answer.Types, "type")} asked in {answer.Files} of {Shell.Plural(answer.Total, "C# file")}{cut}";
        More = answer.More;
        _taking = true;
        var present = answer.Scopes.Where(scope => scope.Members > 0).ToArray();
        Lists.Sync(
            Chips,
            present,
            scope => scope.Scope,
            chip => chip.Key,
            scope => new FilterChip(scope.Scope, ChipLabel(scope), scope.Members, Toggled)
            {
                On = scope.Scope == _scope,
            },
            (chip, scope) =>
            {
                chip.Label = ChipLabel(scope);
                chip.Count = scope.Members;
                chip.On = scope.Scope == _scope;
            }
        );
        _taking = false;
        Lists.Sync(Rows, rows);
        foreach (var name in new[] { nameof(HasChips), nameof(HasRows), nameof(IsEmpty), nameof(HasSummary) })
        {
            OnPropertyChanged(name);
        }
    }

    private static SideEffectRow[] Page(SideEffectsAnswer answer) =>
        [.. answer.Rows.Select(row => new SideEffectRow(row, answer.State is "measuring"))];

    private static string ChipLabel(MutationScopeCount scope) =>
        $"{new ScopePill(scope.Scope).Label} {scope.Members.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>One chip at a time: on shows its scope's members, off all of them again.</summary>
    private void Toggled(FilterChip chip)
    {
        if (_taking)
        {
            return;
        }
        _taking = true;
        foreach (var other in Chips.Where(other => other != chip))
        {
            other.On = false;
        }
        _taking = false;
        _scope = chip.On ? chip.Key : null;
        _ = PageAsync(0, Math.Max(PageSize, Rows.Count), replace: true);
    }

    /// <summary>Has the files that wait asked in the background; the section follows it.</summary>
    [RelayCommand]
    private Task AskAsync() => MeasureAsync(start: true);

    /// <summary>Stops asking about this project; the answers so far stay.</summary>
    [RelayCommand]
    private Task StopAsync() => MeasureAsync(start: false);

    private async Task MeasureAsync(bool start)
    {
        AskError = null;
        try
        {
            await services.Api.MeasureAsync(ProjectId!, start, CancellationToken.None);
            await RefreshAsync(force: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            AskError = (start ? "Could not start asking: " : "Could not stop asking: ") + exception.Message;
        }
    }

    /// <summary>
    /// Switches the offered provider on in the global config, once confirmed (it is for every project on the machine),
    /// and reads the side effects again: the next sync, or Ask now, has them asked.
    /// </summary>
    [RelayCommand]
    private async Task EnableAsync()
    {
        if (!CanEnable || Offer is not { } offer)
        {
            return;
        }
        var confirm = new ConfirmDialog
        {
            Title = "Enable Roslyn-Backed-MCP?",
            Message =
                $"• This changes the machine's global configuration, {offer.Config}, so it is enabled for every C# project on this machine.\n"
                + "• The first start downloads its package and loads the solution, which takes a while on a large one.",
            AcceptLabel = "Enable",
        };
        if (!await services.Dialogs.ConfirmAsync(confirm))
        {
            return;
        }
        Enabling = true;
        EnableError = null;
        try
        {
            var answer = await services.Api.SwitchToolAsync(offer.Tool, true, CancellationToken.None);
            services.Toasts.Show(answer.Result.Message);
            await RefreshAsync(force: true);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            EnableError = "Could not enable Roslyn-Backed-MCP: " + exception.Message;
        }
        finally
        {
            Enabling = false;
        }
    }

    /// <summary>The next <see cref="PageSize"/> members, added below the loaded ones.</summary>
    [RelayCommand]
    private Task LoadMoreAsync() => PageAsync(Rows.Count, PageSize, replace: false);

    private async Task PageAsync(int offset, int limit, bool replace)
    {
        try
        {
            var answer = await services.Api.SideEffectsAsync(ProjectId!, offset, limit, _scope, CancellationToken.None);
            var page = Page(answer);
            // by the member: counts updated since may have moved a loaded one onto this page
            var loaded = Rows.Select(row => row.Key).ToHashSet();
            Show(answer, replace ? page : [.. Rows, .. page.Where(row => !loaded.Contains(row.Key))]);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }
}
