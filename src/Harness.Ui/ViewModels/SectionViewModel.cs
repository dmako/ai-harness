using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.Api;
using Harness.Ui.Services;

namespace Harness.Ui.ViewModels;

/// <summary>
/// A part of a page that loads on its own (app.js mount()): a loading state the first time, its content kept while it
/// reloads, and its own error with Retry; nothing on the page waits for it. It follows live updates for its project
/// and kinds while registered (<see cref="Follow"/>). Subclasses load in <see cref="LoadCoreAsync"/> and are shown by
/// the DataTemplate of their type inside a SectionView.
/// </summary>
public abstract partial class SectionViewModel : ObservableObject, ILiveSection, IDisposable
{
    private IDisposable? _registration;
    private int _sequence;

    protected SectionViewModel(string title, string? projectId = null, IReadOnlyList<string>? kinds = null)
    {
        Title = title;
        ProjectId = projectId;
        Kinds = kinds ?? [];
    }

    public string Title { get; }

    /// <summary>A line under the title saying what the section shows (style.css .section .hint).</summary>
    public string? Hint { get; init; }

    public string? ProjectId { get; }
    public IReadOnlyList<string> Kinds { get; }
    public virtual bool AnyProject => false;

    /// <summary>Loading for the first time: the content is not there yet.</summary>
    [ObservableProperty]
    public partial bool Loading { get; private set; }

    /// <summary>Loading again with the content still shown.</summary>
    [ObservableProperty]
    public partial bool Refreshing { get; private set; }

    /// <summary>
    /// The content dims only once a reload has taken <see cref="DimDelay"/> (app.js mount: 150 ms), so a quick one
    /// does not flicker.
    /// </summary>
    [ObservableProperty]
    public partial bool Dimmed { get; private set; }

    /// <summary>
    /// Whether a reload that changed what the section shows glows it once (app.js put: .msec.flash). Only small summary
    /// sections opt in: in a long list (a Board, a task list) any reload changes some text, an age at least, and the
    /// glow over the whole list reads as noise.
    /// </summary>
    public virtual bool GlowsOnChange => false;

    /// <summary>How long a reload runs before its content dims (150 ms, as app.js's busy class waited).</summary>
    public static TimeSpan DimDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    [ObservableProperty]
    public partial bool HasContent { get; private set; }

    public bool HasHint => Hint is { Length: > 0 };

    /// <summary>Follows <paramref name="live"/> until disposed.</summary>
    public void Follow(LiveUpdates live)
    {
        ArgumentNullException.ThrowIfNull(live);
        _registration?.Dispose();
        _registration = live.Register(this);
    }

    private int _holds;
    private bool? _missed;

    /// <summary>
    /// Whether the section is on a page kept hidden for a quick return (KeptContent, TASK-0018): a reload asked for
    /// meanwhile waits until it is shown again, so a hidden Board does not rebuild its cards for every live change.
    /// </summary>
    public bool Held => _holds > 0;

    /// <summary>The section is hidden: reloads wait (holds nest, a page and the view inside it).</summary>
    public void Hold()
    {
        if (_holds++ is 0)
        {
            Paused();
        }
    }

    /// <summary>The section is shown again: the reload it missed while hidden, if any, runs once now.</summary>
    public void Release()
    {
        if (_holds is 0 || --_holds > 0)
        {
            return;
        }
        Resumed();
        if (_missed is not { } force)
        {
            return;
        }
        _missed = null;
        _ = RefreshAsync(force);
    }

    /// <summary>Hidden from now on: a section whose requests are costly ends them here.</summary>
    protected virtual void Paused() { }

    /// <summary>Shown again: a section that ended something in <see cref="Paused"/> takes it up again.</summary>
    protected virtual void Resumed() { }

    /// <summary>What ends the load of a section that stops loading while hidden; a load it ended changes nothing.</summary>
    protected virtual CancellationToken LoadToken() => CancellationToken.None;

    /// <summary>Shown before its load may start: the loading line stands in until then.</summary>
    public void Expect() => Loading = !HasContent;

    /// <summary>Loads; a newer load wins over an older one still running, and a failure is shown, not thrown.</summary>
    public async Task RefreshAsync(bool force)
    {
        if (Held && HasContent)
        {
            _missed = force || _missed is true;
            return;
        }
        var sequence = ++_sequence;
        Loading = !HasContent;
        Refreshing = HasContent;
        if (Refreshing)
        {
            _ = DimLaterAsync(sequence);
        }
        var token = LoadToken();
        try
        {
            await LoadCoreAsync(token);
            if (sequence == _sequence)
            {
                Error = null;
                HasContent = true;
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            if (sequence == _sequence)
            {
                Error = exception.Message;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { /* Left before it was read: read when shown again. */
        }
        finally
        {
            if (sequence == _sequence)
            {
                Loading = false;
                Refreshing = false;
                Dimmed = false;
            }
        }
    }

    public Task LoadAsync() => RefreshAsync(force: true);

    private async Task DimLaterAsync(int sequence)
    {
        await Task.Delay(DimDelay);
        if (sequence == _sequence && Refreshing)
        {
            Dimmed = true;
        }
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Stops following live updates; a subclass releases what it holds and calls this.</summary>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _registration?.Dispose();
            _registration = null;
        }
    }

    protected abstract Task LoadCoreAsync(CancellationToken token);

    [RelayCommand]
    private Task RetryAsync() => RefreshAsync(force: true);
}
