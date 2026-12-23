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
public sealed record SideEffectRow(MutatingMemberRow Member)
{
    /// <summary>Equal when the member reads the same, so a reload keeps the row.</summary>
    public bool Equals(SideEffectRow? other) =>
        other is not null && Lists.Same(Member, other.Member, UiJsonContext.Default.MutatingMemberRow);

    public override int GetHashCode() => HashCode.Combine(Member.Path, Member.Line, Member.Name);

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
    public string AccessibleName => $"{Name}: {string.Join(", ", Scopes.Select(scope => scope.Words))}; {Callers}";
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
/// next ones. Without answers it says why (turned off, no provider, no sync yet, a failure) and what fixes it.
/// </summary>
public sealed partial class SideEffectsSection(UiServices services, string projectId)
    : SectionViewModel("Side effects", projectId, ["sync", "findings"])
{
    /// <summary>The members shown at first, and added by each Load more.</summary>
    public const int PageSize = 20;

    private bool _taking;
    private string? _scope;

    public ObservableCollection<SideEffectRow> Rows { get; } = [];

    /// <summary>A chip per scope with members; one on shows only its members.</summary>
    public ObservableCollection<FilterChip> Chips { get; } = [];

    [ObservableProperty]
    public partial string State { get; private set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReason))]
    public partial string? Reason { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFix))]
    public partial string? Fix { get; private set; }

    [ObservableProperty]
    public partial string Summary { get; private set; } = "";

    [ObservableProperty]
    public partial bool More { get; private set; }

    public bool HasReason => Reason is { Length: > 0 };
    public bool HasFix => Fix is { Length: > 0 };
    public bool HasChips => Chips.Count > 0;
    public bool HasRows => Rows.Count > 0;

    /// <summary>Asked and nothing found: no member changes state.</summary>
    public bool IsEmpty => Rows.Count is 0 && State is "ready" or "partial" or "failed";

    public bool HasSummary => Summary.Length > 0;

    protected override async Task LoadCoreAsync(CancellationToken token)
    {
        // a reload asks as many as are loaded, so the rows stay
        var answer = await services.Api.SideEffectsAsync(ProjectId!, 0, Math.Max(PageSize, Rows.Count), _scope, token);
        Show(answer, [.. answer.Rows.Select(row => new SideEffectRow(row))]);
    }

    private void Show(SideEffectsAnswer answer, IReadOnlyList<SideEffectRow> rows)
    {
        State = answer.State;
        Reason = answer.Reason;
        Fix = answer.Fix;
        var cut = answer.Cut > 0 ? $" · {Shell.Plural(answer.Cut, "type")} listed only in part" : "";
        Summary = answer.State is "off" or "unavailable" or "waiting"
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

    /// <summary>The next <see cref="PageSize"/> members, added below the loaded ones.</summary>
    [RelayCommand]
    private Task LoadMoreAsync() => PageAsync(Rows.Count, PageSize, replace: false);

    private async Task PageAsync(int offset, int limit, bool replace)
    {
        try
        {
            var answer = await services.Api.SideEffectsAsync(ProjectId!, offset, limit, _scope, CancellationToken.None);
            var page = answer.Rows.Select(row => new SideEffectRow(row));
            Show(answer, replace ? [.. page] : [.. Rows, .. page.Where(row => !Rows.Contains(row))]);
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            services.Toasts.Fail(exception.Message);
        }
    }
}
