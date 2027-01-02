using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Harness.Core.Providers;

namespace Harness.Infrastructure.Processes.Shared;

/// <summary>Who connects to shared servers, which decides whose a server is (TASK-0348).</summary>
public enum SharedServerUse
{
    /// <summary>An agent's session, harness ui or the user: a server they start or ask is theirs.</summary>
    Anyone,

    /// <summary>A sync: it uses a server that runs without making it its own.</summary>
    OwnWork,

    /// <summary>The background measurer: a server it starts is its own until someone else asks it something.</summary>
    Measuring,
}

/// <summary>
/// Connects harness processes to shared MCP servers: one broker per key (a detached
/// <c>harness providers serve &lt;spec&gt;</c>) holds the server process and answers every connection on its pipe, so a
/// session's provider talks to the pipe as if it were the server's standard input and output.
/// </summary>
/// <param name="files">Where the brokers keep their files.</param>
/// <param name="broker">How to start a broker: the harness executable and the arguments before
/// <c>providers serve &lt;spec&gt;</c> (none for a native harness, its harness.dll under dotnet).</param>
public sealed class SharedServers(SharedServerFiles files, ProviderProcessOptions broker)
{
    /// <summary>The machine's brokers; set when the running program is harness, which can start them.</summary>
    public static SharedServers? Machine { get; set; }

    public SharedServerFiles Files { get; } = files;

    /// <summary>Who makes the connections.</summary>
    public SharedServerUse Use { get; init; }

    /// <summary>The same brokers, for someone else.</summary>
    public SharedServers For(SharedServerUse use) => new(Files, broker) { StartTimeout = StartTimeout, Use = use };

    /// <summary>How long a started broker may take to listen.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>The broker command for the running harness: its own executable, with harness.dll under dotnet.</summary>
    public static ProviderProcessOptions Self()
    {
        var process = Environment.ProcessPath ?? throw new InvalidOperationException("No process path.");
        var underDotnet = string.Equals(
            Path.GetFileNameWithoutExtension(process),
            "dotnet",
            StringComparison.OrdinalIgnoreCase
        );
        return new(process, underDotnet ? [Path.Combine(AppContext.BaseDirectory, "harness.dll")] : []);
    }

    /// <summary>
    /// A connection to the shared server <paramref name="options"/> describe: to the broker already listening, else
    /// to one started now (two harness processes starting one at once leave one broker: the other finds the lock
    /// taken and exits).
    /// </summary>
    public IProviderProcess Connect(ProviderProcessOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var shared = options.Shared ?? throw new ArgumentException("Not a shared server.", nameof(options));
        var spec = Files.Spec(shared.Key);
        var content = Spec(options).ToJsonString();
        if (!File.Exists(spec) || File.ReadAllText(spec) != content)
        {
            SharedServerFiles.WriteAtomically(spec, content);
        }

        if (TryConnect(shared.Key, TimeSpan.FromMilliseconds(200)) is { } connected)
        {
            return connected;
        }

        var process = StartBroker(shared.Key);
        var deadline = DateTimeOffset.UtcNow + StartTimeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (TryConnect(shared.Key, TimeSpan.FromMilliseconds(250)) is { } started)
            {
                return started;
            }

            // it found the lock taken by a broker that does not listen: one that is stopping, so another is needed
            if (process.Completion is { IsCompletedSuccessfully: true, Result: 0 })
            {
                process = StartBroker(shared.Key);
            }
        }

        throw new IOException(
            $"the shared server for {shared.Provider} did not start within {StartTimeout.TotalSeconds:0} s"
                + Tail(Files.Log(shared.Key))
        );
    }

    private DetachedProcess StartBroker(string key)
    {
        // told as it starts, not once connected: whoever started it may be killed in between
        string[] measuring = Use is SharedServerUse.Measuring ? ["--measuring"] : [];
        return DetachedProcess.Start(
            broker with
            {
                Arguments = [.. broker.Arguments, "providers", "serve", Files.Spec(key), .. measuring],
                WorkingDirectory = Files.Directory,
                AllowDetachedChildren = true,
            },
            Files.Log(key)
        );
    }

    /// <summary>Asks the broker <paramref name="key"/> to stop, to stop if it is the background measurer's and nobody
    /// uses it (stop-measured), to restart its server, or to report (status).</summary>
    public static async Task<JsonObject?> ControlAsync(string key, string command, CancellationToken cancellationToken)
    {
        if (!SharedServerFiles.IsKey(key))
        {
            return null;
        }

        await using var pipe = new NamedPipeClientStream(
            ".",
            SharedServerFiles.Pipe(key),
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception error)
            when (error is OperationCanceledException or TimeoutException or IOException
                && !cancellationToken.IsCancellationRequested
            )
        {
            return null;
        }

        var request = Encoding.UTF8.GetBytes(new JsonObject { ["harness"] = command }.ToJsonString() + "\n");
        await pipe.WriteAsync(request, cancellationToken).ConfigureAwait(false);
        await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        using var answer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        answer.CancelAfter(TimeSpan.FromSeconds(10));
        var line = await reader.ReadLineAsync(answer.Token).ConfigureAwait(false);
        return line is null ? null : JsonNode.Parse(line) as JsonObject;
    }

    /// <summary>
    /// Stops the server <paramref name="key"/> if a background measurer, this one or one that was killed, started it
    /// and nobody else has used it, and waits until it is gone (TASK-0301, TASK-0348). Its broker decides; false when
    /// it goes on.
    /// </summary>
    /// <param name="files">Where its broker keeps its files.</param>
    /// <param name="key">The server's key.</param>
    /// <param name="patience">How long the caller's own connection, just closed, may still count as one.</param>
    /// <param name="cancellationToken">Ends the waiting.</param>
    public static async Task<bool> StopMeasuredAsync(
        SharedServerFiles files,
        string key,
        TimeSpan patience,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(files);
        var since = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            var answer = await ControlAsync(key, "stop-measured", cancellationToken).ConfigureAwait(false);
            if (answer is null || Says(answer, "ok"))
            {
                break;
            }

            // an older harness's broker answers neither: it never serves a measurer's server
            if (!Says(answer, "measuring") || System.Diagnostics.Stopwatch.GetElapsedTime(since) >= patience)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false);
        }

        while (files.IsRunning(key))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    private static bool Says(JsonObject answer, string name) =>
        answer[name] is JsonValue value && value.TryGetValue<bool>(out var yes) && yes;

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Reliability",
        "CA2000:Dispose objects before losing scope",
        Justification = "A connected pipe is owned by the connection returned; a failed one is disposed here."
    )]
    private SharedServerConnection? TryConnect(string key, TimeSpan timeout)
    {
        var pipe = new NamedPipeClientStream(
            ".",
            SharedServerFiles.Pipe(key),
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
        );
        try
        {
            pipe.Connect((int)timeout.TotalMilliseconds);
            if (Use is not SharedServerUse.Anyone)
            {
                pipe.Write(OwnWork);
            }

            return new(pipe);
        }
        catch (Exception error) when (error is TimeoutException or IOException)
        {
            pipe.Dispose();
            if (error is IOException)
            {
                // Nothing listens yet; Connect returned at once instead of waiting.
                Thread.Sleep(timeout);
            }

            return null;
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static readonly byte[] OwnWork = Encoding.UTF8.GetBytes(
        new JsonObject { ["jsonrpc"] = "2.0", ["method"] = SharedServerMessages.OwnWork }.ToJsonString() + "\n"
    );

    /// <summary>What a broker is started from: the server's command line and environment, and how it is kept.</summary>
    internal static JsonObject Spec(ProviderProcessOptions options)
    {
        var shared = options.Shared!;
        var environment = new JsonObject();
        foreach (var (name, value) in options.Environment.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            environment[name] = value;
        }

        return new()
        {
            ["key"] = shared.Key,
            ["provider"] = shared.Provider,
            ["root"] = shared.Root,
            ["command"] = options.Command,
            ["args"] = new JsonArray(options.Arguments.Select(argument => (JsonNode?)argument).ToArray()),
            ["dir"] = options.WorkingDirectory,
            ["env"] = environment,
            ["load_tool"] = shared.LoadTool,
            ["idle_ms"] = (long)shared.Idle.TotalMilliseconds,
            ["memory_limit_bytes"] = shared.MemoryLimit,
        };
    }

    /// <summary>The spec a broker was started from: the server's process options, sharing included.</summary>
    internal static ProviderProcessOptions ReadSpec(string path)
    {
        var json =
            JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException(path + ": not a shared server spec");
        string Text(string name) => json[name]?.GetValue<string>() ?? "";
        long Number(string name) => json[name]?.GetValue<long>() ?? 0;
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (json["env"] is JsonObject variables)
        {
            foreach (var (name, value) in variables)
            {
                environment[name] = value?.GetValue<string>();
            }
        }

        string[] arguments = json["args"] is JsonArray list ? [.. list.Select(item => item!.GetValue<string>())] : [];
        return new(Text("command"), arguments)
        {
            WorkingDirectory = Text("dir"),
            Environment = environment,
            Shared = new(Text("key"), Text("provider"), Text("root"))
            {
                LoadTool = Text("load_tool"),
                Idle = TimeSpan.FromMilliseconds(Math.Max(1, Number("idle_ms"))),
                MemoryLimit = Number("memory_limit_bytes"),
            },
        };
    }

    private static string Tail(string log)
    {
        try
        {
            using var stream = new FileStream(
                log,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete
            );
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd().Trim();
            if (text.Length is 0)
            {
                return "";
            }

            return ": " + (text.Length > 600 ? text[^600..] : text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}

/// <summary>A pipe to a broker, seen as the server's process: closing it ends this connection, not the server.</summary>
internal sealed class SharedServerConnection : IProviderProcess
{
    private readonly TaskCompletionSource<int> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ObservedStream _stream;

    internal SharedServerConnection(NamedPipeClientStream pipe)
    {
        _stream = new(pipe, () => _completion.TrySetResult(0));
    }

    public int Id => 0;
    public Stream Input => _stream;
    public Stream Output => _stream;
    public Stream Error { get; } = new MemoryStream([], false);
    public Task<int> Completion => _completion.Task;

    public void KillTree()
    {
        _completion.TrySetResult(0);
        _stream.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        KillTree();
        Error.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The pipe, reporting the end of the connection: a read of nothing, or a failed read or write.</summary>
    private sealed class ObservedStream(Stream inner, Action ended) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read is 0 && buffer.Length > 0)
                {
                    ended();
                }

                return read;
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                ended();
                throw;
            }
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            try
            {
                await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException)
            {
                ended();
                throw;
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ended();
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
