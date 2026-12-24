using CommunityToolkit.Mvvm.ComponentModel;
using Harness.Ui.Api;

namespace Harness.Ui.Services;

/// <summary>
/// A project's sync as the page shows it: why its index is not synced (the server's <see cref="ProjectLive.Stale"/>),
/// whether a sync started here runs, and how the last one ended. One per project for the page's life, shared by the
/// sidebar's rows and the project page, so a change reaches only the bindings and no row is rebuilt.
/// </summary>
public sealed partial class ProjectSync(string projectId) : ObservableObject
{
    /// <summary>No project's (a card that shows no sync).</summary>
    public static ProjectSync None { get; } = new("");

    public string ProjectId { get; } = projectId;

    /// <summary>What the page calls the project (its toasts name it).</summary>
    public string Name { get; private set; } = projectId;

    /// <summary>Why the project is not synced, "" while it is (or its state cannot be read).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Needed), nameof(ShowNotice), nameof(Tip), nameof(Heading))]
    public partial string Reason { get; private set; } = "";

    /// <summary>The project's state in words, with why it cannot be read (the sidebar's state mark).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tip))]
    public partial string Words { get; private set; } = "";

    /// <summary>A sync started from the page runs now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNotice), nameof(Tip), nameof(Heading), nameof(ActionLabel), nameof(CanStart))]
    public partial bool Running { get; internal set; }

    /// <summary>How the last sync started here failed, null when it did not.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError), nameof(ShowNotice), nameof(Heading))]
    public partial string? Error { get; internal set; }

    /// <summary>The end of the failed sync's output.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorDetail))]
    public partial string? ErrorDetail { get; internal set; }

    public bool Needed => Reason.Length > 0;
    public bool HasError => Error is { Length: > 0 };
    public bool HasErrorDetail => HasError && ErrorDetail is { Length: > 0 };
    public bool CanStart => !Running;

    /// <summary>The project page's notice: while it is not synced, while a sync runs, and after one failed.</summary>
    public bool ShowNotice => Needed || Running || HasError;

    public string Heading
    {
        get
        {
            if (Running)
            {
                return "Syncing this project…";
            }
            return HasError ? "The sync failed" : "This project is not synced";
        }
    }

    public string ActionLabel => Running ? "Syncing…" : "Sync now";

    /// <summary>What to do about a failed sync.</summary>
    public static string ErrorFix =>
        "Fix: correct what the output names, then Sync now again; Health lists the recent syncs and the failing checks.";

    /// <summary>The sidebar row's state mark: its words, and why it is not synced.</summary>
    public string Tip
    {
        get
        {
            if (Running)
            {
                return "syncing…";
            }
            return Needed ? $"not synced: {Reason}" : Words;
        }
    }

    /// <summary>Takes the project's newer name and state from the projects list.</summary>
    public void Show(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var live = project.Live;
        Name = project.DisplayName;
        Words = live.Tip;
        Reason = live.State switch
        {
            "ok" => live.Stale ?? "",
            "schema_outdated" => live.Detail ?? "",
            _ => "",
        };
    }
}

/// <summary>
/// Syncing a project from the page (the project page's Sync now, the sidebar's Sync, Health's Sync now): one path,
/// the fix endpoint's sync (POST /api/projects/{id}/fix {"sync":true}, HarnessFix's harness sync). One sync per
/// project runs at a time: asking again while it runs joins the running one. Its end is a toast (a failure with the
/// output), and the project's sections reload through the live update.
/// </summary>
public sealed class ProjectSyncs(HarnessApi api, ToastService toasts, LiveUpdates live)
{
    private readonly Dictionary<string, ProjectSync> _syncs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task> _running = new(StringComparer.Ordinal);

    /// <summary>How many syncs were sent to the server (tests count them).</summary>
    public int Started { get; private set; }

    /// <summary>The project's sync, the same object for the page's life.</summary>
    public ProjectSync For(string projectId)
    {
        if (!_syncs.TryGetValue(projectId, out var sync))
        {
            _syncs[projectId] = sync = new ProjectSync(projectId);
        }
        return sync;
    }

    /// <summary>Takes the projects list's newer state.</summary>
    public void Show(IEnumerable<ProjectInfo> projects)
    {
        ArgumentNullException.ThrowIfNull(projects);
        foreach (var project in projects)
        {
            For(project.Id).Show(project);
        }
    }

    /// <summary>
    /// Syncs the project, or joins its sync already running; <paramref name="writer"/> is the section that asked, which
    /// reloads with the others.
    /// </summary>
    public Task SyncAsync(string projectId, ILiveSection? writer = null)
    {
        var sync = For(projectId);
        if (_running.TryGetValue(projectId, out var running))
        {
            toasts.Show($"{sync.Name} is already syncing");
            return running;
        }
        var task = RunAsync(sync, writer);
        if (!task.IsCompleted)
        {
            _running[projectId] = task;
        }
        return task;
    }

    /// <summary>The last lines of a sync's output, for the notice (the toast has the whole tail).</summary>
    private static string? Tail(string? output)
    {
        if (output is not { Length: > 0 })
        {
            return null;
        }
        var lines = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\n", lines.TakeLast(6));
    }

    private async Task RunAsync(ProjectSync sync, ILiveSection? writer)
    {
        var name = sync.Name;
        sync.Running = true;
        sync.Error = null;
        sync.ErrorDetail = null;
        Started++;
        toasts.Show($"Syncing {name}…");
        try
        {
            var result = await api.FixAsync(sync.ProjectId, new FixRequest { Sync = true }, CancellationToken.None);
            if (result.Ok)
            {
                toasts.Show($"Synced {name}");
            }
            else
            {
                sync.Error = result.Message ?? "harness sync failed";
                sync.ErrorDetail = Tail(result.Output);
                toasts.Fail(sync.Error, result.Output);
            }
        }
        catch (Exception exception) when (exception is HarnessApiException or HttpRequestException)
        {
            sync.Error = "harness sync failed: " + exception.Message;
            toasts.Fail(sync.Error);
        }
        finally
        {
            sync.Running = false;
            _running.Remove(sync.ProjectId);
        }
        // a sync may change anything of the project's index (findings, the summary, Health's syncs): every kind of
        // it, as Health's fix did, but no other project's sections; the projects list follows (the notice, the marks)
        live.Refresh(sync.ProjectId, LiveKinds.All, writer);
    }
}
