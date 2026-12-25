using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Infrastructure.Processes;
using Harness.Integration.Sync;
using Harness.Ui.Hosting;
using Xunit;

namespace Harness.Integration.Web;

/// <summary><c>harness ui --detach</c> and <c>--stop</c> through the built CLI (TASK-0299).</summary>
[Collection("Provider processes")]
public sealed class UiDetachTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task DetachStartsAServerThatOutlivesTheCommandAndStopEndsIt()
    {
        await using var ui = await Installation.CreateAsync();

        // reading the command's output to its end returns: the server holds none of its handles
        var started = await ui.RunAsync("--detach");

        started.Code.Should().Be(0, started.Error);
        started
            .Output.Should()
            .Contain($"harness ui on http://{ui.Address}/")
            .And.Contain(ui.Files.Log)
            .And.Contain($"harness ui --stop --addr {ui.Address}");
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Harness);
        using var server = ui.Server();
        server.Should().NotBeNull("the record names the running server");

        var stopped = await ui.RunAsync("--stop");

        stopped.Code.Should().Be(0, stopped.Error);
        stopped.Output.Should().Contain("stopped harness ui on http://" + ui.Address);
        server.HasExited.Should().BeTrue();
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Nothing);
        File.Exists(ui.Files.Record).Should().BeFalse();

        var again = await ui.RunAsync("--stop");

        again.Code.Should().Be(0, again.Error);
        again.Output.Should().Contain("no harness ui is running on http://" + ui.Address);
    }

    [Fact]
    public async Task ADescriptorTheCallerPassedOnDoesNotTieTheServerToIt()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows passes the server only the handles it is given.");
        await using var ui = await Installation.CreateAsync();

        // as `$(harness ui --detach 3>&1)`: the command's output ends only when nothing holds that pipe
        var started = await ui.RunAsync(
            "/bin/sh",
            ["-c", "exec dotnet \"$0\" ui --detach --no-open --addr \"$1\" 3>&1", UiFixture.CliPath, ui.Address]
        );

        started.Code.Should().Be(0, started.Error);
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Harness);
        (await ui.RunAsync("--stop")).Code.Should().Be(0);
    }

    [Fact]
    public async Task ASecondDetachStartsNothing()
    {
        await using var ui = await Installation.CreateAsync();
        (await ui.RunAsync("--detach")).Code.Should().Be(0);
        var first = ui.Files.Read()!;

        var second = await ui.RunAsync("--detach");

        second.Code.Should().Be(0, second.Error);
        second
            .Output.Should()
            .Contain("already running")
            .And.Contain("nothing was started")
            .And.Contain("harness ui --stop");
        ui.Files.Read().Should().Be(first);
    }

    [Fact]
    public async Task TwoDetachesAtOnceLeaveOneServer()
    {
        await using var ui = await Installation.CreateAsync();

        var results = await Task.WhenAll(ui.RunAsync("--detach"), ui.RunAsync("--detach"));

        results.Should().OnlyContain(result => result.Code == 0, string.Join('\n', results.Select(r => r.Error)));
        results.Should().ContainSingle(result => result.Output.Contains("already running", StringComparison.Ordinal));
        (await ui.RunAsync("--stop")).Code.Should().Be(0);
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Nothing);
    }

    [Fact]
    public async Task AServerStartedInAConsoleIsUsedByDetachAndLeftAloneByStop()
    {
        await using var ui = await Installation.CreateAsync();
        await using var console = await UiFixture.StartAsync(ui.Fixture, address: ui.Address);

        var detach = await ui.RunAsync("--detach");

        detach.Code.Should().Be(0, detach.Error);
        detach.Output.Should().Contain("already running").And.Contain("Ctrl-C");
        File.Exists(ui.Files.Record).Should().BeFalse();

        var stop = await ui.RunAsync("--stop");

        stop.Code.Should().Be(1);
        stop.Error.Should().Contain("not started with --detach").And.Contain("Ctrl-C").And.Contain("desktop app");
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Harness);
    }

    [Fact]
    public async Task APortHeldByAnotherProgramIsReportedAndNothingStarts()
    {
        await using var ui = await Installation.CreateAsync();
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var serving = RefuseHttpAsync(ui.Port, closing.Token);

        var result = await ui.RunAsync("--detach");

        result.Code.Should().Be(1);
        result.Error.Should().Contain("Something other than harness ui answers at http://" + ui.Address);
        File.Exists(ui.Files.Record).Should().BeFalse();
        ui.Files.IsRunning().Should().BeFalse();
        await closing.CancelAsync();
        await serving;
    }

    [Fact]
    public async Task AServerThatExitsEarlyIsReportedWithItsLastOutput()
    {
        await using var ui = await Installation.CreateAsync();
        // a folder where the server writes its record: it fails before it listens
        Directory.CreateDirectory(ui.Files.Record);

        var result = await ui.RunAsync("--detach");

        result.Code.Should().Be(1);
        result
            .Error.Should()
            .Contain("exited with code 1")
            .And.Contain("Command:")
            .And.Contain("Its last output:\nharness: ")
            .And.Contain(ui.Files.Log);
        ui.Files.IsRunning().Should().BeFalse();
        (await ui.ProbeAsync()).Should().Be(UiServerProbe.Nothing);
    }

    [Fact]
    public async Task ARecordLeftBehindNeverEndsTheProcessThatHasItsId()
    {
        await using var ui = await Installation.CreateAsync();
        using var bystander = Process.GetCurrentProcess();
        Directory.CreateDirectory(ui.Files.Directory);
        // as after a crash: no lock is held, and the id is another process's (here even with its start time)
        var record = new BackgroundServerRecord(
            bystander.Id,
            BackgroundServerRecord.StartOf(bystander),
            "gone",
            "0.0",
            true
        );
        await File.WriteAllTextAsync(ui.Files.Record, record.ToJson().ToJsonString(), Token);

        var stop = await ui.RunAsync("--stop");

        stop.Code.Should().Be(0, stop.Error);
        stop.Output.Should().Contain("no harness ui is running");
        File.Exists(ui.Files.Record).Should().BeFalse();
    }

    [Theory]
    [InlineData("--detach", "--stop")]
    [InlineData("--detach", "--addr=127.0.0.1:0")]
    public async Task WhatCannotBeDoneIsRefused(string first, string second)
    {
        await using var ui = await Installation.CreateAsync();

        var result = await ui.RunAsync(
            [first, second],
            address: second.StartsWith("--addr", StringComparison.Ordinal) ? null : ui.Address
        );

        result.Code.Should().Be(2, result.Output);
    }

    /// <summary>Another program on the port: it listens from the start of the call and answers no HTTP.</summary>
    private static async Task RefuseHttpAsync(int port, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var connection = await listener.AcceptTcpClientAsync(token);
                var stream = connection.GetStream();
                _ = await stream.ReadAsync(new byte[1024], token);
                await stream.WriteAsync("SSH-2.0-other\r\n"u8.ToArray(), token);
                connection.Client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception exception)
                when (exception
                        is OperationCanceledException
                            or IOException
                            or SocketException
                            or InvalidOperationException
                )
            {
                // the test is over, or the caller left
            }
        }
    }

    /// <summary>A throwaway home and configuration, a free port, and no server left behind.</summary>
    private sealed class Installation : IAsyncDisposable
    {
        private Installation(SyncFixture fixture, int port)
        {
            Fixture = fixture;
            Port = port;
        }

        public SyncFixture Fixture { get; }
        public int Port { get; }
        public string Address => "127.0.0.1:" + Port;

        public BackgroundServerFiles Files => new(Path.Combine(Fixture.Global, "ui-servers"), "127.0.0.1-" + Port);

        public static async Task<Installation> CreateAsync()
        {
            var fixture = await SyncFixture.CreateAsync();
            using var free = new TcpListener(IPAddress.Loopback, 0);
            free.Start();
            var port = ((IPEndPoint)free.LocalEndpoint).Port;
            return new(fixture, port);
        }

        public Process? Server() => Files.Read()?.Find();

        public async Task<UiServerProbe> ProbeAsync()
        {
            using var handler = UiProbe.CreateHandler();
            using var probe = new UiProbe(handler);
            return await probe.AskAsync(new Uri("http://" + Address), Token);
        }

        public Task<(int Code, string Output, string Error)> RunAsync(string verb) => RunAsync([verb], Address);

        public Task<(int Code, string Output, string Error)> RunAsync(string[] verbs, string? address) =>
            RunAsync(
                "dotnet",
                [
                    UiFixture.CliPath,
                    "ui",
                    "--no-open",
                    .. verbs,
                    .. address is null ? Array.Empty<string>() : ["--addr", address],
                ]
            );

        public async Task<(int Code, string Output, string Error)> RunAsync(string executable, string[] arguments)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Fixture.DirectoryRoot,
            };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }
            start.Environment["HARNESS_CONFIG_DIR"] = Fixture.Global;
            start.Environment["HOME"] = Fixture.DirectoryRoot;
            start.Environment["USERPROFILE"] = Fixture.DirectoryRoot;
            start.Environment["CLAUDE_CONFIG_DIR"] = Path.Combine(Fixture.DirectoryRoot, "claude");
            start.Environment["CODEX_HOME"] = Path.Combine(Fixture.DirectoryRoot, "codex");
            start.Environment["HARNESS_NUGET_OFFLINE"] = "1";
            start.Environment["HARNESS_NPM_OFFLINE"] = "1";
            start.Environment["HARNESS_PUB_OFFLINE"] = "1";
            start.Environment["HARNESS_AGENT_MODELS_OFFLINE"] = "1";
            start.Environment["HARNESS_UPDATE_OFFLINE"] = "1";
            using var process = Process.Start(start)!;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(Token);
                var error = process.StandardError.ReadToEndAsync(Token);
                await Task.WhenAll(output, error, process.WaitForExitAsync(Token))
                    .WaitAsync(TimeSpan.FromSeconds(90), Token);
                return (process.ExitCode, await output, await error);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            using (var server = Server())
            {
                if (server is not null)
                {
                    server.Kill(entireProcessTree: true);
                    await server.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
            Fixture.Dispose();
        }
    }
}
