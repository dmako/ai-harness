using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Harness.Cli.Ui;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Xunit;

namespace Harness.Unit.Ui;

/// <summary>
/// The limits of <c>harness ui --detach</c> and <c>--stop</c> (TASK-0299), with a program that never answers in the
/// server's place.
/// </summary>
public sealed class UiBackgroundTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("harness-ui-detach-").FullName;
    private readonly StringWriter _output = new(CultureInfo.InvariantCulture);
    private readonly StringWriter _error = new(CultureInfo.InvariantCulture);
    private readonly List<Process> _started = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AServerThatDoesNotAnswerWithinTheLimitIsEnded()
    {
        var address = FreeAddress();
        // the limit is for the server it starts: on a busy machine finding the address free took longer than that
        var started = new TaskCompletionSource();
        var background = new UiBackground(
            _directory,
            (_, _) =>
            {
                started.SetResult();
                return Sleep();
            },
            _output,
            _error,
            _ => { }
        )
        {
            StartTimeout = TimeSpan.FromSeconds(2),
            Clock = new LateClock(started.Task),
        };

        var code = await background.DetachAsync(new UiSettings { Address = address, NoOpen = true }, Token);

        code.Should().Be(1);
        _error.ToString().Should().Contain("did not answer").And.Contain("within 2 s").And.Contain("Command:");
        var files = background.Files(address);
        files.IsRunning().Should().BeFalse();
        File.Exists(files.Record).Should().BeFalse();
        background.Started.Should().NotBeNull();
        await background.Started.Completion.WaitAsync(TimeSpan.FromSeconds(5), Token);
    }

    [Fact]
    public async Task AServerThatIgnoresTheRequestToStopIsKilled()
    {
        var address = FreeAddress();
        var process = Sleeper();
        bool? aliveBefore = null;
        var background = Background(TimeSpan.FromSeconds(2), () =>
        {
            aliveBefore = !process.HasExited;
            return Task.CompletedTask;
        });
        var files = background.Files(address);
        using var held = await HoldAsync(files, process, BackgroundServerRecord.StartOf(process));
        // a killed server's lock goes with it
        var release = process.WaitForExitAsync(Token).ContinueWith(_ => held.Dispose(), TaskScheduler.Default);

        var code = await background.StopAsync(new UiSettings { Address = address }, Token);

        code.Should().Be(0, _error.ToString());
        _output.ToString().Should().Contain("stopped harness ui").And.Contain("did not stop within");
        process.HasExited.Should().BeTrue();
        aliveBefore.Should().BeTrue("the renewal of a token must be over before it is killed");
        await release;
    }

    [Fact]
    public async Task AProcessThatIsNotTheRecordedOneIsNeverKilled()
    {
        var address = FreeAddress();
        var background = Background(TimeSpan.FromSeconds(1));
        var files = background.Files(address);
        var process = Sleeper();
        // the id is that of a process started at another time: it is not the server
        using var held = await HoldAsync(files, process, "1");

        var code = await background.StopAsync(new UiSettings { Address = address }, Token);

        code.Should().Be(1);
        _error.ToString().Should().Contain("did not stop");
        process.HasExited.Should().BeFalse();
    }

    public void Dispose()
    {
        foreach (var process in _started)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            process.Dispose();
        }
        _output.Dispose();
        _error.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private UiBackground Background(TimeSpan limit, Func<Task>? beforeKill = null) =>
        new(_directory, (_, _) => Sleep(), _output, _error, _ => { })
        {
            StartTimeout = limit,
            StopTimeout = limit,
            BeforeKill = beforeKill ?? (() => Task.CompletedTask),
        };

    private static ProviderProcessOptions Sleep() =>
        OperatingSystem.IsWindows() ? new("ping", ["-n", "120", "127.0.0.1"]) : new("sleep", ["120"]);

    private Process Sleeper()
    {
        var options = Sleep();
        var start = new ProcessStartInfo(options.Command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (var argument in options.Arguments)
        {
            start.ArgumentList.Add(argument);
        }
        var process = Process.Start(start)!;
        _started.Add(process);
        return process;
    }

    /// <summary>A server's lock and record, held by this test for the process given.</summary>
    private static async Task<FileStream> HoldAsync(BackgroundServerFiles files, Process process, string startedAt)
    {
        Directory.CreateDirectory(files.Directory);
        var held = new FileStream(files.Lock, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var record = new BackgroundServerRecord(process.Id, startedAt, "instance", "0.0", true);
        await File.WriteAllTextAsync(files.Record, record.ToJson().ToJsonString(), Token);
        return held;
    }

    private static string FreeAddress() =>
        "127.0.0.1:" + FreePort.Next().ToString(System.Globalization.CultureInfo.InvariantCulture);
}
