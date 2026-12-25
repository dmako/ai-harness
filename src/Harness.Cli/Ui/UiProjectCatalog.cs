using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Harness.Core.Web;
using Harness.Infrastructure.Projects;
using Harness.Infrastructure.Workspaces;

namespace Harness.Cli.Ui;

/// <summary>
/// The registered projects with their live state. Each is inspected on its own, side by side with the others and
/// shared by the requests that need it, so a request that is cancelled takes nothing from the next one (TASK-0294).
/// The list waits <see cref="Patience"/> at most: a project still being read then is answered as it was last seen
/// (state "checking" the first time) and named by <see cref="Drain"/> once its state is there.
/// </summary>
internal sealed class UiProjectCatalog(ProjectLifecycle lifecycle)
{
    internal const string Checking = "checking";

    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(2);

    /// <summary>One inspection of a project; guarded by the catalog's gate.</summary>
    private sealed class Run(JsonObject project)
    {
        internal JsonObject Project { get; set; } = project;
        internal int Generation { get; set; }
        internal Task<JsonObject> Task { get; set; } = null!;
        internal JsonObject? Answer { get; set; }

        /// <summary>What a list that did not wait for it answered instead.</summary>
        internal JsonObject? Instead { get; set; }
    }

    private sealed class Entry
    {
        internal Run? Current { get; set; }
        internal Run? Next { get; set; }
        internal JsonObject? Answer { get; set; }
        internal string Stamp { get; set; } = "";
        internal int Generation { get; set; }
        internal DateTimeOffset At { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private int _generation;

    /// <summary>codebase-memory's setting, shared by the projects.</summary>
    internal UiAutoIndex AutoIndex { get; init; } = new();

    /// <summary>
    /// How long the list waits for its slowest project; one it gave up on is not waited for again until it answers.
    /// </summary>
    internal TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Reads a registered project's live state (tests replace it).</summary>
    internal Func<JsonObject, Task<JsonObject>>? Inspect { get; init; }

    /// <summary>After a change: the next request inspects again, whatever is kept or running.</summary>
    public void Forget()
    {
        lock (_gate)
        {
            _generation++;
        }
    }

    /// <summary>
    /// The projects whose live state differs from what the list answered, for a reason no database or registry change
    /// tells: a slow project's inspection ended, or a machine-wide setting was read.
    /// </summary>
    internal IReadOnlyList<string> Drain()
    {
        lock (_gate)
        {
            _changed.UnionWith(AutoIndex.Drain());
            string[] changed = [.. _changed.Where(_entries.ContainsKey)];
            _changed.Clear();
            return changed;
        }
    }

    /// <summary>
    /// The registered projects with their state. With <paramref name="wait"/> false the answer comes at once, each
    /// state as it was last seen: a page's first look, whose next list waits as any other for the inspections this one
    /// started.
    /// </summary>
    public async Task<IReadOnlyList<JsonObject>> ListAsync(CancellationToken token, bool wait = true)
    {
        var projects = Registered();
        var runs = projects.Select(Refresh).ToArray();
        try
        {
            if (wait)
            {
                await Task.WhenAll(Awaited(runs)).WaitAsync(Patience, token);
            }
        }
        catch (TimeoutException)
        { /* The slow ones follow as changes. */
        }

        lock (_gate)
        {
            var ids = projects.Select(p => Text(p, "id")).ToHashSet(StringComparer.Ordinal);
            foreach (var id in _entries.Keys.Where(id => !ids.Contains(id)).ToArray())
            {
                _entries.Remove(id);
            }

            List<JsonObject> answers = [];
            foreach (var (project, run) in projects.Zip(runs))
            {
                var answer = run.Answer ?? _entries.GetValueOrDefault(Text(project, "id"))?.Answer ?? Unread(project);
                if (wait && run.Answer is null)
                {
                    run.Instead = answer;
                }

                answers.Add((JsonObject)answer.DeepClone());
            }

            return answers;
        }
    }

    private Task<JsonObject>[] Awaited(IEnumerable<Run> runs)
    {
        lock (_gate)
        {
            return
            [
                .. runs.Where(run =>
                        _entries.GetValueOrDefault(Text(run.Project, "id"))?.Current
                            is not { Answer: null, Instead: not null }
                    )
                    .Select(run => run.Task),
            ];
        }
    }

    public async Task<JsonObject> FindAsync(string id, CancellationToken token)
    {
        var project =
            Registered().FirstOrDefault(p => Text(p, "id") == id)
            ?? throw new UiRequestException(404, id + ": project not registered");
        return (JsonObject)(await Refresh(project).Task.WaitAsync(token)).DeepClone();
    }

    internal JsonObject[] Registered() =>
        lifecycle.Registry.Load()["projects"]!.AsArray().OfType<JsonObject>().ToArray();

    /// <summary>
    /// The project's inspection: the running one while nothing changed since it started, else a new one, started once
    /// the running one ended, so a project on a hanging drive never holds more than one thread.
    /// </summary>
    private Run Refresh(JsonObject project)
    {
        lock (_gate)
        {
            var id = Text(project, "id");
            if (!_entries.TryGetValue(id, out var entry))
            {
                _entries[id] = entry = new();
            }

            if (entry.Next is { } next)
            {
                next.Project = project;
                return next;
            }

            var run = new Run(project);
            if (entry.Current is not { Answer: null } current)
            {
                Begin(entry, run);
                run.Task = Task.Run(() => RunAsync(entry, run));
                return run;
            }

            if (current.Generation == _generation && JsonNode.DeepEquals(current.Project, project))
            {
                return current;
            }

            entry.Next = run;
            run.Task = AfterAsync(entry, current, run);
            return run;
        }
    }

    private void Begin(Entry entry, Run run)
    {
        entry.Current = run;
        entry.Next = null;
        run.Generation = _generation;
    }

    private async Task<JsonObject> AfterAsync(Entry entry, Run previous, Run run)
    {
        await previous.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        lock (_gate)
        {
            Begin(entry, run);
        }

        return await RunAsync(entry, run);
    }

    // Never throws: a project that cannot be inspected says so itself.
    private async Task<JsonObject> RunAsync(Entry entry, Run run)
    {
        JsonObject answer;
        var stamp = "";
        try
        {
            stamp = Stamp(run.Project);
            answer = Kept(entry, run, stamp) ?? await InspectAsync(run.Project);
        }
        catch (Exception exception)
        {
            answer = Copy(run.Project, ProjectOverview.Unread("error", exception.Message));
        }

        lock (_gate)
        {
            if (!ReferenceEquals(entry.Answer, answer))
            {
                entry.Answer = answer;
                entry.Stamp = stamp;
                entry.Generation = run.Generation;
                entry.At = DateTimeOffset.UtcNow;
            }

            run.Answer = answer;
            if (run.Instead is { } instead && !JsonNode.DeepEquals(instead, answer))
            {
                _changed.Add(Text(run.Project, "id"));
            }
        }

        return answer;
    }

    private JsonObject? Kept(Entry entry, Run run, string stamp)
    {
        lock (_gate)
        {
            return entry.Stamp == stamp
                && entry.Generation == run.Generation
                && DateTimeOffset.UtcNow - entry.At < Lifetime
                ? entry.Answer
                : null;
        }
    }

    /// <summary>Changes with everything the project's live state is read from that is cheap to look at.</summary>
    private string Stamp(JsonObject project)
    {
        StringBuilder stamp = new(project.ToJsonString());
        stamp.Append(CultureInfo.InvariantCulture, $"|{AutoIndex.Version}");
        var database =
            Text(project, "db_path") is { Length: > 0 } path
                ? path
                : Path.Combine(Text(project, "root"), ".harness", "harness.db");
        var directory = Path.GetDirectoryName(Path.GetFullPath(lifecycle.GlobalConfigurationPath))!;
        foreach (var name in new[] { Path.Combine(directory, "workspaces.json"), database, database + "-wal" })
        {
            var file = new FileInfo(name);
            stamp.Append(
                CultureInfo.InvariantCulture,
                $"|{(file.Exists ? file.LastWriteTimeUtc.Ticks : 0)}:{(file.Exists ? file.Length : 0)}"
            );
        }

        return stamp.ToString();
    }

    private async Task<JsonObject> InspectAsync(JsonObject project)
    {
        if (Inspect is not null)
        {
            return Copy(project, await Inspect(project));
        }

        var id = Text(project, "id");
        var live = await ProjectOverview.InspectAsync(
            lifecycle,
            project,
            (provider, _) => Task.FromResult(AutoIndex.Known(provider, id)),
            CancellationToken.None
        );
        if (Directory.Exists(Text(project, "root")))
        {
            var clientChecks = UiReadService.ClientChecks(Text(project, "root"), _ => "");
            live["checks_warned"] =
                live["checks_warned"]!.GetValue<int>() + clientChecks.Count(c => c.Level is "warn");
            live["checks_failed"] =
                live["checks_failed"]!.GetValue<int>() + clientChecks.Count(c => c.Level is "fail");
        }

        var copy = Copy(project, live);
        var names = new WorkspaceStore(lifecycle.GlobalConfigurationPath, lifecycle.Registry)
            .Load()
            .Where(w => w.Members.Contains(id, StringComparer.Ordinal))
            .Select(w => w.Name)
            .ToArray();
        if (names.Length > 0)
        {
            copy["workspaces"] = UiJson.Node(names);
        }

        return copy;
    }

    private static JsonObject Unread(JsonObject project) =>
        Copy(project, ProjectOverview.Unread(Checking, "still being read; its state shows here once it is"));

    private static JsonObject Copy(JsonObject project, JsonObject live)
    {
        var copy = (JsonObject)project.DeepClone();
        copy["live"] = live;
        return copy;
    }

    public static string Text(JsonNode node, string key) => node[key]?.GetValue<string>() ?? "";

    public static string Display(JsonNode project) =>
        project["title"]?.GetValue<string>() is { Length: > 0 } title
            ? title
            : WorkspaceStore.ShortName(project.AsObject());
}
