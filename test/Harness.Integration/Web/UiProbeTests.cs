using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Web;
using Harness.Integration.Sync;
using Harness.Ui.Hosting;
using Harness.Web;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>GET /api/version and the desktop app's probe of it, over real connections (TASK-0295).</summary>
[Collection("Provider processes")]
public sealed class UiProbeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheVersionIsAnsweredWithoutAServiceWhileTheProjectListIsStillBeingRead()
    {
        var made = 0;
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var app = UiHost.Create(
            "127.0.0.1:0",
            _ =>
            {
                Interlocked.Increment(ref made);
                return new Unanswered(reading);
            },
            version: "1.2"
        );
        await app.StartAsync(Token);
        var address = new Uri(UiHost.Address(app));
        using var handler = UiProbe.CreateHandler();
        using var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = address };

        JsonNode
            .Parse(await client.GetStringAsync(UiProbe.Endpoint, Token))!
            .ToJsonString()
            .Should()
            .Be("""{"app":"harness ui","version":"1.2"}""");
        made.Should().Be(0, "no service is made to answer it");

        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var projects = client.GetAsync("/api/projects", leave.Token);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        using var probe = new UiProbe(handler);
        (await probe.AskAsync(address, Token)).Should().Be(UiServerProbe.Harness);
        projects.IsCompleted.Should().BeFalse("the list is still being read");
        made.Should().Be(1);

        await leave.CancelAsync();
        await FluentActions.Awaiting(() => projects).Should().ThrowAsync<OperationCanceledException>();
        await app.StopAsync(Token);
    }

    [Fact]
    public async Task ARealHarnessUiIsRecognisedAndSaysItsVersion()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(fixture);
        using var handler = UiProbe.CreateHandler();
        using var probe = new UiProbe(handler);

        (await probe.AskAsync(server.Client.BaseAddress!, Token)).Should().Be(UiServerProbe.Harness);

        var version = JsonNode.Parse(await server.Client.GetStringAsync(UiProbe.Endpoint, Token))!;
        var machine = JsonNode.Parse(await server.Client.GetStringAsync("/api/machine", Token))!;
        version["version"]!.GetValue<string>().Should().Be(machine["build"]!["version"]!.GetValue<string>());
        // how a release without the endpoint is known: this server refuses an unknown one in the same way
        using var unknown = await server.Client.GetAsync("/api/no-such-endpoint", Token);
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await unknown.Content.ReadAsStringAsync(Token)).Should().Be("""{"error":"unknown endpoint"}""");
    }

    [Fact]
    public async Task AClosedPortHasNothingOnIt()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var address = Address(listener);
        listener.Stop();
        using var handler = UiProbe.CreateHandler();
        using var probe = new UiProbe(handler);

        (await probe.AskAsync(address, Token)).Should().Be(UiServerProbe.Nothing);
    }

    [Fact]
    public async Task AConnectionThatIsNeverMadeHasNothingOnIt()
    {
        using var handler = UiProbe.CreateHandler();
        handler.ConnectTimeout = TimeSpan.FromMilliseconds(50);
        handler.ConnectCallback = async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Stream.Null;
        };
        using var probe = new UiProbe(handler);

        (await probe.AskAsync(new Uri("http://127.0.0.1:1"), Token)).Should().Be(UiServerProbe.Nothing);
    }

    [Fact]
    public async Task AListenerThatDoesNotAnswerIsWaitedForUntilTheCallerGivesUp()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var handler = UiProbe.CreateHandler();
        using var probe = new UiProbe(handler);
        using var leave = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var asked = probe.AskAsync(Address(listener), leave.Token);
        using var connection = await listener.AcceptTcpClientAsync(Token);
        (await connection.GetStream().ReadAsync(new byte[1024], Token)).Should().BePositive("the request has arrived");
        asked.IsCompleted.Should().BeFalse();

        await leave.CancelAsync();
        await FluentActions.Awaiting(() => asked).Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("SSH-2.0-OpenSSH_9.9\r\n")]
    [InlineData("HTTP/1.1 302 Found\r\nLocation: /login\r\nContent-Length: 0\r\n\r\n")]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 15\r\n\r\n<html>a</html>\n")]
    public async Task AnotherProgramIsForeign(string answer)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var handler = UiProbe.CreateHandler();
        using var probe = new UiProbe(handler);

        var asked = probe.AskAsync(Address(listener), Token);
        using var connection = await listener.AcceptTcpClientAsync(Token);
        _ = await connection.GetStream().ReadAsync(new byte[1024], Token);
        await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(answer), Token);
        connection.Client.Shutdown(SocketShutdown.Send);

        (await asked).Should().Be(UiServerProbe.Foreign);
    }

    private static Uri Address(TcpListener listener) => new($"http://{listener.LocalEndpoint}");

    /// <summary>Every read starts and never ends.</summary>
    private sealed class Unanswered(TaskCompletionSource reading) : IUiReadApi
    {
        public async Task<JsonNode?> ReadAsync(UiReadRequest request, CancellationToken token)
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }
    }
}
