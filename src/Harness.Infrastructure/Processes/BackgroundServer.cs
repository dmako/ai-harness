using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes.Shared;

namespace Harness.Infrastructure.Processes;

/// <summary>
/// The files of one background server, kept by <paramref name="name"/> in <paramref name="directory"/>: the lock only
/// the running server holds (&lt;name&gt;.lock), the record it writes of itself (&lt;name&gt;.json), a request to stop
/// (&lt;name&gt;.stop), its error log (&lt;name&gt;.log) and the lock that lets one command at a time start or stop it
/// (&lt;name&gt;.command.lock). The system releases a lock with its process, so a record left by a crash or a restart of
/// the computer is known as stale whatever process has its id now.
/// </summary>
public sealed class BackgroundServerFiles(string directory, string name)
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    public string Directory { get; } = Path.GetFullPath(directory);

    public string Lock => Path.Combine(Directory, name + ".lock");

    public string Record => Path.Combine(Directory, name + ".json");

    public string Stop => Path.Combine(Directory, name + ".stop");

    public string Log => Path.Combine(Directory, name + ".log");

    private string CommandLock => Path.Combine(Directory, name + ".command.lock");

    /// <summary>Whether a background server holds its lock.</summary>
    public bool IsRunning() => IsHeld(Lock);

    /// <summary>Whether a process holds the lock <paramref name="path"/>.</summary>
    internal static bool IsHeld(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        using var held = TryLock(path);
        return held is null;
    }

    /// <summary>Waits until no server holds the lock; false when one still does after <paramref name="limit"/>.</summary>
    public async Task<bool> WaitStoppedAsync(TimeSpan limit, CancellationToken token)
    {
        var since = Stopwatch.GetTimestamp();
        while (IsRunning())
        {
            if (Stopwatch.GetElapsedTime(since) >= limit)
            {
                return false;
            }

            await Task.Delay(Pause, token).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Waits for the right to start or stop this server, held until disposed; null when another command still has it
    /// after <paramref name="limit"/>.
    /// </summary>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The caller owns the lock it is given."
    )]
    public async Task<IDisposable?> LockCommandAsync(TimeSpan limit, CancellationToken token)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var since = Stopwatch.GetTimestamp();
        while (true)
        {
            if (TryLock(CommandLock) is { } held)
            {
                return held;
            }

            if (Stopwatch.GetElapsedTime(since) >= limit)
            {
                return null;
            }

            await Task.Delay(Pause, token).ConfigureAwait(false);
        }
    }

    /// <summary>The server's record; null when there is none or it cannot be read.</summary>
    public BackgroundServerRecord? Read()
    {
        try
        {
            return File.Exists(Record) ? BackgroundServerRecord.FromJson(JsonNode.Parse(ReadShared(Record))) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Asks the server <paramref name="instance"/> names to stop; another one ignores it.</summary>
    public void RequestStop(string instance) => SharedServerFiles.WriteAtomically(Stop, instance);

    /// <summary>Removes the record and any request to stop: only while no server runs.</summary>
    public void Clear()
    {
        Delete(Record);
        Delete(Stop);
    }

    /// <summary>The log's last lines that are not blank.</summary>
    public IReadOnlyList<string> LastLines(int count = 20)
    {
        try
        {
            if (!File.Exists(Log))
            {
                return [];
            }

            var lines = ReadShared(Log).Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0);
            return [.. lines.TakeLast(count)];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static FileStream? TryLock(string path)
    {
        try
        {
            return new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error) when (error is not (DirectoryNotFoundException or PathTooLongException))
        {
            return null;
        }
    }

    internal static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // the next command finds it stale
        }
    }

    internal static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>
/// A background server as it recorded itself. <see cref="ProcessStart"/> tells its process from a later one with the
/// same id; <see cref="Instance"/> names this run, chosen by whoever started it.
/// </summary>
public sealed record BackgroundServerRecord(
    int Pid,
    string ProcessStart,
    string Instance,
    string Version,
    bool Listening
)
{
    public JsonObject ToJson() =>
        new()
        {
            ["pid"] = Pid,
            ["process_start"] = ProcessStart,
            ["instance"] = Instance,
            ["version"] = Version,
            ["listening"] = Listening,
        };

    /// <summary>Reads what it knows of a record, one of another harness version included.</summary>
    public static BackgroundServerRecord? FromJson(JsonNode? node)
    {
        if (node is not JsonObject json)
        {
            return null;
        }

        var pid = json["pid"] is JsonValue number && number.TryGetValue<int>(out var id) ? id : 0;
        var listening = json["listening"] is JsonValue flag && flag.TryGetValue<bool>(out var value) && value;
        return new(pid, Text(json, "process_start"), Text(json, "instance"), Text(json, "version"), listening);
    }

    /// <summary>
    /// The recorded process while it is still that process: null when it has ended or its id is another one's now. The
    /// caller disposes it.
    /// </summary>
    public Process? Find()
    {
        if (Pid <= 0 || ProcessStart.Length is 0)
        {
            return null;
        }

        Process? process = null;
        try
        {
            process = Process.GetProcessById(Pid);
            if (!process.HasExited && string.Equals(StartOf(process), ProcessStart, StringComparison.Ordinal))
            {
                return process;
            }
        }
        catch (Exception error)
            when (error
                    is ArgumentException
                        or InvalidOperationException
                        or System.ComponentModel.Win32Exception
                        or IOException
                        or UnauthorizedAccessException
            )
        {
            // gone, or not this user's: not the recorded one
        }

        process?.Dispose();
        return null;
    }

    /// <summary>
    /// When a process started, in a form every process reads alike: on Linux the clock ticks since boot from
    /// /proc (a date computed from them moves when the clock is set), else its start time.
    /// </summary>
    public static string StartOf(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsLinux())
        {
            return process.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture);
        }

        // "pid (comm) state ppid ...": starttime is the 20th field after the name, which may hold spaces
        var stat = File.ReadAllText($"/proc/{process.Id.ToString(CultureInfo.InvariantCulture)}/stat");
        return stat[(stat.LastIndexOf(')', StringComparison.Ordinal) + 2)..].Split(' ')[19];
    }

    private static string Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
}

/// <summary>What a background server holds while it runs: its lock and its record.</summary>
public sealed class BackgroundServerRun : IDisposable
{
    private readonly BackgroundServerFiles _files;
    private readonly FileStream _lock;
    private BackgroundServerRecord _record;

    private BackgroundServerRun(BackgroundServerFiles files, FileStream held, BackgroundServerRecord record)
    {
        _files = files;
        _lock = held;
        _record = record;
    }

    /// <summary>Takes the lock and records this process; null when another server holds it.</summary>
    [SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "The run returned owns the lock; a failure disposes it here."
    )]
    public static BackgroundServerRun? TryStart(BackgroundServerFiles files, string instance, string version)
    {
        ArgumentNullException.ThrowIfNull(files);
        System.IO.Directory.CreateDirectory(files.Directory);
        if (BackgroundServerFiles.TryLock(files.Lock) is not { } held)
        {
            return null;
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            var run = new BackgroundServerRun(
                files,
                held,
                new(process.Id, BackgroundServerRecord.StartOf(process), instance, version, false)
            );
            run.Write();
            return run;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Records that the server answers now.</summary>
    public void Listening()
    {
        _record = _record with { Listening = true };
        Write();
    }

    /// <summary>Cancels <paramref name="stop"/> once this run is asked to stop; ends when it is cancelled.</summary>
    public async Task WatchStopAsync(CancellationTokenSource stop)
    {
        ArgumentNullException.ThrowIfNull(stop);
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
            while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
            {
                if (StopRequested())
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the server ends another way
        }
    }

    public void Dispose()
    {
        _files.Clear();
        _lock.Dispose();
    }

    private bool StopRequested()
    {
        try
        {
            return File.Exists(_files.Stop)
                && string.Equals(
                    BackgroundServerFiles.ReadShared(_files.Stop).Trim(),
                    _record.Instance,
                    StringComparison.Ordinal
                );
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Write() => SharedServerFiles.WriteAtomically(_files.Record, _record.ToJson().ToJsonString());
}

/// <summary>Starts a background server and waits on it, or ends it.</summary>
public sealed class BackgroundServerProcess
{
    private readonly DetachedProcess _process;

    private BackgroundServerProcess(DetachedProcess process) => _process = process;

    /// <summary>The exit code, once it has ended.</summary>
    public Task<int> Completion => _process.Completion;

    /// <summary>
    /// Starts it in a session of its own, with no console: nothing of this process's console or standard handles
    /// reaches it. Its standard error goes to <paramref name="log"/>.
    /// </summary>
    public static BackgroundServerProcess Start(ProviderProcessOptions options, string log) =>
        new(DetachedProcess.Start(options, log, newSession: true));

    /// <summary>Ends it and everything it started, and waits for that.</summary>
    public async Task KillAsync()
    {
        _process.Kill();
        try
        {
            await Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // the system takes longer to end it: nothing more to do
        }
    }
}
