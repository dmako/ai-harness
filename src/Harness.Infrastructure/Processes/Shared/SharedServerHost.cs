using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Processes.Shared;

/// <summary>
/// The broker of one shared MCP server (<c>harness providers serve &lt;spec&gt;</c>): it holds the server process and
/// answers every harness process that connects to its pipe. The first initialize goes to the server and later ones are
/// answered with its result; request ids are renumbered so answers find their connection; the load tool's successful
/// answer is kept per argument set while the server process lives, and the last successful load is saved and replayed
/// to every server process the broker starts, so a question after a restart finds it loaded. Without a call for the
/// idle time the broker stops; past the memory bound it restarts the server, closing the connections, whose providers
/// connect and load again. Background calls wait while a question of any process is open (<see cref="QuestionGate"/>).
/// A server the background measurer started is the measurer's until someone else asks it something; left alone by a
/// measurer that was killed, it stops by itself (TASK-0348).
/// </summary>
public sealed class SharedServerHost : IDisposable
{
    private const int PipeBuffer = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false);

    private readonly ProviderProcessOptions _options;
    private readonly SharedServerOptions _shared;
    private readonly SharedServerFiles _files;
    private readonly IProviderProcessFactory _processes;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "The caller owns the log."
    )]
    private readonly TextWriter _log;
    private readonly TimeSpan _check;
    private readonly TimeProvider _time;
    private readonly QuestionGate _questions;
    private readonly object _gate = new();
    private readonly object _recording = new();
    private bool _closed;

    /// <summary>Whether a background measurer started this broker and nobody else has used its server.</summary>
    private bool _measuring;

    /// <summary>Connections that have not said yet what they are.</summary>
    private int _arriving;
    private DateTimeOffset _aloneSince;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<long, Pending> _pending = [];
    private readonly Dictionary<string, Task<JsonObject>> _loads = new(StringComparer.Ordinal);
    private readonly List<Connection> _connections = [];
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "CA2213:Disposable fields should be disposed",
        Justification = "RunAsync and ServerGoneAsync dispose each server when it ends."
    )]
    private Server? _server;
    private Task<JsonNode>? _initializing;
    private long _nextId;
    private long _calls;
    private int _answering;
    private int _loadCount;
    private int _restarts;
    private long _memory;
    private long _peakMemory;
    private DateTimeOffset _lastCall;
    private DateTimeOffset? _lastCallRecorded;
    private DateTimeOffset? _loadedAt;

    public SharedServerHost(
        ProviderProcessOptions options,
        SharedServerFiles files,
        TextWriter log,
        IProviderProcessFactory? processes = null,
        TimeSpan? check = null,
        TimeProvider? time = null,
        bool measuring = false
    )
    {
        ArgumentNullException.ThrowIfNull(options);
        _shared = options.Shared ?? throw new ArgumentException("Not a shared server.", nameof(options));
        _options = options with { Shared = null };
        _files = files;
        _log = log;
        _processes = processes ?? new ProviderProcessFactory();
        _questions = new(ProviderLimits.BackgroundHold, time);
        _time = time ?? TimeProvider.System;
        _lastCall = _aloneSince = _time.GetUtcNow();
        _measuring = measuring;
        _check = check
            ?? TimeSpan.FromTicks(
                Math.Clamp(_shared.Idle.Ticks / 4, TimeSpan.TicksPerSecond, 30 * TimeSpan.TicksPerSecond)
            );
    }

    public void Dispose() => _stop.Dispose();

    private Task LogAsync(string text) => _log.WriteLineAsync(text.AsMemory(), CancellationToken.None);

    /// <summary>Runs the broker the spec file describes; 0 also when another broker already serves it.</summary>
    public static async Task<int> RunAsync(
        string spec,
        bool measuring,
        TextWriter log,
        CancellationToken cancellationToken
    )
    {
        var options = SharedServers.ReadSpec(spec);
        var files = new SharedServerFiles(Path.GetDirectoryName(Path.GetFullPath(spec))!);
        using var host = new SharedServerHost(options, files, log, measuring: measuring);
        return await host.RunAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Serves until stopped, idle or cancelled; 0 also when another broker holds the lock.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_files.Directory);
        await using var held = TryLock();
        if (held is null)
        {
            // Another broker serves this key.
            return 0;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token);
        Record("starting");
        await LogAsync($"{DateTimeOffset.UtcNow:O} serving {_shared.Provider} for {_shared.Root}")
            .ConfigureAwait(false);
        var accepting = AcceptAsync(linked.Token);
        try
        {
            await WatchAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }

        await linked.CancelAsync().ConfigureAwait(false);
        await accepting.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Server? server;
        Connection[] connections;
        lock (_gate)
        {
            // Detached here, so the server's reader, ending with it, neither cleans up again nor writes the record.
            server = _server;
            _server = null;
            _closed = true;
            connections = [.. _connections];
        }

        foreach (var connection in connections)
        {
            connection.Close();
        }

        if (server is not null)
        {
            await server.DisposeAsync().ConfigureAwait(false);
        }

        lock (_recording)
        {
            // Under the record's lock: a write that began before the broker closed ends first, and none follows.
            DeleteRecord(_files.Record(_shared.Key));
        }

        await LogAsync($"{DateTimeOffset.UtcNow:O} stopped").ConfigureAwait(false);

        return 0;
    }

    private FileStream? TryLock()
    {
        try
        {
            return new(_files.Lock(_shared.Key), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>The idle stop, the memory bound and the record, every check interval.</summary>
    private async Task WatchAsync(CancellationToken token)
    {
        while (true)
        {
            await Task.Delay(_check, token).ConfigureAwait(false);
            var (stop, restart) = Inspect();
            if (stop)
            {
                return;
            }

            if (restart is not null)
            {
                Restart(restart);
            }

            Record();
        }
    }

    /// <summary>Whether the broker sat idle long enough to stop, and the server to restart past the memory bound.</summary>
    private (bool Stop, Server? Restart) Inspect()
    {
        lock (_gate)
        {
            if (_time.GetUtcNow() - _lastCall > _shared.Idle && _pending.Count is 0 && _answering is 0)
            {
                _log.WriteLine($"{DateTimeOffset.UtcNow:O} idle for {_shared.Idle}; stopping");
                return (true, null);
            }

            if (_measuring && Alone() && _time.GetUtcNow() - _aloneSince > ProviderLimits.MeasurerGone)
            {
                _log.WriteLine($"{DateTimeOffset.UtcNow:O} left by the background measurer; stopping");
                return (true, null);
            }

            if (_server is not { } server)
            {
                return (false, null);
            }

            var memory = WorkingSet(server.Process);
            if (memory <= 0)
            {
                return (false, null);
            }

            _memory = memory;
            _peakMemory = Math.Max(_peakMemory, memory);
            // a request a connection still waits for (an initialize before it is forwarded or after its answer is
            // read but not yet written back) holds the restart like one the server still answers
            if (_shared.MemoryLimit <= 0 || memory <= _shared.MemoryLimit || _pending.Count > 0 || _answering > 0)
            {
                return (false, null);
            }

            _log.WriteLine(
                $"{DateTimeOffset.UtcNow:O} server uses {memory / 1048576} MiB, more than "
                    + $"{_shared.MemoryLimit / 1048576} MiB; restarting it"
            );
            return (false, server);
        }
    }

    /// <summary>
    /// Nobody is connected, so nobody waits for a call still pending either; one just connecting counts as somebody.
    /// The caller holds the gate.
    /// </summary>
    private bool Alone() => _connections.Count is 0 && _arriving is 0;

    /// <summary>Someone beside harness's own work uses the server: it is no longer the measurer's to stop.</summary>
    private void UsedBy(Connection? connection)
    {
        lock (_gate)
        {
            _measuring &= connection is { OwnWork: true };
        }
    }

    /// <summary>The server's whole process tree: started through dnx, the server is a descendant of the launcher.</summary>
    private static long WorkingSet(IProviderProcess server)
    {
        if (OperatingSystem.IsWindows() && server is WindowsProviderProcess windows)
        {
            return windows.TreeWorkingSet();
        }

        if (!OperatingSystem.IsWindows() && server is UnixProviderProcess unix)
        {
            return unix.TreeWorkingSet();
        }

        try
        {
            using var process = Process.GetProcessById(server.Id);
            process.Refresh();
            return process.WorkingSet64;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>Ends the server process; its connections close and the next one starts a new server.</summary>
    private void Restart(Server server)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_server, server))
            {
                return;
            }

            _restarts++;
        }

        server.Process.KillTree();
        _ = KilledAsync(server);
    }

    /// <summary>
    /// A killed server is gone with its process. Its output may end much later: on Windows any process that harness
    /// starts at the same moment can inherit the other end and keep it open for as long as it runs.
    /// </summary>
    private async Task KilledAsync(Server server)
    {
        await ((Task)server.Process.Completion).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await ServerGoneAsync(server).ConfigureAwait(false);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "A connected pipe belongs to its Connection, which ServeAsync closes."
    )]
    private async Task AcceptAsync(CancellationToken token)
    {
        List<Task> serving = [];
        try
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = new(
                    SharedServerFiles.Pipe(_shared.Key),
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                    // with no buffer a write waits for the reader (Windows)
                    PipeBuffer,
                    PipeBuffer
                );
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    serving.RemoveAll(task => task.IsCompleted);
                    serving.Add(ServeAsync(new Connection(pipe), token));
                    pipe = null;
                }
                finally
                {
                    if (pipe is not null)
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await LogAsync($"{DateTimeOffset.UtcNow:O} the pipe failed: {error.Message}").ConfigureAwait(false);
            await _stop.CancelAsync().ConfigureAwait(false);
        }

        await Task.WhenAll(serving).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>One connection: a harness process's MCP messages, or a single control line.</summary>
    private async Task ServeAsync(Connection connection, CancellationToken token)
    {
        var joined = false;
        var arriving = true;
        lock (_gate)
        {
            _arriving++;
        }

        try
        {
            using var reader = new StreamReader(connection.Pipe, Utf8, false, PipeBuffer, leaveOpen: true);
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject message)
                {
                    continue;
                }

                if (message["harness"] is JsonValue control)
                {
                    Arrived();
                    await ControlAsync(connection, control.GetValue<string>()).ConfigureAwait(false);
                    return;
                }

                // a client joins with its first MCP message; a control connection is never one, so a server that
                // exits (ServerGoneAsync closes every client) cannot close a stop or restart before it is answered
                if (!joined)
                {
                    joined = true;
                    connection.OwnWork = message["method"]?.GetValue<string>() is SharedServerMessages.OwnWork;
                    lock (_gate)
                    {
                        _connections.Add(connection);
                        Arrived();
                    }

                    Record();
                }

                _ = HandleAsync(connection, message);
            }
        }
        catch (Exception error)
            when (error
                    is IOException
                        or ObjectDisposedException
                        or JsonException
                        or OperationCanceledException
                        or InvalidOperationException
            )
        {
            // The connection went away, sent something that is not JSON-RPC, or the broker stops.
        }
        finally
        {
            lock (_gate)
            {
                Arrived();
                if (_connections.Remove(connection))
                {
                    _aloneSince = _time.GetUtcNow();
                }
            }

            _questions.Leave(connection);
            connection.Close();
            Record();
        }

        void Arrived()
        {
            lock (_gate)
            {
                _arriving -= arriving ? 1 : 0;
                arriving = false;
            }
        }
    }

    private async Task ControlAsync(Connection connection, string command)
    {
        Server? server;
        lock (_gate)
        {
            server = _server;
        }

        switch (command)
        {
            case "stop":
                await connection.AnswerBeforeClosingAsync(new JsonObject { ["ok"] = true }).ConfigureAwait(false);
                await _stop.CancelAsync().ConfigureAwait(false);
                break;
            case "stop-measured":
                // the caller's own connection may not have been seen closing yet: it asks again (TASK-0301)
                bool measuring;
                bool stop;
                lock (_gate)
                {
                    measuring = _measuring;
                    stop = measuring && Alone();
                }

                // before the answer, which waits for the caller: nobody may begin to use the server meanwhile. The
                // broker closes only once its control lines are answered
                if (stop)
                {
                    await _stop.CancelAsync().ConfigureAwait(false);
                }

                await connection
                    .AnswerBeforeClosingAsync(new JsonObject { ["ok"] = stop, ["measuring"] = measuring })
                    .ConfigureAwait(false);
                break;
            case "restart":
                // the user's: whoever restarts a server wants it to run
                UsedBy(null);
                // answered first: a restart closes every connection, this one too
                await connection.AnswerBeforeClosingAsync(new JsonObject { ["ok"] = true }).ConfigureAwait(false);
                if (server is not null)
                {
                    Restart(server);
                }

                break;
            default:
                await connection.SendAsync(Snapshot("").ToJson()).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>One message from a connection; requests are answered on it, notifications forwarded or dropped.</summary>
    private async Task HandleAsync(Connection connection, JsonObject message)
    {
        var method = message["method"]?.GetValue<string>();
        var id = message["id"];
        if (method is null)
        {
            // An answer to a request of the server's; the broker answers those itself.
            return;
        }

        if (id is null)
        {
            await NotifiedAsync(connection, method, message["params"] as JsonObject).ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            _calls++;
            _answering++;
            _lastCall = _time.GetUtcNow();
        }

        try
        {
            JsonObject answer;
            try
            {
                answer = method switch
                {
                    "initialize" => Result(await InitializeAsync(message).ConfigureAwait(false)),
                    "ping" => Result(new JsonObject()),
                    "tools/call" => await ToolAsync(connection, message).ConfigureAwait(false),
                    _ => await ForwardAsync(connection, message).ConfigureAwait(false),
                };
            }
            catch (Exception error) when (error is not OperationCanceledException || !_stop.IsCancellationRequested)
            {
                answer = Failure(error.Message);
            }

            answer["jsonrpc"] = "2.0";
            answer["id"] = id.DeepClone();
            await connection.SendAsync(answer).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _answering--;
            }
        }
    }

    /// <summary>A question's beginning or end; a cancelled request, held back or forwarded; others are dropped.</summary>
    private async Task NotifiedAsync(Connection connection, string method, JsonObject? parameters)
    {
        if (method is SharedServerMessages.Question)
        {
            var question = parameters?["id"]?.ToJsonString() ?? "";
            if (parameters?["open"]?.GetValue<bool>() is true)
            {
                UsedBy(connection);
                _questions.Open(connection, question);
            }
            else
            {
                _questions.Close(connection, question);
            }
        }
        else if (
            method is "notifications/cancelled"
            && parameters is not null
            && !_questions.Cancel(connection, parameters["requestId"]?.ToJsonString() ?? "")
        )
        {
            await CancelledAsync(connection, parameters).ConfigureAwait(false);
        }
    }

    private async Task CancelledAsync(Connection connection, JsonObject parameters)
    {
        long? mapped;
        lock (_gate)
        {
            mapped = _pending
                .Where(pair =>
                    pair.Value.Connection == connection && JsonNode.DeepEquals(pair.Value.Id, parameters["requestId"])
                )
                .Select(pair => (long?)pair.Key)
                .FirstOrDefault();
        }

        if (mapped is { } brokerId && Current() is { } server)
        {
            var forwarded = (JsonObject)parameters.DeepClone();
            forwarded["requestId"] = brokerId;
            await server
                .SendAsync(
                    new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "notifications/cancelled",
                        ["params"] = forwarded,
                    }
                )
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A tool call: background work once no question is open, everything else at once, the load answered from the one
    /// this server made. Nothing is awaited before the call counts, so calls and questions count in the order sent.
    /// </summary>
    private async Task<JsonObject> ToolAsync(Connection connection, JsonObject message)
    {
        if (TakeBackground(message))
        {
            var since = Stopwatch.GetTimestamp();
            if (!await _questions.EnterAsync(connection, message["id"]!.ToJsonString()).ConfigureAwait(false))
            {
                return Failure("cancelled while questions were asked first");
            }

            var held = (long)Stopwatch.GetElapsedTime(since).TotalMilliseconds;
            return Held(await ForwardAsync(connection, message).ConfigureAwait(false), held);
        }

        UsedBy(connection);
        _questions.CallStarted();
        try
        {
            var load =
                _shared.LoadTool.Length > 0 && message["params"]?["name"]?.GetValue<string>() == _shared.LoadTool;
            return await (load ? LoadAsync(connection, message) : ForwardAsync(connection, message)).ConfigureAwait(
                false
            );
        }
        finally
        {
            _questions.CallEnded();
        }
    }

    /// <summary>The answer saying how long its call was held back, so that nobody counts that as the server's time.</summary>
    private static JsonObject Held(JsonObject answer, long ms)
    {
        if (ms > 0 && answer["result"] is JsonObject result)
        {
            if (result["_meta"] is not JsonObject meta)
            {
                meta = [];
                result["_meta"] = meta;
            }

            meta[SharedServerMessages.HeldMs] = ms;
        }

        return answer;
    }

    /// <summary>Whether a call is marked as background work; the mark is the broker's and goes no further.</summary>
    private static bool TakeBackground(JsonObject message) =>
        message["params"]?["_meta"] is JsonObject meta
        && meta.Remove(SharedServerMessages.Background, out var mark)
        && mark is JsonValue value
        && value.TryGetValue<bool>(out var background)
        && background;

    private static JsonObject Result(JsonNode result) => new() { ["result"] = result.DeepClone() };

    private static JsonObject Failure(string message) =>
        new()
        {
            ["error"] = new JsonObject { ["code"] = -32603, ["message"] = message },
        };

    private Server? Current()
    {
        lock (_gate)
        {
            return _server;
        }
    }

    /// <summary>The server's initialize result: its first initialize starts the server.</summary>
    private async Task<JsonNode> InitializeAsync(JsonObject message)
    {
        Task<JsonNode> initializing;
        lock (_gate)
        {
            initializing = _initializing ??= StartAsync(message);
        }

        try
        {
            return await initializing.ConfigureAwait(false);
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_initializing, initializing))
                {
                    _initializing = null;
                }
            }

            throw;
        }
    }

    private async Task<JsonNode> StartAsync(JsonObject initialize)
    {
        var server = new Server(_processes.Start(_options), _log);
        lock (_gate)
        {
            _server = server;
        }

        _ = ReadServerAsync(server);
        _ = server.DrainErrorsAsync();
        await LogAsync($"{DateTimeOffset.UtcNow:O} server {server.Process.Id} started").ConfigureAwait(false);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        JsonObject answer;
        try
        {
            answer = await CallAsync(server, null, initialize).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException error)
        {
            server.Process.KillTree();
            throw new TimeoutException("the shared server did not answer initialize", error);
        }

        if (answer["result"] is not { } result)
        {
            server.Process.KillTree();
            throw new IOException("the shared server refused initialize: " + answer["error"]?.ToJsonString());
        }

        await server
            .SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" })
            .ConfigureAwait(false);
        server.StartedAt = DateTimeOffset.UtcNow;
        Replay(server);
        Record("ready");
        return result;
    }

    /// <summary>
    /// Sends the last successful load to a server that has just started, in the background: a load with the same
    /// arguments waits for it instead of asking again. A failure is logged and dropped, so the next load asks itself.
    /// </summary>
    private void Replay(Server server)
    {
        if (_shared.LoadTool.Length is 0 || SavedLoad() is not { } arguments)
        {
            return;
        }

        var key = arguments.ToJsonString();
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 0,
            ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = _shared.LoadTool, ["arguments"] = arguments },
        };
        Task<JsonObject> loading;
        lock (_gate)
        {
            if (!ReferenceEquals(_server, server) || _loads.ContainsKey(key))
            {
                return;
            }

            _loadCount++;
            loading = CallAsync(server, null, message);
            _loads[key] = loading;
        }

        _ = ReplayedAsync(server, key, loading);
    }

    private async Task ReplayedAsync(Server server, string key, Task<JsonObject> loading)
    {
        var started = Stopwatch.GetTimestamp();
        await LogAsync($"{DateTimeOffset.UtcNow:O} replaying the last {_shared.LoadTool} {key}").ConfigureAwait(false);
        var answer = await loading.ConfigureAwait(false);
        var took = Stopwatch.GetElapsedTime(started).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
        if (Succeeded(answer))
        {
            Loaded(server);
            await LogAsync($"{DateTimeOffset.UtcNow:O} replayed {_shared.LoadTool} in {took} s").ConfigureAwait(false);
            return;
        }

        lock (_gate)
        {
            if (ReferenceEquals(_server, server) && _loads.TryGetValue(key, out var kept) && kept == loading)
            {
                _loads.Remove(key);
            }
        }

        await LogAsync(
                $"{DateTimeOffset.UtcNow:O} replaying {_shared.LoadTool} failed after {took} s: {Described(answer)}"
            )
            .ConfigureAwait(false);
    }

    private static bool Succeeded(JsonObject answer) =>
        answer["result"] is JsonObject result && result["isError"]?.GetValue<bool>() is not true;

    /// <summary>A failed answer in one line: its error, else the first text of its result.</summary>
    private static string Described(JsonObject answer)
    {
        var text = answer["error"]?["message"]?.GetValue<string>()
            ?? (answer["result"]?["content"] as JsonArray)?.FirstOrDefault()?["text"]?.GetValue<string>()
            ?? answer.ToJsonString();
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length > 300 ? line[..300] + "…" : line;
    }

    /// <summary>The running server answered a load: recorded, so the workspace views know it holds one.</summary>
    private void Loaded(Server server)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_server, server))
            {
                return;
            }

            _loadedAt = DateTimeOffset.UtcNow;
        }

        Record();
    }

    /// <summary>The saved arguments of the last successful load, or null when there are none or they are unreadable.</summary>
    private JsonObject? SavedLoad()
    {
        try
        {
            var path = _files.Load(_shared.Key);
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void SaveLoad(string arguments)
    {
        try
        {
            var path = _files.Load(_shared.Key);
            if (!File.Exists(path) || File.ReadAllText(path) != arguments)
            {
                SharedServerFiles.WriteAtomically(path, arguments);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _log.WriteLine($"{DateTimeOffset.UtcNow:O} cannot save the load to replay: {error.Message}");
        }
    }

    /// <summary>The load tool's answer for these arguments: asked once per server process while it succeeds.</summary>
    private async Task<JsonObject> LoadAsync(Connection connection, JsonObject message)
    {
        var arguments = message["params"]?["arguments"]?.ToJsonString() ?? "{}";
        Task<JsonObject> loading;
        Server? server;
        var asked = false;
        lock (_gate)
        {
            server = _server;
            if (!_loads.TryGetValue(arguments, out loading!))
            {
                _loadCount++;
                loading = ForwardAsync(connection, message);
                _loads[arguments] = loading;
                asked = true;
            }
        }

        var answer = await loading.ConfigureAwait(false);
        if (Succeeded(answer))
        {
            if (asked)
            {
                SaveLoad(arguments);
            }

            // also when answered from a replay still finishing: the record says the server holds a load at once
            if (server is not null)
            {
                Loaded(server);
            }
        }
        else
        {
            lock (_gate)
            {
                if (ReferenceEquals(_server, server) && _loads.TryGetValue(arguments, out var kept) && kept == loading)
                {
                    _loads.Remove(arguments);
                }
            }
        }

        return (JsonObject)answer.DeepClone();
    }

    private Task<JsonObject> ForwardAsync(Connection connection, JsonObject message)
    {
        var server = Current() ?? throw new IOException("the shared server is not running; initialize first");
        return CallAsync(server, connection, message);
    }

    /// <summary>Sends a request under a broker id; its answer without jsonrpc and id.</summary>
    private async Task<JsonObject> CallAsync(Server server, Connection? connection, JsonObject message)
    {
        var pending = new Pending(connection, message["id"]?.DeepClone());
        long id;
        lock (_gate)
        {
            id = ++_nextId;
            _pending[id] = pending;
        }

        var forwarded = (JsonObject)message.DeepClone();
        forwarded["id"] = id;
        try
        {
            await server.SendAsync(forwarded).ConfigureAwait(false);
            var answer = await pending.Answer.Task.ConfigureAwait(false);
            answer.Remove("jsonrpc");
            answer.Remove("id");
            return answer;
        }
        finally
        {
            lock (_gate)
            {
                _pending.Remove(id);
            }
        }
    }

    /// <summary>The server's messages until it exits: answers go to their requests, its own requests are answered.</summary>
    private async Task ReadServerAsync(Server server)
    {
        try
        {
            using var reader = new StreamReader(server.Process.Output, Utf8, false, PipeBuffer, leaveOpen: true);
            while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
            {
                if (line.Length is 0 || JsonNode.Parse(line) is not JsonObject message)
                {
                    continue;
                }

                if (
                    message["method"] is null
                    && message["id"] is JsonValue value
                    && value.TryGetValue<long>(out var id)
                )
                {
                    Pending? pending;
                    lock (_gate)
                    {
                        _pending.TryGetValue(id, out pending);
                    }

                    pending?.Answer.TrySetResult(message);
                }
                else if (message["method"] is not null && message["id"] is { } request)
                {
                    var answer = message["method"]!.GetValue<string>() is "ping"
                        ? Result(new JsonObject())
                        : new JsonObject
                        {
                            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "not supported by harness" },
                        };
                    answer["jsonrpc"] = "2.0";
                    answer["id"] = request.DeepClone();
                    await server.SendAsync(answer).ConfigureAwait(false);
                }
            }
        }
        catch (Exception error)
            when (error is IOException or ObjectDisposedException or JsonException or InvalidOperationException)
        {
            await LogAsync($"{DateTimeOffset.UtcNow:O} reading the server failed: {error.Message}")
                .ConfigureAwait(false);
        }

        await ServerGoneAsync(server).ConfigureAwait(false);
    }

    /// <summary>The server exited: every waiting request fails, every connection closes, the next one starts afresh.</summary>
    private async Task ServerGoneAsync(Server server)
    {
        Pending[] waiting;
        Connection[] connections;
        lock (_gate)
        {
            if (!ReferenceEquals(_server, server))
            {
                return;
            }

            _server = null;
            _initializing = null;
            _loads.Clear();
            _loadedAt = null;
            _memory = 0;
            waiting = [.. _pending.Values];
            connections = [.. _connections];
        }

        foreach (var pending in waiting)
        {
            pending.Answer.TrySetResult(Failure("the shared server exited"));
        }

        foreach (var connection in connections)
        {
            connection.Close();
        }

        await server.DisposeAsync().ConfigureAwait(false);
        await LogAsync($"{DateTimeOffset.UtcNow:O} server {server.Process.Id} exited").ConfigureAwait(false);
        Record("starting");
    }

    /// <summary>
    /// Writes the record. Connections, the watch loop and the server's end all write it, so the snapshot and the write
    /// are made under one lock: the last write is the latest state, and no two share the temporary file.
    /// </summary>
    private void Record(string? state = null)
    {
        lock (_recording)
        {
            SharedServerRecord record;
            lock (_gate)
            {
                if (_closed)
                {
                    // The broker is stopping and has removed its record.
                    return;
                }

                record = Snapshot(state ?? Ready());
            }

            try
            {
                SharedServerFiles.WriteAtomically(_files.Record(_shared.Key), record.ToJson().ToJsonString());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _log.WriteLine($"{DateTimeOffset.UtcNow:O} cannot write the record: {error.Message}");
            }
        }
    }

    private string Ready() => _server is { StartedAt: not null } ? "ready" : "starting";

    private SharedServerRecord Snapshot(string state)
    {
        lock (_gate)
        {
            if (_calls > 0)
            {
                _lastCallRecorded = _lastCall;
            }

            return new()
            {
                Key = _shared.Key,
                Provider = _shared.Provider,
                Root = _shared.Root,
                Command = _options.Command,
                State = state.Length > 0 ? state : Ready(),
                BrokerPid = Environment.ProcessId,
                ServerPid = _server?.Process.Id ?? 0,
                StartedAt = _startedAt,
                ServerStartedAt = _server?.StartedAt,
                LastCallAt = _lastCallRecorded,
                LoadedAt = _server is null ? null : _loadedAt,
                Measuring = _measuring,
                Clients = _connections.Count,
                Calls = _calls,
                Loads = _loadCount,
                Restarts = _restarts,
                MemoryBytes = _memory,
                PeakMemoryBytes = _peakMemory,
                MemoryLimit = _shared.MemoryLimit,
                Idle = _shared.Idle,
            };
        }
    }

    /// <summary>Removes the record, retried a few times, since a reader holds the file for a moment (Windows).</summary>
    private static void DeleteRecord(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Left behind after the last attempt; listings check the broker is alive.
                Thread.Sleep(20);
            }
        }
    }

    private sealed record Pending(Connection? Connection, JsonNode? Id)
    {
        public TaskCompletionSource<JsonObject> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The server process and its standard input, one message at a time.</summary>
    private sealed class Server(IProviderProcess process, TextWriter log) : IAsyncDisposable
    {
        private const int ErrorLimit = 1024 * 1024;
        private readonly SemaphoreSlim _writes = new(1, 1);

        public IProviderProcess Process { get; } = process;
        public DateTimeOffset? StartedAt { get; set; }

        public async Task SendAsync(JsonObject message)
        {
            var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");
            await _writes.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await Process.Input.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await Process.Input.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _writes.Release();
            }
        }

        /// <summary>The server's error output into the broker's log, the first MiB of it.</summary>
        public async Task DrainErrorsAsync()
        {
            var written = 0;
            try
            {
                using var reader = new StreamReader(Process.Error, Utf8, false, 4096, leaveOpen: true);
                while (await reader.ReadLineAsync(CancellationToken.None).ConfigureAwait(false) is { } line)
                {
                    if (written < ErrorLimit)
                    {
                        written += line.Length + 1;
                        await log.WriteLineAsync(("server: " + line).AsMemory(), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // The server exited.
            }
        }

        public async ValueTask DisposeAsync()
        {
            Process.KillTree();
            await Process.DisposeAsync().ConfigureAwait(false);
            _writes.Dispose();
        }
    }

    /// <summary>One connected harness process; answers are written one at a time.</summary>
    private sealed class Connection(NamedPipeServerStream pipe) : IDisposable
    {
        private readonly SemaphoreSlim _writes = new(1, 1);
        private int _closed;

        public NamedPipeServerStream Pipe { get; } = pipe;

        /// <summary>Whether it does harness's own work: see <see cref="SharedServerMessages.OwnWork"/>.</summary>
        public bool OwnWork { get; set; }

        public async Task SendAsync(JsonObject message)
        {
            var bytes = Utf8.GetBytes(message.ToJsonString() + "\n");
            try
            {
                await _writes.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await Pipe.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                    await Pipe.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                finally
                {
                    _writes.Release();
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // The connection went away; its answer has no reader.
            }
        }

        /// <summary>
        /// Answers a control line whose action closes this connection: closing the pipe before the client has read
        /// can drop the answer, so this waits (a few seconds at most) for the client, which closes after its one line.
        /// The read is not cancelled: closing the pipe ends it (Windows).
        /// </summary>
        public async Task AnswerBeforeClosingAsync(JsonObject message)
        {
            await SendAsync(message).ConfigureAwait(false);
            var read = DrainAsync();
            await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3), CancellationToken.None)).ConfigureAwait(false);
        }

        private async Task DrainAsync()
        {
            var buffer = new byte[256];
            try
            {
                while (await Pipe.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false) > 0)
                {
                    // The client sends nothing more; it closes.
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                // Closed.
            }
        }

        /// <summary>Closes the pipe (closing, not cancelling, ends a pending read on Windows).</summary>
        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) is 0)
            {
                Pipe.Dispose();
                _writes.Dispose();
            }
        }

        public void Dispose() => Close();
    }
}
