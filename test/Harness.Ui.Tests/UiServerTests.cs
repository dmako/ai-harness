using System.Net;
using System.Text;
using Avalonia.Controls;
using AwesomeAssertions;
using Harness.Ui.Hosting;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The desktop app's server (TASK-0214, TASK-0295): connecting to a harness ui already on the address, also a busy or an
/// older one, starting one where nothing listens (with a fake harness), and the errors for a missing harness, a server
/// that exits or never answers, a port held by another program and an address on another computer. The times are the
/// app's own, on a clock that jumps instead of waiting.
/// </summary>
public sealed class UiServerTests : IDisposable
{
    private static readonly Uri Local = new("http://127.0.0.1:17477");
    private readonly string _app = Directory.CreateTempSubdirectory("harness-ui-server-").FullName;
    private readonly JumpingClock _clock = new();
    private readonly FakeApi _api;
    private readonly FakeStarter _starter;

    public UiServerTests()
    {
        _api = new FakeApi(_clock);
        _starter = new FakeStarter(_api);
    }

    public void Dispose()
    {
        _api.Dispose();
        Directory.Delete(_app, recursive: true);
    }

    private string Harness => Path.Combine(_app, OperatingSystem.IsWindows() ? "harness.exe" : "harness");

    private UiServer Server() =>
        new(_api, _starter)
        {
            AppDirectory = _app,
            SearchPath = "",
            Time = _clock,
        };

    [Fact]
    public async Task AHarnessUiAlreadyOnTheAddressIsUsedAndNothingStarts()
    {
        _api.Answer = Version;
        using var server = Server();
        var status = new List<string>();

        await ConnectAsync(server, status);

        _starter.Starts.Should().BeEmpty();
        server.Started.Should().BeNull();
        status.Should().Equal("Connecting to harness ui at http://127.0.0.1:17477…");
        _api.Requests.Should().ContainSingle().Which.Should().Be("http://127.0.0.1:17477/api/version");
    }

    [Fact]
    public async Task WhereNothingAnswersItStartsHarnessUiBesideTheAppConnectsAndStopsItOnExit()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.OnStart = () => _api.Answer = Version;
        var status = new List<string>();
        FakeProcess process;
        using (var server = Server())
        {
            await ConnectAsync(server, status);

            var start = _starter.Starts.Should().ContainSingle().Subject;
            start.File.Should().Be(Harness);
            start.Arguments.Should().Equal("ui", "--no-open", "--addr", "127.0.0.1:17477");
            status
                .Should()
                .Equal(
                    "Connecting to harness ui at http://127.0.0.1:17477…",
                    "Starting harness ui at http://127.0.0.1:17477…"
                );
            process = (FakeProcess)server.Started!;
            process.Stopped.Should().BeFalse();
        }
        process.Stopped.Should().BeTrue("a server the app started goes with it");
    }

    [Fact]
    public async Task HarnessIsFoundOnPathWhenItIsNotBesideTheApp()
    {
        var bin = Directory.CreateDirectory(Path.Combine(_app, "bin")).FullName;
        var onPath = Path.Combine(bin, Path.GetFileName(Harness));
        await File.WriteAllTextAsync(onPath, "", TestContext.Current.CancellationToken);

        UiServer
            .Locate(Path.Combine(_app, "elsewhere"), "missing" + Path.PathSeparator + bin, OperatingSystem.IsWindows())
            .Should()
            .Be(onPath);
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        UiServer
            .Locate(_app, bin, OperatingSystem.IsWindows())
            .Should()
            .Be(Harness, "the one beside the app comes first");
        UiServer.Locate(Path.Combine(_app, "elsewhere"), "", OperatingSystem.IsWindows()).Should().BeNull();
    }

    [Fact]
    public async Task WithoutHarnessItSaysSoAndHowToStartIt()
    {
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() => ConnectAsync(server));

        failure
            .Message.Should()
            .Contain("No harness ui answers at http://127.0.0.1:17477")
            .And.Contain("not found")
            .And.Contain("harness ui --no-open --addr 127.0.0.1:17477");
        _starter.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task AServerThatExitsEarlyIsReportedWithItsExitCodeAndLastOutput()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.Exit = (3, ["harness ui on 127.0.0.1:17477", "error: address already in use"]);
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() => ConnectAsync(server));

        failure
            .Message.Should()
            .Contain("exited with code 3")
            .And.Contain("http://127.0.0.1:17477")
            .And.Contain($"Command: {Harness} ui --no-open --addr 127.0.0.1:17477")
            .And.Contain("error: address already in use");
        server.Started.Should().BeNull();
    }

    [Fact]
    public async Task AServerThatNeverAnswersIsStoppedAndReported()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.Lines = ["still starting"];
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() => ConnectAsync(server));

        failure
            .Message.Should()
            .Contain("did not answer at http://127.0.0.1:17477 within 60 s")
            .And.Contain($"Command: {Harness} ui --no-open --addr 127.0.0.1:17477")
            .And.Contain("still starting");
        _clock.Now.Should().BeCloseTo(TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1));
        _starter.Processes.Should().ContainSingle().Which.Stopped.Should().BeTrue();
        server.Started.Should().BeNull();
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "text/html", "<html>another app</html>")]
    [InlineData(HttpStatusCode.NotFound, "application/json", """{"error":"not found"}""")]
    [InlineData(HttpStatusCode.NotFound, "application/json", """{"error":"unknown endpoint"}""")]
    [InlineData(HttpStatusCode.OK, "application/json", """{"items":[]}""")]
    [InlineData(HttpStatusCode.OK, "application/json", """{"app":"another","version":"1"}""")]
    [InlineData(HttpStatusCode.OK, "application/json", """["harness ui"]""")]
    public async Task AnotherProgramOnThePortIsNeitherUsedNorFoughtFor(HttpStatusCode code, string type, string body)
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _api.Answer = () => new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, type) };
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() => ConnectAsync(server));

        failure.Message.Should().Contain("Something other than harness ui answers at http://127.0.0.1:17477");
        _starter.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task ABusyHarnessUiIsWaitedForSayingSoWithOneRequestAndLeftRunning()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _api.Answer = Version;
        _api.AnswersAt = TimeSpan.FromSeconds(20);
        var status = new List<string>();
        using (var server = Server())
        {
            await ConnectAsync(server, status);
            server.Started.Should().BeNull("there is nothing for the app to stop when it closes");
        }

        _clock.Now.Should().Be(TimeSpan.FromSeconds(20));
        _api.Requests.Should().ContainSingle("a probe that gives up makes a busy server start over");
        status
            .Should()
            .Equal(
                "Connecting to harness ui at http://127.0.0.1:17477…",
                "Something listens at http://127.0.0.1:17477 but has not answered yet. Waiting up to 60 s…"
            );
        _starter.Starts.Should().BeEmpty();
    }

    [Fact]
    public async Task APortThatListensButNeverAnswersIsReportedAndNothingStarts()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _api.Answer = Version;
        _api.AnswersAt = TimeSpan.MaxValue;
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() => ConnectAsync(server));

        failure.Message.Should().Contain("Something listens at http://127.0.0.1:17477 but did not answer within 60 s");
        _starter.Starts.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStartedServerThatAnswersAfter45SecondsIsConnectedTo(bool refusesUntilThen)
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.OnStart = () =>
        {
            _api.Answer = Version;
            (refusesUntilThen ? ref _api.ListensAt : ref _api.AnswersAt) = TimeSpan.FromSeconds(45);
        };
        using var server = Server();

        await ConnectAsync(server);

        _clock.Now.Should().BeCloseTo(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(1));
        _starter.Processes.Should().ContainSingle().Which.Stopped.Should().BeFalse();
        server.Started.Should().NotBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task AHarnessUiThatTookThePortFirstIsUsedWhenTheAppsOwnExits(int answersAt)
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.OnStart = () =>
        {
            _api.Answer = Version;
            _api.AnswersAt = TimeSpan.FromSeconds(answersAt);
        };
        _starter.Exit = (1, ["error: address already in use"]);
        using var server = Server();

        await ConnectAsync(server);

        _starter.Starts.Should().ContainSingle();
        server.Started.Should().BeNull("the one that serves is not the app's");
    }

    [Fact]
    public async Task AnOwnServerThatExitsWhileItIsAskedIsNoticedAndTheOtherOneUsed()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        _starter.OnStart = () =>
        {
            _api.Answer = Version;
            _api.AnswersAt = TimeSpan.FromSeconds(10);
        };
        _starter.ExitsWhen = () => _clock.Now >= TimeSpan.FromSeconds(5);
        using var server = Server();

        await ConnectAsync(server);

        server.Started.Should().BeNull();
        _api.Requests.Should().HaveCount(3, "the first look, one while its own ran, one after it had exited");
    }

    [Fact]
    public async Task AHarnessUiFromBeforeTheVersionEndpointIsRecognised()
    {
        _api.Answer = Unknown;
        using var server = Server();

        await ConnectAsync(server);

        _starter.Starts.Should().BeEmpty();
        _api.Requests.Should().ContainSingle("its project list, which can take 16 s, is not asked for");
    }

    [Fact]
    public async Task AnAddressOnAnotherComputerIsNeverStarted()
    {
        await File.WriteAllTextAsync(Harness, "", TestContext.Current.CancellationToken);
        using var server = Server();

        var failure = await Assert.ThrowsAsync<UiServerException>(() =>
            server.ConnectAsync(new Uri("http://10.1.2.3:17477"), null, TestContext.Current.CancellationToken)
        );

        failure
            .Message.Should()
            .Contain("No harness ui answers at http://10.1.2.3:17477")
            .And.Contain("not on this computer");
        _starter.Starts.Should().BeEmpty();
        UiServer.IsLoopback(new Uri("http://localhost:17477")).Should().BeTrue();
        UiServer.IsLoopback(new Uri("http://[::1]:17477")).Should().BeTrue();
        UiServer.IsLoopback(new Uri("http://127.0.0.2:17477")).Should().BeTrue();
    }

    [Fact]
    public Task TheWindowShowsWhatItIsDoingThenWhyItCouldNotConnect() =>
        Ui.RunAsync(async () =>
        {
            using var http = new HttpClient(new FixtureApi()) { BaseAddress = Ui.Server };
            var gate = new TaskCompletionSource();
            var startup = new UiStartup
            {
                Api = new Api.HarnessApi(http),
                Host = new ViewModels.UiHostContext { Server = Ui.Server },
                Connect = async (status, _) =>
                {
                    status.Report("Starting harness ui at http://127.0.0.1:17477…");
                    await gate.Task;
                    throw new UiServerException(
                        "harness ui exited with code 3 before it answered.\nCommand: harness ui --no-open"
                    );
                },
            };
            var host = new ContentControl();
            var window = Ui.Show(host, 800, 600);

            var shown = App.ShowAsync(startup, host);
            await Ui.UntilAsync(() =>
                host.Content
                    is Panel { Children: [StartupView { Status: "Starting harness ui at http://127.0.0.1:17477…" }] }
            );
            gate.SetResult();
            await shown;

            var view = (StartupView)((Panel)host.Content!).Children.Single();
            view.Status.Should().Be("Could not reach harness ui.");
            view.Error.Should().Contain("exited with code 3").And.Contain("Command: harness ui --no-open");
            UiChecks.Check(window).Should().BeEmpty();
            window.Close();
        });

    [Fact]
    public Task ReadyWaitsForTheFirstViewsSections() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Delays["/api/activity"] = TimeSpan.FromMilliseconds(400);
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            var told = new List<string?>();
            ViewModels.MainViewModel? model = null;
            bool? activityLoading = null;
            var startup = new UiStartup
            {
                Api = new Api.HarnessApi(http),
                Host = new ViewModels.UiHostContext { Server = Ui.Server },
                Ready = error =>
                {
                    told.Add(error);
                    activityLoading = (model?.Page as ViewModels.HomePage)?.Activity?.Loading;
                },
            };
            var host = new ContentControl();
            var window = Ui.Show(host, 1280, 800);

            var shown = App.ShowAsync(startup, host);
            model = (ViewModels.MainViewModel)((MainView)host.Content!).DataContext!;
            await shown;

            told.Should().ContainSingle("told once").Which.Should().BeNull("without an error");
            activityLoading.Should().BeFalse("the Home's activity had loaded when the page was told");
            window.Close();
        });

    [Fact]
    public Task ReadyDoesNotWaitForASlowSectionPastTheCap() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Delays["/api/activity"] = UiStartup.ReadyCap + TimeSpan.FromSeconds(5);
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            var told = new List<string?>();
            var startup = new UiStartup
            {
                Api = new Api.HarnessApi(http),
                Host = new ViewModels.UiHostContext { Server = Ui.Server },
                Ready = told.Add,
            };
            var host = new ContentControl();
            var window = Ui.Show(host, 1280, 800);

            var waited = System.Diagnostics.Stopwatch.StartNew();
            await App.ShowAsync(startup, host);

            told.Should().ContainSingle().Which.Should().BeNull();
            waited
                .Elapsed.Should()
                .BeLessThan(UiStartup.ReadyCap + TimeSpan.FromSeconds(2), "a slow section shows its own loading line");
            window.Close();
        });

    [Fact]
    public Task ReadySaysWhyTheFirstLoadFailed() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Failures["/api/projects"] = HttpStatusCode.InternalServerError;
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            var told = new List<string?>();
            var startup = new UiStartup
            {
                Api = new Api.HarnessApi(http),
                Host = new ViewModels.UiHostContext { Server = Ui.Server },
                Ready = told.Add,
            };
            var host = new ContentControl();
            var window = Ui.Show(host, 1280, 800);

            await App.ShowAsync(startup, host);

            told.Should().ContainSingle().Which.Should().Contain("fixture failure 500");
            window.Close();
        });

    private static HttpResponseMessage Version() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"app":"harness ui","version":"0.21"}""", Encoding.UTF8, "application/json"),
        };

    /// <summary>What harness ui 0.20 answers to an endpoint it does not know.</summary>
    private static HttpResponseMessage Unknown()
    {
        var response = new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("""{"error":"unknown endpoint"}""", Encoding.UTF8, "application/json"),
        };
        response.Headers.Add("X-Content-Type-Options", "nosniff");
        response.Headers.Add("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'");
        return response;
    }

    /// <summary>
    /// Connects off the test's context, so that everything continues inline when the clock jumps: one thread, one order.
    /// </summary>
    private static Task ConnectAsync(UiServer server, List<string>? status = null) =>
        Task.Run(
            () =>
                server.ConnectAsync(
                    Local,
                    status is null ? null : new Inline(status),
                    TestContext.Current.CancellationToken
                ),
            TestContext.Current.CancellationToken
        );

    /// <summary>Reports at once (a Progress would post to a context the test does not run).</summary>
    private sealed class Inline(List<string> seen) : IProgress<string>
    {
        public void Report(string value) => seen.Add(value);
    }

    /// <summary>
    /// The address: refuses connections until <see cref="Answer"/> is set and <see cref="ListensAt"/> has come, and
    /// answers from <see cref="AnswersAt"/> on.
    /// </summary>
    private sealed class FakeApi(JumpingClock clock) : HttpMessageHandler
    {
        public TimeSpan ListensAt;
        public TimeSpan AnswersAt;
        public Func<HttpResponseMessage>? Answer { get; set; }
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            lock (Requests)
            {
                Requests.Add(request.RequestUri!.ToString());
            }
            if (Answer is not { } answer || clock.Now < ListensAt)
            {
                throw new HttpRequestException(HttpRequestError.ConnectionError, "refused");
            }
            await clock.UntilAsync(AnswersAt, cancellationToken);
            return answer();
        }
    }

    /// <summary>A clock on which a wait is over as soon as it starts: the time jumps to its end.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        private readonly List<(TimeSpan At, TaskCompletionSource Reached)> _waiting = [];

        public TimeSpan Now { get; private set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Now += dueTime;
            foreach (var due in _waiting.Where(w => w.At <= Now).ToList())
            {
                _waiting.Remove(due);
                due.Reached.TrySetResult();
            }
            callback(state);
            return new Passed();
        }

        /// <summary>Waits without moving the time itself.</summary>
        public Task UntilAsync(TimeSpan at, CancellationToken token)
        {
            if (at <= Now)
            {
                return Task.CompletedTask;
            }
            // continues inline: what the jump causes has happened when the jump returns
            var reached = new TaskCompletionSource();
            token.Register(() => reached.TrySetCanceled(token));
            _waiting.Add((at, reached));
            return reached.Task;
        }

        private sealed class Passed : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
                // nothing to release
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class FakeStarter(FakeApi api) : IServerProcessStarter
    {
        public List<(string File, IReadOnlyList<string> Arguments)> Starts { get; } = [];
        public List<FakeProcess> Processes { get; } = [];
        public Action? OnStart { get; set; }
        public (int Code, string[] Lines)? Exit { get; set; }
        public Func<bool>? ExitsWhen { get; set; }
        public string[] Lines { get; set; } = [];

        public IServerProcess Start(string file, IReadOnlyList<string> arguments)
        {
            _ = api;
            Starts.Add((file, arguments));
            OnStart?.Invoke();
            var process = new FakeProcess(Exit?.Lines ?? Lines)
            {
                Exited = ExitsWhen ?? (() => Exit is not null),
                ExitCode = Exit?.Code ?? 0,
            };
            Processes.Add(process);
            return process;
        }
    }

    private sealed class FakeProcess(string[] lines) : IServerProcess
    {
        public required Func<bool> Exited { get; init; }
        public bool HasExited => Exited();
        public int ExitCode { get; init; }

        public IReadOnlyList<string> ReadLastLines() => lines;

        public bool Stopped { get; private set; }

        public void Stop() => Stopped = true;

        public void Dispose()
        {
            // nothing to release
        }
    }
}
