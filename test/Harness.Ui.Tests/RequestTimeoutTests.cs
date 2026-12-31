using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A request that times out is an ordinary failure (TASK-0298): every call of <see cref="HarnessApi"/> reports it as a
/// <see cref="HarnessApiException"/>, the shell, a section and a command show it, and no async void handler lets it
/// reach the dispatcher, where it ended the desktop app. The shell reloads its lists one reload at a time.
/// </summary>
public sealed class RequestTimeoutTests
{
    private const string Root = "/api/projects/prj_fixture";

    [Fact]
    public Task ALiveChangeWhoseListsTimeOutKeepsThePageAndTheNextChangeLoadsThemAgain() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await Ui.OpenMainAsync(1280, 800);
            var page = model.Page;
            var workspace = model.Workspaces.Single();
            api.Timeouts.UnionWith(["/api/projects", "/api/workspaces", "/api/sidebar"]);

            model.Services.Live.Refresh("prj_fixture", LiveKinds.Tasks);
            await Ui.UntilAsync(() => model.Error is not null);
            Ui.Settle();

            model.Error.Should().Be("GET /api/projects: no answer within 100 s");
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Should()
                .Contain(t => t.Text == model.Error && t.IsEffectivelyVisible, "the reason is shown");
            model.Page.Should().BeSameAs(page);
            model.Workspaces.Should().ContainSingle().Which.Title.Should().Be(workspace.Title);
            model.Outside.Should().ContainSingle();

            api.Timeouts.Clear();
            Rename(api, "Renamed");
            model.Services.Live.Refresh("prj_fixture", LiveKinds.Tasks);
            await Ui.UntilAsync(() => model.Error is null);
            model.Workspaces.Single().Members.Single().Name.Should().Be("Renamed");
            window.Close();
        });

    [Fact]
    public async Task EveryCallReportsATimeoutNamingTheRequestAndTheLimit()
    {
        using var server = new Silent();
        using var http = new HttpClient(server) { BaseAddress = Ui.Server, Timeout = TimeSpan.FromMilliseconds(20) };
        var api = new HarnessApi(http);
        var calls = Calls();
        calls.Should().HaveCountGreaterThan(60, "the calls are found by their signature");
        foreach (var call in calls)
        {
            var failure = await FailureAsync(api, call, CancellationToken.None);
            failure.Should().BeOfType<HarnessApiException>(call.Name + " timed out");
            failure.Message.Should().MatchRegex(@"^(GET|POST) /(api/[^?]*|x): no answer within 0\.02 s$", call.Name);
            failure.InnerException.Should().BeAssignableTo<OperationCanceledException>("the log can say what happened");
        }
    }

    [Fact]
    public async Task ACallCancelledByItsCallerStaysACancellation()
    {
        using var server = new Silent();
        using var http = new HttpClient(server) { BaseAddress = Ui.Server };
        var api = new HarnessApi(http);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        foreach (var call in Calls())
        {
            (await FailureAsync(api, call, cancelled.Token))
                .Should()
                .BeAssignableTo<OperationCanceledException>(call.Name);
        }
        // and one cancelled while it waits
        using var closing = new CancellationTokenSource();
        var waiting = api.ProjectsAsync(closing.Token);
        await closing.CancelAsync();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task AnAnswerThatStopsHalfwayTimesOutToo()
    {
        using var server = new Silent(headers: true);
        using var http = new HttpClient(server) { BaseAddress = Ui.Server, Timeout = TimeSpan.FromMilliseconds(50) };
        var api = new HarnessApi(http);
        var reading = () => api.ProjectsAsync(CancellationToken.None);
        (await reading.Should().ThrowAsync<HarnessApiException>()).WithMessage(
            "GET /api/projects: no answer within 0.05 s"
        );
        var writing = () => api.SetSidebarOrderAsync(new SidebarOrderChange { Clear = true }, CancellationToken.None);
        (await writing.Should().ThrowAsync<HarnessApiException>()).WithMessage(
            "POST /api/sidebar: no answer within 0.05 s"
        );
    }

    [Fact]
    public async Task AnAnswerThatCannotBeReadIsAFailedRequest()
    {
        using var fixture = new FixtureApi { Reply = (_, _) => """{"workspaces":3}""" };
        fixture.Answers["/api/projects"] = "<html>";
        using var http = new HttpClient(fixture) { BaseAddress = Ui.Server };
        var api = new HarnessApi(http);
        await FluentActions
            .Awaiting(() => api.ProjectsAsync(CancellationToken.None))
            .Should()
            .ThrowAsync<HarnessApiException>();
        await FluentActions
            .Awaiting(() => api.SetSidebarOrderAsync(new SidebarOrderChange(), CancellationToken.None))
            .Should()
            .ThrowAsync<HarnessApiException>();
    }

    [Fact]
    public async Task TheEventStreamOutlivesTheLimitAndTimesOutOnlyUntilItsHeaders()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new FixtureApi();
        using var http = new HttpClient(fixture) { BaseAddress = Ui.Server, Timeout = TimeSpan.FromMilliseconds(500) };
        var api = new HarnessApi(http);
        await using var changes = api.ChangesAsync(null, token).GetAsyncEnumerator(token);
        var next = changes.MoveNextAsync().AsTask();
        await Task.Delay(TimeSpan.FromMilliseconds(900), token);
        next.IsCompleted.Should().BeFalse("a quiet stream stays open past the limit");
        fixture.Change("""{"registry":true}""");
        (await next).Should().BeTrue();
        changes.Current.Registry.Should().BeTrue();

        using var server = new Silent();
        using var silent = new HttpClient(server) { BaseAddress = Ui.Server, Timeout = TimeSpan.FromMilliseconds(20) };
        await using var none = new HarnessApi(silent).ChangesAsync(null, token).GetAsyncEnumerator(token);
        await FluentActions
            .Awaiting(async () => await none.MoveNextAsync())
            .Should()
            .ThrowAsync<HarnessApiException>()
            .WithMessage("GET /api/events: no answer within 0.02 s");
    }

    [Fact]
    public Task ASectionThatTimesOutShowsWhyWithRetryAndACommandThatDoesIsAToast() =>
        Ui.RunAsync(async () =>
        {
            var api = LiveReloadTests.ArchitectureApi();
            api.Timeouts.Add(Root + "/complexity");
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture/complexity"
            );
            var architecture = (ArchitectureViewModel)((ProjectPage)model.Page!).Body!;
            await Ui.UntilAsync(() => architecture.Structure.HasContent && architecture.Complexity.HasError);
            Ui.Settle();
            architecture.Complexity.Error.Should().Be($"GET {Root}/complexity: no answer within 100 s");
            architecture.Complexity.Loading.Should().BeFalse();
            var retry = window
                .GetVisualDescendants()
                .OfType<Button>()
                .Should()
                .ContainSingle(b =>
                    b.IsEffectivelyVisible && b.Content as string == "Retry" && b.DataContext == architecture.Complexity
                )
                .Which;

            // Make a task on a finding, unanswered
            api.Timeouts.Add(Root + "/findings/task");
            await MakeTaskAsync(model, architecture.Structure.Board, 0);
            var toast = model.Services.Toasts.Items.Should().ContainSingle().Which;
            toast.Bad.Should().BeTrue();
            toast.Text.Should().Be($"POST {Root}/findings/task: no answer within 100 s");

            api.Timeouts.Clear();
            retry.Command!.Execute(null);
            await Ui.UntilAsync(() => architecture.Complexity is { HasContent: true, HasError: false });
            window.Close();
        });

    /// <summary>
    /// The reported case: tasks made one after another while the server needs long for each list. The test holds the
    /// lists' answers back instead of waiting 16 s for each; an answer is what the server knew when it was asked.
    /// </summary>
    [Fact]
    public Task TwentyTasksInARowReloadTheListsOneReloadAtATime() =>
        Ui.RunAsync(async () =>
        {
            var api = LiveReloadTests.ArchitectureApi();
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture"
            );
            var architecture = (ArchitectureViewModel)((ProjectPage)model.Page!).Body!;
            await Ui.UntilAsync(() => architecture.Structure.HasContent && architecture.Complexity.HasContent);
            string[] lists = ["/api/projects", "/api/workspaces", "/api/sidebar"];
            var started = api.Gets.Count(g => g is "/api/projects");
            using var answers = new SemaphoreSlim(0);
            var flying = lists.ToDictionary(l => l, _ => 0, StringComparer.Ordinal);
            var most = 0;
            api.Hold = async path =>
            {
                if (!flying.TryGetValue(path, out var running))
                {
                    return;
                }
                flying[path] = running + 1;
                most = Math.Max(most, running + 1);
                await answers.WaitAsync();
                flying[path]--;
            };

            for (var i = 1; i <= 20; i++)
            {
                Rename(api, $"After task {i}");
                await MakeTaskAsync(model, architecture.Structure.Board, i % 3);
                if (i is 10)
                {
                    // the first reload's answers come in the middle: what waited meanwhile is one more reload
                    answers.Release(lists.Length);
                    await Ui.UntilAsync(() => api.Gets.Count(g => g is "/api/projects") == started + 2);
                }
            }
            api.Posts.Count(p => p.Path == Root + "/findings/task").Should().Be(20);
            api.Gets.Count(g => g is "/api/projects").Should().Be(started + 2, "the rest waits for the running reload");
            answers.Release(100);
            await Ui.UntilAsync(() => model.Workspaces.Single().Members.Single().Name == "After task 20");
            Ui.Settle();

            most.Should().Be(1, "a list is never asked for while it is still being answered");
            api.Gets.Count(g => g is "/api/projects").Should().Be(started + 3, "20 changes cost three reloads");
            flying.Values.Should().OnlyContain(n => n == 0);
            window.Close();
        });

    /// <summary>
    /// An exception leaving an async void method ends the app. Each one is listed with why a failed request does not
    /// leave it; a new one belongs here with its reason.
    /// </summary>
    [Fact]
    public void EveryAsyncVoidHandlerIsKnown()
    {
        var found = typeof(HarnessApi)
            .Assembly.GetTypes()
            .SelectMany(t =>
                t.GetMethods(
                    BindingFlags.Instance
                        | BindingFlags.Static
                        | BindingFlags.Public
                        | BindingFlags.NonPublic
                        | BindingFlags.DeclaredOnly
                )
            )
            .Where(m => m.ReturnType == typeof(void) && m.GetCustomAttribute<AsyncStateMachineAttribute>() is not null)
            .Select(m =>
                $"{(m.DeclaringType!.Name.StartsWith('<', StringComparison.Ordinal) ? m.DeclaringType.DeclaringType!.Name : m.DeclaringType.Name)}.{m.Name.Split('>')[0].TrimStart('<')}"
            )
            .GroupBy(n => n, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        found
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, int>(StringComparer.Ordinal)
                {
                    // ALiveChangeWhoseListsTimeOutKeepsThePageAndTheNextChangeLoadsThemAgain
                    ["MainViewModel.Applied"] = 1,
                    // StartTests.ListsThatFailWhenTheStreamOpensKeepThePage
                    ["MainViewModel.Connected"] = 1,
                    // SidebarOrderTests.AMoveThatTimesOutIsAToastAndLeavesTheSidebarAsItWas
                    ["Sidebar.Released"] = 1,
                    ["Sidebar.Keyed"] = 1,
                    // WorkViewTests.ADropThatTimesOutIsAToast
                    ["WorkView.Released"] = 1,
                    // these send no request: they open a link in the browser or put text on the clipboard
                    ["Links.MenuFor"] = 3,
                    ["Links.MiddleClickOpens"] = 1,
                    ["Links.MiddleClick"] = 1,
                    ["Links.OpenClick"] = 1,
                    ["Links.CopyClick"] = 1,
                    // no request, and what the clipboard throws is a toast:
                    // PackagesBadgeTests.ALinkThatCouldNotBeCopiedIsSaidAndShown
                    ["ArchitectureView.CopyAdvisoryClick"] = 1,
                }
            );
    }

    /// <summary>Makes a task of the complexity finding at <paramref name="row"/>, as the user does, until it is answered.</summary>
    private static async Task MakeTaskAsync(MainViewModel model, FindingsBoard board, int row)
    {
        var made = board.TaskCommand.ExecuteAsync(board.Groups.Single(g => g.Kind == "complexity").Shown[row]);
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog);
        await ((ConfirmDialog)model.Services.Dialogs.Current!).AcceptCommand.ExecuteAsync(null);
        await made;
    }

    private static void Rename(FixtureApi api, string title)
    {
        var projects = JsonNode.Parse(File.ReadAllText(Path.Combine(Fixtures.Folder, "api", "projects.json")))!;
        projects["projects"]![0]!["title"] = title;
        api.Answers["/api/projects"] = projects.ToJsonString();
    }

    /// <summary>Every call of the client that sends one request: its public methods that take a cancellation token.</summary>
    private static MethodInfo[] Calls() =>
        [
            .. typeof(HarnessApi)
                .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(m => typeof(Task).IsAssignableFrom(m.ReturnType) && !m.IsGenericMethodDefinition)
                .Where(m => m.GetParameters().Any(p => p.ParameterType == typeof(CancellationToken))),
        ];

    private static async Task<Exception?> FailureAsync(HarnessApi api, MethodInfo call, CancellationToken token)
    {
        var arguments = call.GetParameters().Select(p => Argument(p.ParameterType, token)).ToArray();
        return await Record.ExceptionAsync(() => (Task)call.Invoke(api, arguments)!);
    }

    private static object? Argument(Type type, CancellationToken token)
    {
        if (type == typeof(CancellationToken))
        {
            return token;
        }
        if (type == typeof(string))
        {
            return "x";
        }
        if (type.IsAssignableFrom(typeof(string[])))
        {
            return new[] { "x" };
        }
        return type.IsValueType ? Activator.CreateInstance(type) : RuntimeHelpers.GetUninitializedObject(type);
    }

    /// <summary>A server that takes the request and never answers, or sends the headers and never the body.</summary>
    private sealed class Silent(bool headers = false) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            if (!headers)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new Endless() };
        }
    }

    private sealed class Endless : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.Delay(Timeout.Infinite);

        protected override Task SerializeToStreamAsync(
            Stream stream,
            TransportContext? context,
            CancellationToken cancellationToken
        ) => Task.Delay(Timeout.Infinite, cancellationToken);

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
