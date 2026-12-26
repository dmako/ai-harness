using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Harness.Ui.ViewModels;

/// <summary>The windows the reports and trends can cover, and the one used when none (or another) is kept.</summary>
public static class ReportWindow
{
    public const int Default = 30;

    public static readonly IReadOnlyList<Choice> Choices =
    [
        new("7", "7 days"),
        new("30", "30 days"),
        new("90", "90 days"),
    ];

    public static bool Offered(int days) => Choices.Any(c => c.Value == days.ToString(CultureInfo.InvariantCulture));

    /// <summary>The kept window: <paramref name="stored"/> when the picker offers it, else <see cref="Default"/>.</summary>
    public static int Days(string? stored) =>
        int.TryParse(stored, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && Offered(days)
            ? days
            : Default;

    public static Choice Choice(int days) => Choices.First(c => c.Value == days.ToString(CultureInfo.InvariantCulture));

    /// <summary>The words a window-based figure carries: "over 30 days".</summary>
    public static string Over(int days) => $"over {days.ToString(CultureInfo.InvariantCulture)} days";
}

/// <summary>
/// A page's window picker: shows the kept window, keeps a new choice (the "days" preference) and reloads what its page
/// shows from the report, whichever page changed it.
/// </summary>
public sealed partial class WindowPicker : ObservableObject, IDisposable
{
    private readonly UiHostContext _host;
    private readonly Action _reload;

    public WindowPicker(UiHostContext host, Action reload)
    {
        _host = host;
        _reload = reload;
        Selected = ReportWindow.Choice(host.Days);
        host.DaysChanged += OnDaysChanged;
    }

    public static IReadOnlyList<Choice> Choices => ReportWindow.Choices;

    [ObservableProperty]
    public partial Choice Selected { get; set; }

    public void Dispose() => _host.DaysChanged -= OnDaysChanged;

    partial void OnSelectedChanged(Choice value)
    {
        if (value is not null)
        {
            _host.SetDays(int.Parse(value.Value, CultureInfo.InvariantCulture));
        }
    }

    private void OnDaysChanged(object? sender, EventArgs e)
    {
        Selected = ReportWindow.Choice(_host.Days);
        _reload();
    }
}
