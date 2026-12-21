using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Harness.Ui.Services;

/// <summary>A moment that something happened (app.js toast()): a word, and for a failure the server's detail.</summary>
public sealed partial class Toast(string text, string? detail, bool bad) : ObservableObject
{
    public string Text { get; } = text;
    public string? Detail { get; } = detail;
    public bool Bad { get; } = bad;
    public bool HasDetail => Detail is { Length: > 0 };

    /// <summary>The toast's one action (Undo), if any: a button beside the word.</summary>
    public string? ActionLabel { get; init; }

    public IAsyncRelayCommand? Action { get; init; }
    public bool HasAction => Action is not null;

    /// <summary>On its way out: it fades back down for <see cref="ToastService.Exit"/> before it is removed.</summary>
    [ObservableProperty]
    public partial bool Leaving { get; internal set; }
}

/// <summary>
/// The toasts shown at the bottom corner. A success stays briefly (1.6 s), a failure long enough to read its detail
/// (6 s), as app.js's toast() does; then it fades out (0.35 s) and goes.
/// </summary>
public sealed class ToastService(TimeSpan? good = null, TimeSpan? bad = null, TimeSpan? exit = null)
{
    /// <summary>
    /// How long a toast takes to fade out before it is removed (style.css .toast: 0.35 s), unless the service is given
    /// another exit.
    /// </summary>
    public static TimeSpan Exit { get; } = TimeSpan.FromMilliseconds(350);

    private readonly TimeSpan _good = good ?? TimeSpan.FromMilliseconds(1600);
    private readonly TimeSpan _bad = bad ?? TimeSpan.FromSeconds(6);
    private readonly TimeSpan _exit = exit ?? Exit;

    public ObservableCollection<Toast> Items { get; } = [];

    public void Show(string text) => Add(new Toast(text, null, false));

    /// <summary>
    /// A success with one action (Undo): it stays as long as a failure, so the action can be reached, and goes once
    /// the action is taken (which runs once).
    /// </summary>
    public Toast Show(string text, string actionLabel, Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Toast? shown = null;
        var taken = 0;
        shown = new Toast(text, null, false)
        {
            ActionLabel = actionLabel,
            Action = new AsyncRelayCommand(async () =>
            {
                if (Interlocked.Exchange(ref taken, 1) is 1)
                {
                    return;
                }
                Items.Remove(shown!);
                await action();
            }),
        };
        Add(shown, _bad);
        return shown;
    }

    public void Fail(string text, string? detail = null) => Add(new Toast(text, detail, true));

    private void Add(Toast toast, TimeSpan? stay = null)
    {
        Items.Add(toast);
        DispatcherTimer.RunOnce(
            () =>
            {
                toast.Leaving = true;
                DispatcherTimer.RunOnce(() => Items.Remove(toast), _exit);
            },
            stay ?? (toast.Bad ? _bad : _good)
        );
    }
}
