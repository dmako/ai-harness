using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Providers;
using Harness.Infrastructure.Configuration;
using Harness.Infrastructure.Storage;

namespace Harness.Infrastructure.Processes.Shared;

/// <summary>
/// Where shared MCP servers keep their files, one set per key in &lt;global config dir&gt;/shared-servers: the spec a
/// broker is started from (&lt;key&gt;.spec.json), the record harness lists (&lt;key&gt;.json), the lock only the running
/// broker holds (&lt;key&gt;.lock), its error log (&lt;key&gt;.log) and the last load it answered (&lt;key&gt;.load.json), which
/// it replays to every server process it starts.
/// </summary>
public sealed class SharedServerFiles(string directory)
{
    /// <summary>The machine's directory, beside the global configuration.</summary>
    public static SharedServerFiles Machine() =>
        new(Path.Combine(Path.GetDirectoryName(ConfigurationPaths.GlobalPath())!, "shared-servers"));

    public string Directory { get; } = Path.GetFullPath(directory);

    public string Spec(string key) => Path.Combine(Directory, Checked(key) + ".spec.json");

    public string Record(string key) => Path.Combine(Directory, Checked(key) + ".json");

    public string Lock(string key) => Path.Combine(Directory, Checked(key) + ".lock");

    public string Log(string key) => Path.Combine(Directory, Checked(key) + ".log");

    /// <summary>The arguments of the load tool's last successful call, replayed when a server process starts.</summary>
    public string Load(string key) => Path.Combine(Directory, Checked(key) + ".load.json");

    /// <summary>
    /// The broker's pipe: harness-shared-&lt;key&gt; on Windows. Elsewhere .NET makes a pipe a Unix socket, by default
    /// under $TMPDIR, and harness's processes do not share an environment: an MCP client may start harness mcp without
    /// TMPDIR (macOS sets a per-user one), a test or a sandbox gives one its own HOME. The pipe is therefore an
    /// absolute path that depends on the user alone (its name comes from the user database, not the environment):
    /// /tmp/harness-&lt;user&gt;/&lt;key&gt;, within macOS's 104 bytes.
    /// </summary>
    public static string Pipe(string key)
    {
        if (OperatingSystem.IsWindows())
        {
            return "harness-shared-" + Checked(key);
        }

        return Path.Combine(PrivateDirectory(), Checked(key));
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security",
        "S5443:Use a directory that is not publicly writable",
        Justification = "A per-user directory created 0700 and refused otherwise; the pipe is CurrentUserOnly, so "
            + "a socket another user put there is refused too: at worst another user keeps the broker from starting."
    )]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static string PrivateDirectory()
    {
        var user = new string([.. Environment.UserName.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')]);
        var directory = "/tmp/harness-" + (user.Length is 0 ? "user" : user);
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        System.IO.Directory.CreateDirectory(directory, Private);
        if (File.GetUnixFileMode(directory) != Private)
        {
            throw new IOException(directory + " is not private to this user (mode 700): remove it");
        }

        return directory;
    }

    /// <summary>A key: 32 lowercase hex digits, the only form a file or pipe name is built from.</summary>
    public static bool IsKey(string key) => key.Length is 32 && key.All(char.IsAsciiHexDigitLower);

    private static string Checked(string key) =>
        IsKey(key) ? key : throw new ArgumentException("A shared server key is 32 lowercase hex digits.", nameof(key));

    /// <summary>The records of the servers that have one, newest first; unreadable ones are left out.</summary>
    public IReadOnlyList<SharedServerRecord> Records()
    {
        if (!System.IO.Directory.Exists(Directory))
        {
            return [];
        }

        List<SharedServerRecord> records = [];
        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (IsKey(name) && Read(name) is { } record)
            {
                records.Add(record);
            }
        }

        return records.OrderByDescending(record => record.StartedAt).ToArray();
    }

    /// <summary>The records of running brokers; one whose broker is gone (killed) is removed.</summary>
    public IReadOnlyList<SharedServerRecord> Running()
    {
        List<SharedServerRecord> running = [];
        foreach (var record in Records())
        {
            if (Alive(record))
            {
                running.Add(record);
                continue;
            }

            try
            {
                File.Delete(Record(record.Key));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Listed as gone again next time.
            }
        }

        return running;
    }

    /// <summary>Whether the server <paramref name="key"/> has a running broker.</summary>
    public bool IsRunning(string key) =>
        Running().Any(record => string.Equals(record.Key, key, StringComparison.Ordinal));

    private bool Alive(SharedServerRecord record)
    {
        if (record.BrokerPid <= 0)
        {
            return false;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(record.BrokerPid);
            // a process started after the broker recorded itself only has its id now. The lock has the last word, since
            // the clock may have been set; it is not tried each time, as a broker starting just then would find it taken
            return !process.HasExited
                && (!StartedAfter(process, record.StartedAt) || BackgroundServerFiles.IsHeld(Lock(record.Key)));
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool StartedAfter(System.Diagnostics.Process process, DateTimeOffset recorded)
    {
        try
        {
            return process.StartTime.ToUniversalTime() > recorded.UtcDateTime;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException)
        {
            // not readable: no reason to take it for another one
            return false;
        }
    }

    /// <summary>The server's record, or null; retried a few times, since the broker replaces it while it runs.</summary>
    public SharedServerRecord? Read(string key)
    {
        var path = Record(key);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return File.Exists(path) ? SharedServerRecord.FromJson(JsonNode.Parse(File.ReadAllText(path))) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                Thread.Sleep(20);
            }
        }

        return null;
    }

    /// <summary>Writes a file through a temporary one, so a reader sees the old or the new content.</summary>
    internal static void WriteAtomically(string path, string content)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(temporary, content);
        StorageFiles.Replace(temporary, path);
    }
}

/// <summary>A shared server as its broker last recorded it.</summary>
public sealed record SharedServerRecord
{
    public string Key { get; init; } = "";
    public string Provider { get; init; } = "";
    public string Root { get; init; } = "";
    public string Command { get; init; } = "";

    /// <summary>starting (no server process yet), ready, or stopping.</summary>
    public string State { get; init; } = "";
    public int BrokerPid { get; init; }
    public int ServerPid { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? ServerStartedAt { get; init; }
    public DateTimeOffset? LastCallAt { get; init; }

    /// <summary>When the running server process last answered a load, replayed or asked; null while it holds none.</summary>
    public DateTimeOffset? LoadedAt { get; init; }

    /// <summary>Whether a background measurer started it and nobody else has used it: harness may stop it.</summary>
    public bool Measuring { get; init; }
    public int Clients { get; init; }
    public long Calls { get; init; }
    public int Loads { get; init; }
    public int Restarts { get; init; }
    public long MemoryBytes { get; init; }
    public long PeakMemoryBytes { get; init; }
    public long MemoryLimit { get; init; }
    public TimeSpan Idle { get; init; }

    public JsonObject ToJson() =>
        new()
        {
            ["key"] = Key,
            ["provider"] = Provider,
            ["root"] = Root,
            ["command"] = Command,
            ["state"] = State,
            ["broker_pid"] = BrokerPid,
            ["server_pid"] = ServerPid,
            ["started_at"] = StartedAt.ToString("O"),
            ["server_started_at"] = ServerStartedAt?.ToString("O"),
            ["last_call_at"] = LastCallAt?.ToString("O"),
            ["loaded_at"] = LoadedAt?.ToString("O"),
            ["measuring"] = Measuring,
            ["clients"] = Clients,
            ["calls"] = Calls,
            ["loads"] = Loads,
            ["restarts"] = Restarts,
            ["memory_bytes"] = MemoryBytes,
            ["peak_memory_bytes"] = PeakMemoryBytes,
            ["memory_limit_bytes"] = MemoryLimit,
            ["idle_ms"] = (long)Idle.TotalMilliseconds,
        };

    public static SharedServerRecord? FromJson(JsonNode? node) =>
        node is JsonObject json
            ? new()
            {
                Key = Text(json, "key"),
                Provider = Text(json, "provider"),
                Root = Text(json, "root"),
                Command = Text(json, "command"),
                State = Text(json, "state"),
                BrokerPid = (int)Number(json, "broker_pid"),
                ServerPid = (int)Number(json, "server_pid"),
                StartedAt = Time(json, "started_at") ?? default,
                ServerStartedAt = Time(json, "server_started_at"),
                LastCallAt = Time(json, "last_call_at"),
                LoadedAt = Time(json, "loaded_at"),
                Measuring = json["measuring"] is JsonValue flag && flag.TryGetValue<bool>(out var yes) && yes,
                Clients = (int)Number(json, "clients"),
                Calls = Number(json, "calls"),
                Loads = (int)Number(json, "loads"),
                Restarts = (int)Number(json, "restarts"),
                MemoryBytes = Number(json, "memory_bytes"),
                PeakMemoryBytes = Number(json, "peak_memory_bytes"),
                MemoryLimit = Number(json, "memory_limit_bytes"),
                Idle = TimeSpan.FromMilliseconds(Number(json, "idle_ms")),
            }
            : null;

    /// <summary>
    /// Whether the running server holds what <paramref name="recorded"/> describes: it answered a load (asked, or
    /// replayed when it started), or the record was written after it started (a load still running, or one that
    /// failed). A workspace recorded for an earlier server process of this broker is not held.
    /// </summary>
    public bool Holds(ProviderWorkspace recorded)
    {
        ArgumentNullException.ThrowIfNull(recorded);
        return recorded.Shared
            && string.Equals(recorded.Key, Key, StringComparison.Ordinal)
            && (LoadedAt is not null || (ServerStartedAt is { } started && recorded.At >= started));
    }

    private static string Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    private static long Number(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : 0;

    private static DateTimeOffset? Time(JsonObject json, string name) =>
        DateTimeOffset.TryParse(
            Text(json, name),
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var time
        )
            ? time
            : null;
}
