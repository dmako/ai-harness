using System.Diagnostics;
using System.Globalization;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Harness.Ui.Hosting;
using Harness.Web;

namespace Harness.Cli.Ui;

/// <summary>
/// <c>harness ui --detach</c> and <c>--stop</c> (TASK-0299): one background harness ui per address, known by the lock
/// it holds and the record it writes in <paramref name="directory"/> (see <see cref="BackgroundServerFiles"/>).
/// </summary>
/// <param name="directory">Where the servers keep their files.</param>
/// <param name="server">The command of a server for an address and the name of this run.</param>
/// <param name="output">What happened.</param>
/// <param name="error">Why it did not.</param>
/// <param name="open">Opens the browser at an address.</param>
internal sealed class UiBackground(
    string directory,
    Func<string, string, ProviderProcessOptions> server,
    TextWriter output,
    TextWriter error,
    Action<string> open
)
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(100);

    /// <summary>How the wait for a server just started ended.</summary>
    private enum Start
    {
        /// <summary>It answers.</summary>
        Up,

        /// <summary>It exited and another harness ui answers: two were started together.</summary>
        Taken,

        /// <summary>It exited and nothing usable answers.</summary>
        Exited,

        /// <summary>The limit passed.</summary>
        Late,
    }

    /// <summary>How long a server may take to answer: one started now, or one that listens but is still silent.</summary>
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a server asked to stop may take before it is killed.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Waits for what a server that did not stop in time must not be killed in: the renewal of a token.</summary>
    public Func<Task> BeforeKill { get; init; } = () => Task.CompletedTask;

    /// <summary>What <see cref="StartTimeout"/> is measured with.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    // as long as another --detach can take: the wait for a silent listener, then for the server it starts
    private TimeSpan CommandWait => StartTimeout + StartTimeout + StopTimeout;

    /// <summary>The server <see cref="DetachAsync"/> started.</summary>
    public BackgroundServerProcess? Started { get; private set; }

    /// <summary>The files of the background server on <paramref name="address"/>.</summary>
    public BackgroundServerFiles Files(string address) => Target.Parse(directory, address).Files;

    /// <summary>Starts a server in the background and returns once it answers, unless one already does.</summary>
    public async Task<int> DetachAsync(UiSettings settings, CancellationToken token)
    {
        var target = Target.Parse(directory, settings.Address);
        using var command = await target.Files.LockCommandAsync(CommandWait, token);
        if (command is null)
        {
            return await FailAsync(Busy(target));
        }

        return await SettledAsync(target, token) switch
        {
            UiServerProbe.Harness => await RunningAsync(target, settings),
            UiServerProbe.Foreign => await FailAsync(
                $"Something other than harness ui answers at {target.Url}: nothing was started. Stop the program "
                    + "using that port, or give another address with --addr."
            ),
            UiServerProbe.Silent => await FailAsync(
                $"Something listens at {target.Url} but did not answer within {Seconds(StartTimeout)}: nothing was "
                    + "started."
            ),
            _ => await StartAsync(target, settings, token),
        };
    }

    /// <summary>Ends the background server on the address, and no other.</summary>
    public async Task<int> StopAsync(UiSettings settings, CancellationToken token)
    {
        var target = Target.Parse(directory, settings.Address);
        using var command = await target.Files.LockCommandAsync(CommandWait, token);
        if (command is null)
        {
            return await FailAsync(Busy(target));
        }

        if (!target.Files.IsRunning())
        {
            return await NoneAsync(target, token);
        }

        var record = await RecordAsync(target.Files, token);
        if (record is null)
        {
            return target.Files.IsRunning()
                ? await FailAsync(
                    $"A background harness ui holds {target.Url} but its record {target.Files.Record} cannot be "
                        + "read: nothing was stopped."
                )
                : await NoneAsync(target, token);
        }

        return await EndAsync(target, record, token);
    }

    private async Task<int> EndAsync(Target target, BackgroundServerRecord record, CancellationToken token)
    {
        // held from before the request, so that the wait is for this very process to end
        using var process = record.Find();
        target.Files.RequestStop(record.Instance);
        if (await target.Files.WaitStoppedAsync(StopTimeout, token))
        {
            await ExitedAsync(process, token);
            target.Files.Clear();
            await WriteAsync($"stopped harness ui on {target.Url}");
            return 0;
        }

        if (process is null)
        {
            return await FailAsync(
                $"The background harness ui on {target.Url} did not stop within {Seconds(StopTimeout)}, and process "
                    + $"{record.Pid} is not the one it recorded: nothing was killed."
            );
        }

        await BeforeKill();
        Kill(process);
        await ExitedAsync(process, token);
        if (!await target.Files.WaitStoppedAsync(StopTimeout, token))
        {
            return await FailAsync($"The background harness ui on {target.Url} could not be ended.");
        }

        target.Files.Clear();
        await WriteAsync($"stopped harness ui on {target.Url} (killed: it did not stop within {Seconds(StopTimeout)})");
        return 0;
    }

    /// <summary>
    /// Ends the server alone: the agent hosts and shared servers it started go on, as when Ctrl-C ends it.
    /// </summary>
    private static void Kill(Process process)
    {
        try
        {
            process.Kill();
        }
        catch (Exception exception)
            when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // it is ending by itself; the wait that follows tells
        }
    }

    /// <summary>--stop where no background server runs: says what answers there, and leaves it.</summary>
    private async Task<int> NoneAsync(Target target, CancellationToken token)
    {
        target.Files.Clear();
        var none = $"no harness ui is running on {target.Url}";
        switch (await AskAsync(target, StartTimeout, null, token))
        {
            case UiServerProbe.Harness:
                return await FailAsync(
                    $"harness ui on {target.Url} was not started with --detach, so --stop leaves it running. Stop it "
                        + "with Ctrl-C in its console, or close the desktop app that started it."
                );
            case UiServerProbe.Silent:
                return await FailAsync(
                    $"Something listens at {target.Url} but does not answer. No background harness ui is recorded for "
                        + "it, so nothing was stopped."
                );
            case UiServerProbe.Foreign:
                await WriteAsync(none + " (another program answers there and was left alone)");
                return 0;
            default:
                await WriteAsync(none);
                return 0;
        }
    }

    /// <summary>
    /// What is on the address. A background server that holds it without answering yet (its --detach was
    /// interrupted) or any more (it is stopping) is waited for.
    /// </summary>
    private async Task<UiServerProbe> SettledAsync(Target target, CancellationToken token)
    {
        var since = Clock.GetTimestamp();
        while (true)
        {
            var left = StartTimeout - Clock.GetElapsedTime(since);
            var answer = await AskAsync(target, left, null, token);
            if (answer is not UiServerProbe.Nothing || !target.Files.IsRunning())
            {
                return answer;
            }

            if (left <= TimeSpan.Zero)
            {
                return UiServerProbe.Silent;
            }

            await Task.Delay(Pause, token);
        }
    }

    private async Task<int> RunningAsync(Target target, UiSettings settings)
    {
        await WriteAsync($"harness ui is already running on {target.Url}; nothing was started.");
        await WriteAsync(
            target.Files.IsRunning()
                ? $"Log: {target.Files.Log}\nStop it with: {StopCommand(settings.Address)}"
                : "It was not started with --detach: stop it with Ctrl-C in its console, or close the desktop app that "
                    + "started it."
        );
        Open(target, settings);
        return 0;
    }

    private async Task<int> StartAsync(Target target, UiSettings settings, CancellationToken token)
    {
        target.Files.Clear();
        var instance = Guid.NewGuid().ToString("N");
        var options = server(settings.Address, instance);
        var process = BackgroundServerProcess.Start(
            options with
            {
                WorkingDirectory = target.Files.Directory,
                AllowDetachedChildren = true,
            },
            target.Files.Log
        );
        Started = process;
        var up = false;
        try
        {
            var start = await AnswerAsync(target, process, instance, token);
            if (start is Start.Up)
            {
                up = true;
                await WriteAsync(
                    $"harness ui on {target.Url} (in the background)\nLog: {target.Files.Log}\n"
                        + $"Stop it with: {StopCommand(settings.Address)}"
                );
                Open(target, settings);
                return 0;
            }

            // another harness ui took the port first: as good
            if (start is Start.Taken)
            {
                return await RunningAsync(target, settings);
            }

            var what =
                start is Start.Late
                    ? $"harness ui did not answer at {target.Url} within {Seconds(StartTimeout)}."
                    : $"harness ui exited with code {await process.Completion} before it answered at {target.Url}.";
            await process.KillAsync();
            return await FailAsync(Failure(what, options, target.Files));
        }
        finally
        {
            if (!up)
            {
                await process.KillAsync();
                if (!target.Files.IsRunning())
                {
                    target.Files.Clear();
                }
            }
        }
    }

    private async Task<Start> AnswerAsync(
        Target target,
        BackgroundServerProcess process,
        string instance,
        CancellationToken token
    )
    {
        var since = Clock.GetTimestamp();
        while (true)
        {
            // read before asking: once it has exited, an answer comes from another server
            var exited = process.Completion.IsCompleted;
            var answer = await AskAsync(
                target,
                StartTimeout - Clock.GetElapsedTime(since),
                exited ? null : process.Completion,
                token
            );
            if (exited)
            {
                return answer is UiServerProbe.Harness ? Start.Taken : Start.Exited;
            }

            // the record tells its answer from another server's on the same port
            if (
                answer is UiServerProbe.Harness
                && target.Files.Read() is { Listening: true } record
                && record.Instance == instance
            )
            {
                return Start.Up;
            }

            if (Clock.GetElapsedTime(since) >= StartTimeout)
            {
                return Start.Late;
            }

            await Task.Delay(Pause, token);
        }
    }

    /// <summary>
    /// Asks once and waits for that answer for <paramref name="limit"/> (at least a moment), or until
    /// <paramref name="exit"/> ends: then Silent.
    /// </summary>
    private async Task<UiServerProbe> AskAsync(Target target, TimeSpan limit, Task? exit, CancellationToken token)
    {
        using var handler = UiProbe.CreateHandler();
        using var probe = new UiProbe(handler);
        var shortest = TimeSpan.FromSeconds(1);
        using var late = new CancellationTokenSource(limit > shortest ? limit : shortest, Clock);
        using var abandon = CancellationTokenSource.CreateLinkedTokenSource(token, late.Token);
        var asked = probe.AskAsync(new Uri(target.Url), abandon.Token);
        if (exit is not null && await Task.WhenAny(asked, exit) == exit)
        {
            await abandon.CancelAsync();
        }

        try
        {
            return await asked;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return UiServerProbe.Silent;
        }
    }

    /// <summary>The running server's record, which it writes right after it takes its lock.</summary>
    private async Task<BackgroundServerRecord?> RecordAsync(BackgroundServerFiles files, CancellationToken token)
    {
        var since = Stopwatch.GetTimestamp();
        var record = files.Read();
        while (record is null && files.IsRunning() && Stopwatch.GetElapsedTime(since) < StopTimeout)
        {
            await Task.Delay(Pause, token);
            record = files.Read();
        }

        return record;
    }

    private static async Task ExitedAsync(Process? process, CancellationToken token)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(5), token);
        }
        catch (TimeoutException)
        {
            // its lock is free, so it serves no more; the system ends it in its own time
        }
    }

    private static string Failure(string what, ProviderProcessOptions options, BackgroundServerFiles files)
    {
        var lines = files.LastLines();
        return $"{what}\nCommand: {options.Command} {string.Join(' ', options.Arguments)}\nLog: {files.Log}"
            + (lines.Count > 0 ? "\nIts last output:\n" + string.Join('\n', lines) : "\nIt printed nothing.");
    }

    private void Open(Target target, UiSettings settings)
    {
        if (!settings.NoOpen)
        {
            open(target.Url);
        }
    }

    private static string StopCommand(string address) =>
        address == UiHost.DefaultAddress ? "harness ui --stop" : "harness ui --stop --addr " + address;

    private static string Busy(Target target) =>
        $"Another harness ui --detach or --stop is still working on {target.Url}.";

    private static string Seconds(TimeSpan time) =>
        time.TotalSeconds.ToString("0", CultureInfo.InvariantCulture) + " s";

    private Task WriteAsync(string text) => output.WriteLineAsync(text.AsMemory(), CancellationToken.None);

    private async Task<int> FailAsync(string message)
    {
        await error.WriteLineAsync(("harness: " + message).AsMemory(), CancellationToken.None);
        return 1;
    }

    /// <summary>A background server's address: where it answers and where it keeps its files.</summary>
    private sealed record Target(string Url, BackgroundServerFiles Files)
    {
        public static Target Parse(string directory, string address)
        {
            var (ip, port) = UiHost.ParseAddress(address);
            if (port is 0)
            {
                throw new ArgumentException(
                    "--detach and --stop need a port other than 0: --stop finds the server by its address",
                    nameof(address)
                );
            }

            // localhost and 127.0.0.1 are one server
            var name = $"{ip}-{port.ToString(CultureInfo.InvariantCulture)}".Replace(':', '_');
            return new(new UriBuilder("http", ip.ToString(), port).Uri.AbsoluteUri, new(directory, name));
        }
    }
}
