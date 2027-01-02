using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Providers;
using Harness.Infrastructure.Processes;
using Harness.Infrastructure.Processes.Shared;
using Harness.Integration.Sync;
using Harness.Integration.Web;
using Harness.Providers.Mcp;
using ModelContextProtocol.Client;
using Xunit;

namespace Harness.Integration.Providers;

/// <summary>A shared provider server: one server process per key for every harness process, kept by its broker.</summary>
public sealed class SharedServerTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoMcpSessionsShareOneServerThatLoadsOnceOutlivesThemAndIsListedAndStopped()
    {
        using var fixture = new ProviderFixture();
        var config = Path.Combine(fixture.Root, "config");
        var project = Path.Combine(fixture.Root, "project");
        var data = Path.Combine(fixture.Root, "data");
        Directory.CreateDirectory(config);
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(data);
        var starts = Path.Combine(fixture.Root, "starts.log");
        var calls = Path.Combine(fixture.Root, "calls.log");
        await File.WriteAllTextAsync(Path.Combine(data, "workspace_load.json"), """{"workspaceId":"ws-1"}""", Token);
        await File.WriteAllTextAsync(
            Path.Combine(data, "refs.json"),
            """{"items":[{"name":"Handle","path":"src/Handler.cs","line":12}]}""",
            Token
        );
        await File.WriteAllTextAsync(
            Path.Combine(config, "config.toml"),
            $"""
            [providers.fake]
            type = "mcp"
            command = "dotnet"
            args = ['{ProviderFixture.Worker}', "normal", '{data}']
            shared = true
            env = {"{"} HARNESS_PROVIDER_STARTS = '{starts}', HARNESS_PROVIDER_CALLS = '{calls}' {"}"}

            [providers.fake.load]
            tool = "workspace_load"
            args = {"{"} path = "{"{root}"}" {"}"}
            value = "workspaceId"

            [providers.fake.capabilities."code.references"]
            tool = "refs"
            args = {"{"} ws = "{"{load}"}", name = "{"{query}"}" {"}"}
            items = "items"
            fields = {"{"} name = "name", path = "path", start_line = "line" {"}"}
            evidence = "exact"
            """,
            Token
        );
        try
        {
            await using (var first = await SessionAsync(config, project))
            await using (var second = await SessionAsync(config, project))
            {
                var answers = await Task.WhenAll(ReferencesAsync(first), ReferencesAsync(second));
                answers.Should().AllSatisfy(answer => answer.Should().Contain("\"Handle\"").And.Contain("\"fake\""));
            }

            Lines(starts).Should().ContainSingle("both sessions talk to one server process");
            Lines(calls).Count(call => call is "workspace_load").Should().Be(1, "the server loads once");
            Lines(calls).Count(call => call is "refs").Should().Be(2);

            // The sessions ended; the server did not.
            var server = int.Parse(Lines(starts)[0], System.Globalization.CultureInfo.InvariantCulture);
            Alive(server).Should().BeTrue();
            var listed = await CliAsync(config, project, "providers", "sessions", "--json");
            listed.Code.Should().Be(0, listed.Error);
            var shared = JsonNode.Parse(listed.Output)!["shared"]!.AsArray().Should().ContainSingle().Subject!;
            shared["provider"]!.GetValue<string>().Should().Be("fake");
            shared["state"]!.GetValue<string>().Should().Be("ready");
            shared["loads"]!.GetValue<int>().Should().Be(1);
            var key = shared["id"]!.GetValue<string>();
            (await CliAsync(config, project, "providers", "sessions")).Output.Should().Contain("fake (shared): ready");

            await using (var third = await SessionAsync(config, project))
            {
                (await ReferencesAsync(third)).Should().Contain("\"Handle\"");
            }

            Lines(starts).Should().ContainSingle("a later session finds the server warm");
            Lines(calls).Count(call => call is "workspace_load").Should().Be(1);

            var stopped = await CliAsync(config, project, "providers", "sessions", "stop", key[..8]);
            stopped.Code.Should().Be(0, stopped.Error);
            stopped.Output.Should().Contain("Stopped " + key[..8]);
            await ProviderFixture.EventuallyAsync(() => !Alive(server));
            await ProviderFixture.EventuallyAsync(() =>
                new SharedServerFiles(Path.Combine(config, "shared-servers")).Running().Count is 0
            );
        }
        finally
        {
            Kill(new SharedServerFiles(Path.Combine(config, "shared-servers")));
        }
    }

    [Fact]
    public async Task AStoppedSharedServerStartsAgainOnAnyMcpCallAndOnHarnessSyncWithItsLoadReplayed()
    {
        using var sync = await SyncFixture.CreateAsync();
        using var fixture = new ProviderFixture();
        var config = sync.Global;
        var project = sync.Root;
        var data = fixture.Root;
        var starts = Path.Combine(data, "starts.log");
        var calls = Path.Combine(data, "calls.log");
        var files = new SharedServerFiles(Path.Combine(config, "shared-servers"));
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("refs.json", """{"items":[{"name":"Handle","path":"src/Handler.cs","line":12}]}""");
        await File.AppendAllTextAsync(
            Path.Combine(config, "config.toml"),
            $"""

            [providers.fake]
            type = "mcp"
            command = "dotnet"
            args = ['{ProviderFixture.Worker}', "normal", '{data}']
            shared = true
            env = {"{"} HARNESS_PROVIDER_STARTS = '{starts}', HARNESS_PROVIDER_CALLS = '{calls}' {"}"}

            [providers.fake.load]
            tool = "workspace_load"
            args = {"{"} path = "{"{root}"}" {"}"}
            value = "workspaceId"

            [providers.fake.capabilities."code.references"]
            tool = "refs"
            args = {"{"} ws = "{"{load}"}", name = "{"{query}"}" {"}"}
            items = "items"
            fields = {"{"} name = "name", path = "path", start_line = "line" {"}"}
            evidence = "exact"
            """,
            Token
        );
        int Loads() => Lines(calls).Count(call => call is "workspace_load");
        async Task StopAsync()
        {
            foreach (var record in files.Running())
            {
                _ = await SharedServers.ControlAsync(record.Key, "stop", Token);
            }

            await ProviderFixture.EventuallyAsync(() => files.Running().Count is 0, TimeSpan.FromSeconds(20));
        }

        try
        {
            await using (var session = await SessionAsync(config, project))
            {
                (await ReferencesAsync(session)).Should().Contain("\"Handle\"");
                Lines(starts).Should().ContainSingle();
                Loads().Should().Be(1);

                // the broker stops, as after idle_minutes without a question; its next load is held back
                await StopAsync();
                fixture.Write("workspace_load.gate", "");
                // past the restart backoff the ended connection set (an idle stop is long past by the next call)
                await Task.Delay(TimeSpan.FromSeconds(1), Token);

                // a call that is no provider question starts it, and answers without waiting for it
                (await session.CallToolAsync("ping", cancellationToken: Token)).IsError.Should().NotBe(true);
                await ProviderFixture.EventuallyAsync(() => Lines(starts).Length is 2, TimeSpan.FromSeconds(30));
                await ProviderFixture.EventuallyAsync(() => Loads() is 2, TimeSpan.FromSeconds(30));

                // a burst of calls during the start and after it starts nothing more
                await Task.WhenAll(
                    Enumerable.Range(0, 5).Select(_ => session.CallToolAsync("ping", cancellationToken: Token).AsTask())
                );
                Lines(starts).Should().HaveCount(2);
                File.Delete(Path.Combine(data, "workspace_load.gate"));
            }

            // stopped again: harness sync (as the Git hooks run it) starts it, and the broker replays the load
            await StopAsync();
            var synced = await CliAsync(config, project, "sync");
            synced.Code.Should().Be(0, synced.Error);
            await ProviderFixture.EventuallyAsync(() => Lines(starts).Length is 3, TimeSpan.FromSeconds(30));
            await ProviderFixture.EventuallyAsync(() => Loads() is 3, TimeSpan.FromSeconds(30));
            files.Running().Should().ContainSingle();
        }
        finally
        {
            Kill(files);
        }
    }

    [Fact]
    public async Task HarnessUiListsAStoppedSharedProviderAndStartStartsItAndLoadsItsWorkspaceOnce()
    {
        using var sync = await SyncFixture.CreateAsync();
        using var fixture = new ProviderFixture();
        var config = sync.Global;
        var data = fixture.Root;
        var starts = Path.Combine(data, "starts.log");
        var calls = Path.Combine(data, "calls.log");
        var files = new SharedServerFiles(Path.Combine(config, "shared-servers"));
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        // the load is held back until the requests are answered
        fixture.Write("workspace_load.gate", "");
        await File.AppendAllTextAsync(
            Path.Combine(config, "config.toml"),
            $"""

            [providers.fake]
            type = "mcp"
            command = "dotnet"
            args = ['{ProviderFixture.Worker}', "normal", '{data}']
            shared = true
            env = {"{"} HARNESS_PROVIDER_STARTS = '{starts}', HARNESS_PROVIDER_CALLS = '{calls}' {"}"}

            [providers.fake.load]
            tool = "workspace_load"
            args = {"{"} path = "{"{root}"}" {"}"}
            value = "workspaceId"

            [providers.fake.capabilities."code.references"]
            tool = "refs"
            args = {"{"} ws = "{"{load}"}", name = "{"{query}"}" {"}"}
            items = "items"
            fields = {"{"} name = "name", path = "path", start_line = "line" {"}"}
            evidence = "exact"
            """,
            Token
        );
        try
        {
            await using var server = await UiFixture.StartAsync(sync);
            var id = (string)(await UiTests.ProjectsAsync(server.Client))["projects"]![0]!["id"]!;
            var path = "/api/shared-servers?project=" + id;
            var stopped = (await UiTests.ReadAsync(server.Client, path))["servers"]!.AsArray().Single()!;
            (
                (string?)stopped["provider"],
                (string?)stopped["state"],
                (bool?)stopped["startable"],
                (string?)stopped["project_id"]
            )
                .Should()
                .Be(("fake", "stopped", true, id));
            File.Exists(starts).Should().BeFalse("listing starts nothing");

            var body = new JsonObject { ["project"] = id, ["provider"] = "fake" }.ToJsonString();
            var started = await UiWriteTests.PostAsync(server.Client, "/api/shared-servers/start", body);
            ((bool?)started["started"]).Should().BeTrue();
            // a second Start while the first is under way starts nothing
            ((bool?)(await UiWriteTests.PostAsync(server.Client, "/api/shared-servers/start", body))["started"])
                .Should()
                .BeFalse();
            File.Delete(Path.Combine(data, "workspace_load.gate"));

            await ProviderFixture.EventuallyAsync(() => files.Running().Count is 1, TimeSpan.FromSeconds(30));
            await ProviderFixture.EventuallyAsync(
                () => Lines(calls).Count(call => call is "workspace_load") is 1,
                TimeSpan.FromSeconds(30)
            );
            var running = (await UiTests.ReadAsync(server.Client, path))["servers"]!.AsArray().Single()!;
            ((string?)running["provider"], (string?)running["id"]).Should().Be(("fake", files.Running()[0].Key));
            running["startable"].Should().BeNull("a running server has Restart and Stop");
            var loaded = Stopwatch.StartNew();
            while (
                (string?)(await UiTests.ReadAsync(server.Client, path))["servers"]![0]!["workspace"]?["state"]
                    is not "ready"
            )
            {
                loaded.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30), "the workspace loads");
                await Task.Delay(200, Token);
            }

            // Start on a running server does nothing more
            var again = await UiWriteTests.PostAsync(server.Client, "/api/shared-servers/start", body);
            ((bool?)again["started"], (string?)again["state"]).Should().Be((false, "running"));
            await Task.Delay(TimeSpan.FromSeconds(1), Token);
            Lines(starts).Should().ContainSingle();
            Lines(calls).Count(call => call is "workspace_load").Should().Be(1);
        }
        finally
        {
            Kill(files);
        }
    }

    [Fact]
    public async Task TheBrokerLoadsOncePerServerProcessRestartsPastItsMemoryBoundAndOnRequest()
    {
        using var fixture = new ProviderFixture();
        var (options, starts, calls) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var brokers = new SharedServers(files, new("not-started", []));
        using var host = new SharedServerHost(options, files, TextWriter.Null, check: TimeSpan.FromMilliseconds(100));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = host.RunAsync(stop.Token);
        try
        {
            await using (var first = await ClientAsync(brokers, options))
            await using (var second = await ClientAsync(brokers, options))
            {
                (await LoadAsync(first)).Should().Be("ws-1");
                (await LoadAsync(second)).Should().Be("ws-1");
                (await first.CallToolAsync("refs", Arguments(), Token)).IsError.Should().NotBe(true);
                Lines(calls).Should().Equal("workspace_load", "refs");
                files.Read(options.Shared!.Key)!.Clients.Should().Be(2);

                // restart on request: the server process ends, the connections close, the next ones load again
                (await SharedServers.ControlAsync(options.Shared.Key, "restart", Token))!["ok"]!
                    .GetValue<bool>()
                    .Should()
                    .BeTrue();
                await first.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
                await second.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }

            await using (var again = await ClientAsync(brokers, options))
            {
                (await LoadAsync(again)).Should().Be("ws-1");
            }

            Lines(starts).Should().HaveCount(2);
            Lines(calls).Count(call => call is "workspace_load").Should().Be(2);
            files.Read(options.Shared.Key)!.Restarts.Should().Be(1);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }

        File.Exists(files.Record(options.Shared.Key)).Should().BeFalse("a stopped broker leaves no record");

        // past the memory bound (one byte here) the server is restarted as soon as nothing waits for it
        var (bounded, boundedStarts, _) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 1);
        using var boundedHost = new SharedServerHost(
            bounded,
            files,
            TextWriter.Null,
            check: TimeSpan.FromMilliseconds(100)
        );
        using var boundedStop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var boundedRunning = boundedHost.RunAsync(boundedStop.Token);
        try
        {
            // the server starts with the first connection's initialize; the bound ends it before or after the load,
            // whenever nothing waits for it, and with it the connection
            await using (var client = await ClientAsync(brokers, bounded))
            {
                await client.Completion.WaitAsync(TimeSpan.FromSeconds(10), Token);
            }

            await ProviderFixture.EventuallyAsync(() => files.Read(bounded.Shared!.Key)?.Restarts > 0);
            Lines(boundedStarts).Should().ContainSingle();
        }
        finally
        {
            await boundedStop.CancelAsync();
            await boundedRunning;
        }
    }

    [Fact]
    public async Task EveryServerTheBrokerStartsHasTheLastLoadReplayedAndALoadAskedMeanwhileWaitsForIt()
    {
        using var fixture = new ProviderFixture();
        var (options, _, calls) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        var key = options.Shared!.Key;
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var brokers = new SharedServers(files, new("not-started", []));
        var logPath = Path.Combine(fixture.Root, "broker.log");
        await using var logFile = new StreamWriter(
            new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite)
        )
        {
            AutoFlush = true,
        };
        var log = TextWriter.Synchronized(logFile);
        string Log()
        {
            using var reader = new StreamReader(
                new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)
            );
            return reader.ReadToEnd();
        }

        int Loads() => Lines(calls).Count(call => call is "workspace_load");

        await RunBrokerAsync(options, files, log, async () =>
        {
            await using (var client = await ClientAsync(brokers, options))
            {
                (await LoadAsync(client)).Should().Be("ws-1");
            }

            (await File.ReadAllTextAsync(files.Load(key), Token)).Should().Be("""{"path":"x"}""");
            files.Read(key)!.LoadedAt.Should().NotBeNull();
            Log().Should().NotContain("replaying", "the first server of a key has nothing to replay");

            // a restarted server gets the load replayed; a load asked while it runs waits for it
            fixture.Write("workspace_load.gate", "");
            await SharedServers.ControlAsync(key, "restart", Token);
            await ProviderFixture.EventuallyAsync(() =>
                files.Read(key) is { Restarts: 1, ServerPid: 0, LoadedAt: null }
            );
            await using (var client = await ClientAsync(brokers, options))
            {
                var load = LoadAsync(client);
                await ProviderFixture.EventuallyAsync(() => Loads() is 2);
                load.IsCompleted.Should().BeFalse("it waits for the replay, which is held back");
                File.Delete(Path.Combine(fixture.Root, "workspace_load.gate"));
                (await load).Should().Be("ws-1");
            }

            Loads().Should().Be(2, "the replay answered the load asked meanwhile");
            files.Read(key)!.LoadedAt.Should().NotBeNull();
            // the replay is logged once its answer is handed out, so the line can follow the joined load
            await ProviderFixture.EventuallyAsync(() =>
                Log().Contains("replayed workspace_load in", StringComparison.Ordinal)
            );
            Log().Should().Contain("""replaying the last workspace_load {"path":"x"}""");
        });

        // a broker started after the last one stopped (idle) replays it too, with no load asked
        await RunBrokerAsync(options, files, log, async () =>
        {
            await using var client = await ClientAsync(brokers, options);
            await ProviderFixture.EventuallyAsync(() => files.Read(key)?.LoadedAt is not null);
            Loads().Should().Be(3);
            (await LoadAsync(client)).Should().Be("ws-1");
            Loads().Should().Be(3);
        });

        // a failed replay is logged and dropped: the next load asks the server itself and reports its error
        fixture.Write("workspace_load.json", """{"error":true,"message":"the solution is gone"}""");
        fixture.Write("workspace_load.error", "");
        await RunBrokerAsync(options, files, log, async () =>
        {
            await using var client = await ClientAsync(brokers, options);
            await ProviderFixture.EventuallyAsync(() =>
                Log().Contains("replaying workspace_load failed", StringComparison.Ordinal)
            );
            Log().Should().Contain("the solution is gone");
            files.Read(key)!.LoadedAt.Should().BeNull();
            (await client.CallToolAsync("workspace_load", Arguments(), Token)).IsError.Should().BeTrue();
            Loads().Should().Be(5, "the replay and then the load asked");
        });
    }

    [Fact]
    public async Task BackgroundCallsOfOneProcessWaitForTheQuestionsOfAnother()
    {
        using var fixture = new ProviderFixture();
        var (options, _, calls) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        fixture.Write("dead.json", """{"items":[]}""");
        fixture.Write("types.json", """{"items":[]}""");
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var brokers = new SharedServers(files, new("not-started", []));
        await RunBrokerAsync(options, files, TextWriter.Null, async () =>
        {
            await using var agent = await ClientAsync(brokers, options);
            await using var measurer = await ClientAsync(brokers, options);

            // nothing is asked: a background call goes through, its mark kept from the server
            (await measurer.CallInBackgroundAsync("dead", Arguments(), Token)).IsError.Should().NotBe(true);

            // a call the server already has is left to finish while a question comes
            fixture.Write("dead.gate", "");
            var running = measurer.CallInBackgroundAsync("dead", Arguments(), Token);
            await ProviderFixture.EventuallyAsync(() => Lines(calls).Length is 2);
            await agent.QuestionAsync("1", true, Token);
            (await agent.CallToolAsync("refs", Arguments(), Token)).IsError.Should().NotBe(true);
            Lines(calls).Should().Equal("dead", "dead", "refs");

            // new ones wait, also between the question's calls and after the running one has ended
            using var given = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var held = measurer.CallInBackgroundAsync("types", Arguments(), Token);
            var cancelled = measurer.CallInBackgroundAsync("dead", Arguments(), given.Token);
            File.Delete(Path.Combine(fixture.Root, "dead.gate"));
            (await running).IsError.Should().NotBe(true);
            (await agent.CallToolAsync("refs", Arguments(), Token)).IsError.Should().NotBe(true);
            Lines(calls).Should().Equal("dead", "dead", "refs", "refs");
            held.IsCompleted.Should().BeFalse();
            await given.CancelAsync();
            await cancelled.Awaiting(call => call).Should().ThrowAsync<OperationCanceledException>();
            measurer.Alive.Should().BeTrue("a cancelled call costs no connection");
            // the broker has read the cancellation once it answers what the connection sent after it
            _ = await measurer.ListToolsAsync(Token);

            await agent.QuestionAsync("1", false, Token);
            (await held).IsError.Should().NotBe(true);
            Lines(calls).Should().Equal("dead", "dead", "refs", "refs", "types");

            // a session that ends in the middle of a question holds nothing back
            await agent.QuestionAsync("2", true, Token);
            _ = await agent.ListToolsAsync(Token);
            held = measurer.CallInBackgroundAsync("types", Arguments(), Token);
            await agent.DisposeAsync();
            (await held).IsError.Should().NotBe(true);
        });
    }

    /// <summary>Runs a broker for <paramref name="options"/> while <paramref name="body"/> runs, then stops it.</summary>
    private static async Task RunBrokerAsync(
        ProviderProcessOptions options,
        SharedServerFiles files,
        TextWriter log,
        Func<Task> body,
        bool measuring = false
    )
    {
        using var host = new SharedServerHost(
            options,
            files,
            log,
            check: TimeSpan.FromMilliseconds(100),
            measuring: measuring
        );
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = host.RunAsync(stop.Token);
        try
        {
            await ProviderFixture.EventuallyAsync(() => File.Exists(files.Record(options.Shared!.Key)));
            await body();
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    /// <summary>
    /// On Windows a process started at the same moment inherits the server's output and keeps it open: the broker took
    /// a killed server for a running one until that process ended.
    /// </summary>
    [Fact]
    public async Task ARestartedServerIsGoneAlthoughItsOutputDoesNotEnd()
    {
        using var fixture = new ProviderFixture();
        var (options, starts, _) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        var key = options.Shared!.Key;
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        using var host = new SharedServerHost(
            options,
            files,
            TextWriter.Null,
            new OpenEndedFactory(),
            TimeSpan.FromMilliseconds(100)
        );
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = host.RunAsync(stop.Token);
        try
        {
            await ProviderFixture.EventuallyAsync(() => File.Exists(files.Record(key)));
            var brokers = new SharedServers(files, new("not-started", []));
            await using (var client = await ClientAsync(brokers, options))
            {
                (await LoadAsync(client)).Should().Be("ws-1");
            }

            await SharedServers.ControlAsync(key, "restart", Token);

            await ProviderFixture.EventuallyAsync(() => files.Read(key) is { Restarts: 1, ServerPid: 0 });
            await using (var client = await ClientAsync(brokers, options))
            {
                (await LoadAsync(client)).Should().Be("ws-1");
            }

            Lines(starts).Should().HaveCount(2);
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    /// <summary>Starts real processes whose output never says that it ended.</summary>
    private sealed class OpenEndedFactory : IProviderProcessFactory
    {
        public IProviderProcess Start(ProviderProcessOptions options) =>
            new OpenEndedProcess(new ProviderProcessFactory().Start(options));
    }

    private sealed class OpenEndedProcess(IProviderProcess process) : IProviderProcess
    {
        public int Id => process.Id;
        public Stream Input => process.Input;
        public Stream Output { get; } = new OpenEndedStream(process.Output);
        public Stream Error => process.Error;
        public Task<int> Completion => process.Completion;

        public void KillTree() => process.KillTree();

        public async ValueTask DisposeAsync()
        {
            await Output.DisposeAsync();
            await process.DisposeAsync();
        }
    }

    private sealed class OpenEndedStream(Stream inner) : Stream
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default
        )
        {
            var read = await inner.ReadAsync(buffer, cancellationToken);
            if (read is 0)
            {
                await _disposed.Task.WaitAsync(cancellationToken);
            }

            return read;
        }

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken
        ) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            _disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task AnIdleBrokerStopsWithItsServerAndASecondBrokerForTheSameKeyLeavesAtOnce()
    {
        using var fixture = new ProviderFixture();
        var (options, starts, _) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var clock = new LaterClock();
        using var host = new SharedServerHost(
            options,
            files,
            TextWriter.Null,
            check: TimeSpan.FromMilliseconds(100),
            time: clock
        );
        var running = host.RunAsync(Token);
        await ProviderFixture.EventuallyAsync(() => File.Exists(files.Record(options.Shared!.Key)));

        using (
            var duplicate = new SharedServerHost(options, files, TextWriter.Null, check: TimeSpan.FromMilliseconds(100))
        )
        {
            (await duplicate.RunAsync(Token).WaitAsync(TimeSpan.FromSeconds(5), Token)).Should().Be(0);
        }

        await using (var client = await ClientAsync(new SharedServers(files, new("not-started", [])), options))
        {
            (await LoadAsync(client)).Should().Be("ws-1");
        }

        var server = int.Parse(Lines(starts).Single(), System.Globalization.CultureInfo.InvariantCulture);
        running.IsCompleted.Should().BeFalse("it was called within the idle time");
        clock.Later = TimeSpan.FromMinutes(6);
        (await running.WaitAsync(TimeSpan.FromSeconds(20), Token)).Should().Be(0);
        File.Exists(files.Record(options.Shared!.Key)).Should().BeFalse();
        await ProviderFixture.EventuallyAsync(() => !Alive(server));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMeasurersServerStopsOnceLeftAloneAlsoWhenTheMeasurerNeverConnected(bool connects)
    {
        using var fixture = new ProviderFixture();
        var (options, _, _) = Shared(fixture, TimeSpan.FromHours(2), memoryLimit: 0);
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var clock = new LaterClock();
        using var host = new SharedServerHost(
            options,
            files,
            TextWriter.Null,
            check: TimeSpan.FromMilliseconds(100),
            time: clock,
            measuring: true
        );
        var running = host.RunAsync(Token);
        await ProviderFixture.EventuallyAsync(() => files.Read(options.Shared!.Key) is { Measuring: true });
        if (connects)
        {
            var brokers = new SharedServers(files, new("not-started", [])).For(SharedServerUse.Measuring);
            await using var client = await ClientAsync(brokers, options);
            clock.Later = TimeSpan.FromMinutes(20);
            (await LoadAsync(client)).Should().Be("ws-1");
            running.IsCompleted.Should().BeFalse("the measurer is connected, however long it asks nothing");
            await ProviderFixture.EventuallyAsync(() => files.Read(options.Shared!.Key) is { Clients: 1 });
        }

        // the time alone counts from when the broker sees the connection end, which must be before the clock moves on
        await ProviderFixture.EventuallyAsync(() => files.Read(options.Shared!.Key) is { Clients: 0 });
        clock.Later += TimeSpan.FromMinutes(6);
        (await running.WaitAsync(ProviderFixture.HangGuard, Token)).Should().Be(0);
    }

    [Fact]
    public async Task OnlyAServerThatIsTheMeasurersAndNobodyUsesStopsForIt()
    {
        using var fixture = new ProviderFixture();
        var (options, _, _) = Shared(fixture, TimeSpan.FromHours(2), memoryLimit: 0);
        var key = options.Shared!.Key;
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var brokers = new SharedServers(files, new("not-started", []));

        // started by anyone else, it is never the measurer's, whoever used it
        await RunBrokerAsync(options, files, TextWriter.Null, async () =>
        {
            await using (var measurer = await ClientAsync(brokers.For(SharedServerUse.Measuring), options))
            {
                _ = await LoadAsync(measurer);
            }

            (await AskedAsync()).Should().Be((false, false));
            (await SharedServers.StopMeasuredAsync(files, key, ProviderFixture.HangGuard, Token)).Should().BeFalse();
        });

        // the measurer's: not while someone connects or is connected, and no more once they asked something
        await RunBrokerAsync(
            options,
            files,
            TextWriter.Null,
            async () =>
            {
                await using (var silent = new NamedPipeClientStream(".", SharedServerFiles.Pipe(key)))
                {
                    await silent.ConnectAsync(Token);
                    (await AskedAsync()).Should().Be((false, true), "it is about to say what it wants");
                }

                await using (var sync = await ClientAsync(brokers.For(SharedServerUse.OwnWork), options))
                {
                    _ = await LoadAsync(sync);
                    (await AskedAsync()).Should().Be((false, true), "a sync uses it without making it its own");
                }

                await using var agent = await ClientAsync(brokers, options);
                (await AskedAsync()).Should().Be((false, true), "an agent is connected");
                _ = await LoadAsync(agent);
                (await AskedAsync()).Should().Be((false, false), "an agent used it");
            },
            measuring: true
        );
        await RunBrokerAsync(
            options,
            files,
            TextWriter.Null,
            async () =>
            {
                _ = await SharedServers.ControlAsync(key, "restart", Token);
                (await AskedAsync()).Should().Be((false, false), "the user restarted it");
            },
            measuring: true
        );

        // and else it does
        await RunBrokerAsync(
            options,
            files,
            TextWriter.Null,
            async () =>
                (await SharedServers.StopMeasuredAsync(files, key, ProviderFixture.HangGuard, Token)).Should().BeTrue(),
            measuring: true
        );

        async Task<(bool Stops, bool Measuring)> AskedAsync()
        {
            var answer = (await SharedServers.ControlAsync(key, "stop-measured", Token))!;
            return ((bool)answer["ok"]!, (bool)answer["measuring"]!);
        }
    }

    [Fact]
    public async Task ASessionThatComesWhileTheBrokerStopsStartsAnotherOnceItIsGone()
    {
        using var fixture = new ProviderFixture();
        var (options, starts, _) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0);
        var key = options.Shared!.Key;
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        var brokers = new SharedServers(files, new("dotnet", [UiFixture.CliPath]))
        {
            StartTimeout = ProviderFixture.HangGuard,
        };
        Directory.CreateDirectory(files.Directory);
        try
        {
            Task<McpProcessClient> connecting;
            // a stopping broker listens no more and holds its lock to the end
            await using (new FileStream(files.Lock(key), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                connecting = Task.Run(() => ClientAsync(brokers, options), Token);
                await ProviderFixture.EventuallyAsync(() => File.Exists(files.Log(key)));
                var first = File.GetLastWriteTimeUtc(files.Log(key));
                await ProviderFixture.EventuallyAsync(() => File.GetLastWriteTimeUtc(files.Log(key)) > first);
            }

            await using var client = await connecting;
            (await LoadAsync(client)).Should().Be("ws-1");
            Lines(starts).Should().ContainSingle();
        }
        finally
        {
            Kill(files);
        }
    }

    [Fact]
    public void AProcessThatOnlyHasTheBrokersIdNowIsNotTakenForIt()
    {
        using var fixture = new ProviderFixture();
        var files = new SharedServerFiles(Path.Combine(fixture.Root, "shared"));
        Directory.CreateDirectory(files.Directory);
        // this process started long after the broker recorded itself
        var record = new SharedServerRecord
        {
            Key = Guid.NewGuid().ToString("N"),
            BrokerPid = Environment.ProcessId,
            StartedAt = DateTimeOffset.UtcNow.AddDays(-1),
            Measuring = true,
        };
        File.WriteAllText(files.Record(record.Key), record.ToJson().ToJsonString());

        // the clock was set since: the broker still holds its lock
        using (new FileStream(files.Lock(record.Key), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            files.Running().Should().ContainSingle().Which.Measuring.Should().BeTrue();
        }

        files.IsRunning(record.Key).Should().BeFalse();
        File.Exists(files.Record(record.Key)).Should().BeFalse();
    }

    [Fact]
    public void AUnixPipeIsTheSameForEveryProcessOfTheUserWhateverItsEnvironment()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows names a pipe, not a socket file.");
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var key = Guid.NewGuid().ToString("N");
        var pipe = SharedServerFiles.Pipe(key);

        // .NET puts a relative pipe name under $TMPDIR, which harness mcp may be started without (macOS CI); a HOME
        // differs as well (harness ui in the tests)
        pipe.Should().StartWith("/tmp/harness-");
        System.Text.Encoding.UTF8.GetByteCount(pipe).Should().BeLessThan(104, "macOS limits a socket path");
        File.GetUnixFileMode(Path.GetDirectoryName(pipe)!)
            .Should()
            .Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task HarnessUiListsASharedServerUnderItsProjectAndRestartsAndStopsIt()
    {
        using var sync = await SyncFixture.CreateAsync();
        using var fixture = new ProviderFixture();
        var (options, starts, _) = Shared(fixture, TimeSpan.FromMinutes(5), memoryLimit: 0, root: sync.Root);
        var key = options.Shared!.Key;
        var files = new SharedServerFiles(Path.Combine(sync.Global, "shared-servers"));
        using var host = new SharedServerHost(options, files, TextWriter.Null, check: TimeSpan.FromMilliseconds(100));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var running = host.RunAsync(stop.Token);
        try
        {
            await using (var client = await ClientAsync(new SharedServers(files, new("not-started", [])), options))
            {
                (await LoadAsync(client)).Should().Be("ws-1");
            }

            await using var server = await UiFixture.StartAsync(sync);
            var project = UiWriteTests.ProjectId(sync);
            var listed = JsonNode.Parse(
                await server.Client.GetStringAsync("/api/shared-servers?project=" + project, Token)
            )!;
            var row = listed["servers"]!.AsArray().Should().ContainSingle().Subject!;
            row["id"]!.GetValue<string>().Should().Be(key);
            row["provider"]!.GetValue<string>().Should().Be("fixture");
            row["project_id"]!.GetValue<string>().Should().Be(project);
            row["summary"]!.GetValue<string>().Should().StartWith("ready, ");

            var session = new JsonObject { ["server"] = key }.ToJsonString();
            (await UiWriteTests.PostAsync(server.Client, "/api/shared-servers/restart", session))["changed"]!
                .GetValue<int>()
                .Should()
                .Be(1);
            await ProviderFixture.EventuallyAsync(() => files.Read(key)?.Restarts is 1);
            var first = int.Parse(Lines(starts).Single(), System.Globalization.CultureInfo.InvariantCulture);
            await ProviderFixture.EventuallyAsync(() => !Alive(first));

            (await UiWriteTests.PostAsync(server.Client, "/api/shared-servers/stop", session))["stopped"]!
                .GetValue<int>()
                .Should()
                .Be(1);
            (await running.WaitAsync(TimeSpan.FromSeconds(20), Token)).Should().Be(0);
            JsonNode.Parse(await server.Client.GetStringAsync("/api/shared-servers?project=" + project, Token))![
                "servers"
            ]!
                .AsArray()
                .Should()
                .BeEmpty();
        }
        finally
        {
            await stop.CancelAsync();
            await running;
        }
    }

    private static (ProviderProcessOptions Options, string Starts, string Calls) Shared(
        ProviderFixture fixture,
        TimeSpan idle,
        long memoryLimit,
        string? root = null
    )
    {
        fixture.Write("workspace_load.json", """{"workspaceId":"ws-1"}""");
        fixture.Write("refs.json", """{"items":[]}""");
        var name = Guid.NewGuid().ToString("N");
        var starts = Path.Combine(fixture.Root, name + ".starts");
        var calls = Path.Combine(fixture.Root, name + ".calls");
        var options = new ProviderProcessOptions("dotnet", [ProviderFixture.Worker, "normal", fixture.Root])
        {
            Environment = new Dictionary<string, string?>
            {
                ["HARNESS_PROVIDER_STARTS"] = starts,
                ["HARNESS_PROVIDER_CALLS"] = calls,
            },
            Shared = new(name, "fixture", root ?? fixture.Root)
            {
                LoadTool = "workspace_load",
                Idle = idle,
                MemoryLimit = memoryLimit,
            },
        };
        return (options, starts, calls);
    }

    private static Task<McpProcessClient> ClientAsync(SharedServers brokers, ProviderProcessOptions options) =>
        McpProcessClient.StartAsync(
            new ProviderProcessFactory(brokers),
            new McpProcessOptions("fixture", options) { CallTimeout = ProviderFixture.HangGuard },
            Token
        );

    private static Dictionary<string, object?> Arguments() => new(StringComparer.Ordinal) { ["path"] = "x" };

    private static async Task<string> LoadAsync(McpProcessClient client)
    {
        var result = await client.CallToolAsync("workspace_load", Arguments(), Token);
        result.IsError.Should().NotBe(true);
        var text = string.Concat(
            result.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text)
        );
        return JsonNode.Parse(text)!["workspaceId"]!.GetValue<string>();
    }

    /// <summary>The system's clock, as much later as the test says.</summary>
    private sealed class LaterClock : TimeProvider
    {
        private long _later;

        public TimeSpan Later
        {
            get => new(Interlocked.Read(ref _later));
            set => Interlocked.Exchange(ref _later, value.Ticks);
        }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Later;
    }

    private static string[] Lines(string path) => ProviderFixture.Lines(path);

    private static bool Alive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Kill(SharedServerFiles files)
    {
        foreach (var record in files.Running())
        {
            try
            {
                using var broker = Process.GetProcessById(record.BrokerPid);
                broker.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            {
                // Gone already.
            }
        }
    }

    internal static async Task<McpClient> SessionAsync(string config, string project)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["HARNESS_CONFIG_DIR"] = config;
        environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return await McpClient.CreateAsync(
            new StdioClientTransport(
                new()
                {
                    Command = "dotnet",
                    Arguments = [UiFixture.CliPath, "mcp", "--project", project],
                    WorkingDirectory = project,
                    EnvironmentVariables = environment,
                    InheritEnvironmentVariables = false,
                    ShutdownTimeout = TimeSpan.FromSeconds(10),
                }
            ),
            cancellationToken: Token
        );
    }

    internal static async Task<string> ReferencesAsync(McpClient session)
    {
        var answer = await session.CallToolAsync(
            "search_project",
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["query"] = "Run", ["kind"] = "references" },
            cancellationToken: Token
        );
        return answer.StructuredContent?.GetRawText()
            ?? string.Concat(
                answer.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(block => block.Text)
            );
    }

    private static async Task<(int Code, string Output, string Error)> CliAsync(
        string config,
        string project,
        params string[] args
    )
    {
        using var process = new Process
        {
            StartInfo = new("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = project,
            },
        };
        process.StartInfo.ArgumentList.Add(UiFixture.CliPath);
        foreach (var argument in args)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        process.StartInfo.Environment["HARNESS_CONFIG_DIR"] = config;
        process.StartInfo.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var error = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token).WaitAsync(TimeSpan.FromSeconds(45), Token);
        return (process.ExitCode, await output, await error);
    }
}
