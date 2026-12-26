using Harness.Ui.Api;

namespace Harness.Ui.Services;

/// <summary>A project's tasks and blueprints, as a task's dialog reads them.</summary>
public sealed record TaskPlan(IReadOnlyList<TaskSummary> Tasks, IReadOnlyList<BlueprintInfo> Blueprints);

/// <summary>
/// What a task's dialog reads, kept for a short while (TASK-0019): a project's tasks and blueprints and a task's agent
/// sessions. Pointing at a card for a moment fetches them ahead (<see cref="Prefetch"/>), so the dialog a click opens
/// finds them already there; a prefetch nobody used is cancelled when the pointer leaves. What is kept is reused for
/// <see cref="Fresh"/>, for a few projects and tasks only, and dropped at once when a live change touches it.
/// </summary>
public sealed class TaskDetails : IDisposable
{
    /// <summary>How long what was read is reused.</summary>
    public static TimeSpan Fresh { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many projects' plans and tasks' sessions are kept.</summary>
    public const int Plans = 4;

    public const int SessionLists = 24;

    private readonly HarnessApi _api;
    private readonly LiveUpdates _live;
    private readonly Kept<TaskPlan> _plans;
    private readonly Kept<TaskSessions> _sessions;

    public TaskDetails(HarnessApi api, LiveUpdates live, Func<DateTime>? now = null)
    {
        _api = api;
        _live = live;
        now ??= () => DateTime.UtcNow;
        _plans = new Kept<TaskPlan>(Plans, now);
        _sessions = new Kept<TaskSessions>(SessionLists, now);
        _live.Applied += Changed;
    }

    /// <summary>How many reads went to the server (tests).</summary>
    public int Reads { get; private set; }

    /// <summary>The project's tasks and blueprints: kept ones while fresh, else read now.</summary>
    public Task<TaskPlan> PlanAsync(string projectId) =>
        _plans.Get(projectId, PlanFetch(projectId), prefetch: false).Task;

    /// <summary>The task's agent sessions: kept ones while fresh, else read now.</summary>
    public Task<TaskSessions> SessionsAsync(string projectId, string taskId) =>
        _sessions.Get(SessionKey(projectId, taskId), SessionsFetch(projectId, taskId), prefetch: false).Task;

    /// <summary>
    /// Starts reading what <paramref name="taskId"/>'s dialog will need (without the project's tasks when
    /// <paramref name="plan"/> is false: the page has them). Disposing the handle cancels what is still
    /// being read and nobody else waits for; what has been read stays kept.
    /// </summary>
    public IDisposable Prefetch(string projectId, string taskId, bool plan = true)
    {
        var tasks = plan ? _plans.Get(projectId, PlanFetch(projectId), prefetch: true) : null;
        var sessions = _sessions.Get(SessionKey(projectId, taskId), SessionsFetch(projectId, taskId), prefetch: true);
        return new Hold(() =>
        {
            if (tasks is not null)
            {
                _plans.Release(projectId, tasks);
            }
            _sessions.Release(SessionKey(projectId, taskId), sessions);
        });
    }

    /// <summary>Whether the project's plan is kept (read, or being read).</summary>
    public bool HasPlan(string projectId) => _plans.Has(projectId);

    /// <summary>Whether the task's sessions are kept (read, or being read).</summary>
    public bool HasSessions(string projectId, string taskId) => _sessions.Has(SessionKey(projectId, taskId));

    public void Dispose()
    {
        _live.Applied -= Changed;
        _plans.Clear();
        _sessions.Clear();
    }

    private Func<CancellationToken, Task<TaskPlan>> PlanFetch(string projectId) =>
        async token =>
        {
            Reads++;
            var blueprints = _api.BlueprintsAsync(projectId, token);
            var tasks = await _api.TasksAsync(projectId, token);
            return new TaskPlan(tasks.Tasks, (await blueprints).Blueprints);
        };

    private Func<CancellationToken, Task<TaskSessions>> SessionsFetch(string projectId, string taskId) =>
        token =>
        {
            Reads++;
            return _api.TaskSessionsAsync(projectId, taskId, token);
        };

    private static string SessionKey(string projectId, string taskId) => projectId + "\u0001" + taskId;

    // a change to a project's tasks drops its plan and its tasks' sessions; its agents' activity drops the sessions
    private void Changed(object? sender, LiveAppliedEventArgs e)
    {
        var change = e.Change;
        if (change.All)
        {
            _plans.Clear();
            _sessions.Clear();
            return;
        }
        foreach (var (project, kinds) in change.Kinds)
        {
            var tasks = kinds.Any(k => k is "all" or "tasks");
            if (tasks)
            {
                _plans.Remove(project);
            }
            if (tasks || kinds.Contains("activity"))
            {
                _sessions.RemoveWhere(key => key.StartsWith(project + "\u0001", StringComparison.Ordinal));
            }
        }
    }

    private sealed class Hold(Action release) : IDisposable
    {
        private Action? _release = release;

        public void Dispose()
        {
            _release?.Invoke();
            _release = null;
        }
    }

    /// <summary>One read, kept: who waits for it, so a prefetch nobody else waits for can be cancelled.</summary>
    private sealed class Entry<T>
    {
        public Entry(Func<CancellationToken, Task<T>> fetch, DateTime at)
        {
            At = at;
            Task = fetch(Cancel.Token);
        }

        public Task<T> Task { get; }

        /// <summary>Cancels the read while it runs; disposed once it is done.</summary>
        public CancellationTokenSource Cancel { get; } = new();

        public DateTime At { get; }

        /// <summary>Prefetches still waiting for it.</summary>
        public int Prefetches { get; set; }

        /// <summary>A dialog waits for it: it is never cancelled.</summary>
        public bool Used { get; set; }
    }

    private sealed class Kept<T>(int capacity, Func<DateTime> now)
    {
        private readonly Dictionary<string, Entry<T>> _entries = new(StringComparer.Ordinal);

        public bool Has(string key) => _entries.ContainsKey(key);

        /// <summary>The kept read while fresh, else a new one: waited for by a prefetch (counted) or by a dialog (never cancelled).</summary>
        public Entry<T> Get(string key, Func<CancellationToken, Task<T>> fetch, bool prefetch)
        {
            if (!_entries.TryGetValue(key, out var entry) || now() - entry.At >= Fresh)
            {
                _entries.Remove(key);
                entry = new Entry<T>(fetch, now());
                _entries[key] = entry;
                _ = SettleAsync(key, entry);
                while (_entries.Count > capacity)
                {
                    _entries.Remove(_entries.MinBy(e => e.Value.At).Key);
                }
            }
            if (prefetch)
            {
                entry.Prefetches++;
            }
            else
            {
                entry.Used = true;
            }
            return entry;
        }

        // a failed or cancelled read is not kept: the dialog shows the error, the next open reads again
        private async Task SettleAsync(string key, Entry<T> entry)
        {
            await ((Task)entry.Task).ConfigureAwait(
                ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext
            );
            entry.Cancel.Dispose();
            if (!entry.Task.IsCompletedSuccessfully && _entries.TryGetValue(key, out var current) && current == entry)
            {
                _entries.Remove(key);
            }
        }

        /// <summary>A prefetch no longer waits: cancelled if it is still being read and nothing else waits for it.</summary>
        public void Release(string key, Entry<T> entry)
        {
            entry.Prefetches--;
            if (entry.Prefetches <= 0 && !entry.Used && !entry.Task.IsCompleted)
            {
                entry.Cancel.Cancel();
                if (_entries.TryGetValue(key, out var current) && current == entry)
                {
                    _entries.Remove(key);
                }
            }
        }

        public void Remove(string key) => _entries.Remove(key);

        public void RemoveWhere(Func<string, bool> match)
        {
            foreach (var key in _entries.Keys.Where(match).ToArray())
            {
                _entries.Remove(key);
            }
        }

        public void Clear() => _entries.Clear();
    }
}
