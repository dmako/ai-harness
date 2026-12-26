using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Navigation;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The start shows the UI first and each item once it is there (TASK-0297): the shell before its lists, a project the
/// server still reads (state "checking") as loading and nothing else, one whose state cannot be read with the reason
/// and Retry, and every row in its place while states arrive.
/// </summary>
public sealed class StartTests
{
    private const int Count = 24;
    private const int Members = 8;
    private const string Slow = "prj_05";
    private static readonly string[] ListPaths = ["/api/projects", "/api/workspaces", "/api/sidebar"];

    /// <summary>A machine of 24 projects, the first eight in a workspace; each project's state can be set.</summary>
    private sealed class Machine
    {
        private readonly Dictionary<string, JsonObject> _live = new(StringComparer.Ordinal);

        public Machine()
        {
            foreach (var id in Ids)
            {
                Set(id, "ok");
            }
            var members = string.Join(',', Ids.Take(Members).Select(id => $$"""{"project_id":"{{id}}"}"""));
            Server.Answers["/api/workspaces"] =
                $$"""{"workspaces":[{"id":"ws_one","name":"one","title":"One","members":[{{members}}]}]}""";
        }

        public FixtureApi Server { get; } = new();

        public static string[] Ids { get; } = [.. Enumerable.Range(0, Count).Select(n => $"prj_{n:00}")];

        public static string TitleOf(string id) => "Project " + id[4..];

        public void Set(string id, string state, string? detail = null, int failed = 0, int proposals = 0)
        {
            var live = JsonNode
                .Parse(
                    """
                    {"pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,
                     "pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0}
                    """
                )!
                .AsObject();
            live["state"] = state;
            live["checks_failed"] = failed;
            live["pending_proposals"] = proposals;
            if (detail is not null)
            {
                live["detail"] = detail;
            }
            _live[id] = live;
            Server.Answers["/api/projects"] = new JsonObject
            {
                ["projects"] = new JsonArray([
                    .. _live.Select(p => new JsonObject
                    {
                        ["id"] = p.Key,
                        ["title"] = TitleOf(p.Key),
                        ["root"] = "/repos/" + p.Key,
                        ["live"] = p.Value.DeepClone(),
                    }),
                ]),
            }.ToJsonString();
        }

        /// <summary>The server tells that these projects' states are there.</summary>
        public void Tell(params string[] ids) =>
            Server.Change(
                JsonSerializer.Serialize(
                    new
                    {
                        projects = ids,
                        kinds = ids.ToDictionary(id => id, _ => new[] { "summary" }, StringComparer.Ordinal),
                    }
                )
            );
    }

    [Fact]
    public Task OneProjectStillBeingReadHoldsNothingElseBackAndOnlyItShowsThatItLoads() =>
        Ui.RunAsync(async () =>
        {
            // the server reads this project for 20 s: its list says so, and what only it can answer waits
            var machine = new Machine();
            machine.Set(Slow, "checking", "still being read; its state shows here once it is");
            var read = new TaskCompletionSource();
            machine.Server.Hold = path =>
                path.StartsWith("/api/projects/" + Slow, StringComparison.Ordinal) ? read.Task : Task.CompletedTask;

            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: machine.Server,
                fastLive: true,
                address: "#/p/prj_11/board"
            );
            var board = (BoardViewModel)((ProjectPage)model.Page!).Body!;
            await Ui.UntilAsync(() => !model.Services.Live.Loading);

            board.HasContent.Should().BeTrue("the opened page loads as ever");
            board.Error.Should().BeNull();
            model.Error.Should().BeNull();
            var workspace = model.Workspaces.Single();
            workspace.Count.Should().Be(Members);
            model.Outside.Select(p => p.Name).Should().Equal(Machine.Ids.Skip(Members).Select(Machine.TitleOf));
            var rows = workspace.Members.Concat(model.Outside).ToArray();
            rows.Where(p => p.StateKind != "ok").Select(p => p.Id).Should().Equal(Slow);
            var slow = rows.Single(p => p.Id == Slow);
            slow.StateKind.Should().Be("checking");
            slow.HasWaiting.Should().BeFalse("nothing is known to wait in it");
            workspace.HasWaiting.Should().BeFalse();
            var mark = Mark(window, Slow);
            mark.Kind.Should().Be("st-checking", "neither a warning nor a failure");
            mark.Classes.Should().NotContain(["g-ok", "g-warn", "g-bad", "g-stale"]);
            AutomationProperties.GetName(mark).Should().StartWith("checking");

            read.SetResult();
            machine.Set(Slow, "ok", proposals: 2);
            machine.Tell(Slow);
            await Ui.UntilAsync(() => slow.StateKind == "ok");
            slow.Waiting.Should().Be(2);
            workspace.Waiting.Should().Be(2);
            Mark(window, Slow).Should().BeSameAs(mark, "the row was kept");
            window.Close();
        });

    [Fact]
    public Task TheNamesShowBeforeTheServerHasReadAnyProject() =>
        Ui.RunAsync(async () =>
        {
            var (window, model, answers, http) = Open("#/p/prj_11/board", out var started, known: true);
            await Ui.UntilAsync(() => model.Page is ProjectPage && model.Board is { HasContent: true });
            Ui.Settle();
            started.IsCompleted.Should().BeFalse("the states are still being read");
            var rows = Rows(window);
            rows.Should().HaveCount(Count).And.OnlyContain(r => ((NavProject)r.DataContext!).StateKind == "checking");
            var page = model.Page;

            answers.SetResult();
            await started;
            Ui.Settle();
            Rows(window).Should().Equal(rows).And.OnlyContain(r => ((NavProject)r.DataContext!).StateKind == "ok");
            model.Page.Should().BeSameAs(page);
            window.Close();
            http.Dispose();
        });

    [Fact]
    public Task AStateThatCameBeforeTheStreamOpenedIsAskedForOnceItIsOpen() =>
        Ui.RunAsync(async () =>
        {
            // the first list is answered at once, the second one waits for the states a while
            var machine = new Machine();
            machine.Set(Slow, "checking");
            var asked = 0;
            machine.Server.Hold = path =>
            {
                if (path is "/api/projects" && ++asked is 2)
                {
                    // read just after the list was answered: another page's stream had the change
                    machine.Set(Slow, "ok");
                }
                return Task.CompletedTask;
            };

            var (window, api, model) = await Ui.OpenMainAsync(1280, 800, api: machine.Server, address: "#/");
            await Ui.UntilAsync(() => model.Workspaces.Single().Members.Single(p => p.Id == Slow).StateKind == "ok");

            api.GetsWithQuery.Where(g =>
                    g.StartsWith("/api/projects", StringComparison.Ordinal) && g.Split('/').Length is 3
                )
                .Should()
                .Equal("/api/projects?wait=0", "/api/projects", "/api/projects");
            window.Close();
        });

    [Fact]
    public Task ListsThatFailWhenTheStreamOpensKeepThePage() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            machine.Set(Slow, "checking");
            var asked = 0;
            machine.Server.Hold = path =>
            {
                if (path is "/api/projects" && ++asked is 2)
                {
                    // the start has its answer; the next one, asked for as the stream opens, does not come
                    machine.Server.Timeouts.Add("/api/projects");
                }
                return Task.CompletedTask;
            };

            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: machine.Server, address: "#/");
            await Ui.UntilAsync(() => model.Error is not null);

            asked.Should().Be(2, "the one that failed was the third");
            model.Page.Should().BeOfType<HomePage>();
            model.Workspaces.Single().Members.Should().HaveCount(Members);
            window.Close();
        });

    [Fact]
    public Task HomeCountsAProjectStillBeingReadNowhere() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            machine.Set(Slow, "checking");
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: machine.Server, address: "#/");
            var home = (HomePage)model.Page!;
            home.Tiles.Select(t => (t.Label, t.Value, t.Note))
                .Should()
                .Equal(
                    ("Projects", "24", "1 still being read"),
                    ("Waiting for you", "0", "1 project still being read"),
                    ("Proposals to review", "0", "1 project still being read"),
                    ("Failing checks", "0", "1 project still being read")
                );
            model.Workspaces.Single().States.Should().Equal(new ProjectStateCount("ok", Members - 1));

            model.Navigate("#/w/one/members");
            var page = (WorkspacePage)model.Page!;
            (page.HealthWords, page.HealthKind).Should().Be(("1 project still being read", "checking"));
            window.Close();
        });

    [Fact]
    public Task TheOpenedProjectStillBeingReadShowsItsViewLoadingAndFillsIt() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            machine.Set(Slow, "checking");
            var read = new TaskCompletionSource();
            machine.Server.Hold = path =>
                path.StartsWith("/api/projects/" + Slow, StringComparison.Ordinal) ? read.Task : Task.CompletedTask;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: machine.Server,
                fastLive: true,
                address: $"#/p/{Slow}/overview"
            );
            var page = (ProjectPage)model.Page!;
            var overview = page.Body.Should().BeOfType<OverviewViewModel>().Subject;
            model.Services.Live.Loading.Should().BeTrue("its skeleton shows until the server has read it");
            page.CanRetry.Should().BeFalse("nothing failed");

            read.SetResult();
            machine.Set(Slow, "ok");
            machine.Tell(Slow);
            await Ui.UntilAsync(() => !model.Services.Live.Loading && page.Project.Live.State == "ok");
            page.Body.Should().BeSameAs(overview);
            window.Close();
        });

    [Theory]
    [InlineData("ok")]
    [InlineData("checking")]
    public Task AProjectThatCannotBeReadSaysWhyAndIsAskedForAgain(string first) =>
        Ui.RunAsync(async () =>
        {
            const string Reason = "database disk image is malformed";
            var machine = new Machine();
            machine.Set(Slow, first is "ok" ? "error" : first, Reason);
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: machine.Server,
                fastLive: true,
                address: $"#/p/{Slow}/overview"
            );
            if (first is "checking")
            {
                machine.Set(Slow, "error", Reason);
                machine.Tell(Slow);
            }
            var page = (ProjectPage)model.Page!;
            await Ui.UntilAsync(() => page.Body is UnreadableBody);
            Ui.Settle();

            model.Error.Should().BeNull("one project's failure is not the UI's");
            model.Outside.Should().OnlyContain(p => p.StateKind == "ok");
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Should()
                .Contain(t => t.Text == Reason && t.IsEffectivelyVisible);
            var mark = Mark(window, Slow);
            mark.Kind.Should().Be("st-fail");
            ToolTip.GetTip(mark).Should().Be("error: " + Reason);
            UiChecks.Check(window).Should().BeEmpty();

            var retry = Button(window, "RetryState");
            machine.Set(Slow, "ok");
            retry.Command!.Execute(null);
            await Ui.UntilAsync(() => page.Body is OverviewViewModel && !model.Services.Live.Loading);
            Ui.Settle();
            retry.IsEffectivelyVisible.Should().BeFalse();
            mark.Kind.Should().Be("st-ok");
            window.Close();
        });

    [Fact]
    public Task RowsKeepTheirControlsFocusAndScrollWhileEveryStateArrives() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            foreach (var id in Machine.Ids)
            {
                machine.Set(id, "checking");
            }
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                420,
                api: machine.Server,
                fastLive: true,
                address: "#/p/prj_20/health"
            );
            Ui.Settle();
            var before = Rows(window);
            before.Should().HaveCount(Count);
            var scroller = before[0].GetVisualAncestors().OfType<ScrollViewer>().First();
            var focused = before[^3];
            focused.Focus();
            Ui.Settle();
            var offset = scroller.Offset;
            offset.Y.Should().BePositive("the focused row was scrolled to");

            // they arrive in two parts, one of them with something to do in a row
            var arrived = 0;
            foreach (var part in Machine.Ids.Chunk(Count / 2))
            {
                arrived += part.Length;
                foreach (var id in part)
                {
                    machine.Set(id, "ok", failed: id is "prj_02" or "prj_21" ? 1 : 0);
                }
                machine.Tell(part);
                await Ui.UntilAsync(() =>
                    model.Workspaces.Single().Members.Concat(model.Outside).Count(p => p.StateKind == "ok") == arrived
                );
                Ui.Settle();
                Rows(window).Should().Equal(before, "every row keeps its place and its controls");
                focused.IsFocused.Should().BeTrue();
                scroller.Offset.Should().Be(offset);
            }
            before
                .Single(r => r.Classes.Contains("current"))
                .DataContext.Should()
                .Be(model.Outside.Single(p => p.Id == "prj_20"));
            model.Workspaces.Single().Waiting.Should().Be(1);
            window.Close();
        });

    [Fact]
    public Task HomesAndTheWorkspacesCardsStayWhenAStateArrives() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            machine.Set(Slow, "checking");
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: machine.Server,
                fastLive: true,
                address: "#/"
            );
            Ui.Settle();
            var home = Links(window.GetVisualDescendants().OfType<HomeView>().Single());
            home.Should().HaveCountGreaterThan(14);

            machine.Set(Slow, "ok");
            machine.Tell(Slow);
            await Ui.UntilAsync(() => model.Workspaces.Single().Members.All(p => p.StateKind == "ok"));
            Ui.Settle();
            Links(window.GetVisualDescendants().OfType<HomeView>().Single()).Should().Equal(home);

            model.Navigate("#/w/one/overview");
            Ui.Settle();
            var overview = (WorkspaceOverviewViewModel)((WorkspacePage)model.Page!).Body!;
            var tiles = overview.Tiles.ToArray();
            machine.Set(Slow, "error", "gone");
            machine.Tell(Slow);
            await Ui.UntilAsync(() => overview.Tiles.Any(t => t.Kind == "bad"));
            overview
                .Tiles.Should()
                .HaveCount(tiles.Length)
                .And.OnlyContain(t => tiles.Contains(t), "each member keeps its card");
            window.Close();
        });

    [Fact]
    public Task TheShellAndAPageThatNeedsNoListAreThereBeforeTheLists() =>
        Ui.RunAsync(async () =>
        {
            var (window, model, answers, http) = Open("#/machine", out var started);
            Ui.Settle();
            model.Page.Should().BeOfType<MachinePage>("the machine's page needs no list of projects");
            Texts(window).Should().NotContain(t => t.StartsWith("No projects", StringComparison.Ordinal));
            Texts(window).Should().NotContain(t => t.StartsWith("No workspaces", StringComparison.Ordinal));
            Named(window, "SidebarLoading").IsEffectivelyVisible.Should().BeTrue();

            model.Navigate("#/p/prj_11/health");
            Ui.Settle();
            model.Page.Should().BeOfType<LoadingPage>();
            UiChecks.Check(window).Should().BeEmpty();

            answers.SetResult();
            await started;
            model.Page.Should().BeOfType<ProjectPage>();
            Ui.Settle();
            Named(window, "SidebarLoading").IsEffectivelyVisible.Should().BeFalse();
            model.Outside.Should().HaveCount(Count - Members);
            window.Close();
            http.Dispose();
        });

    [Fact]
    public Task ListsThatFailedAtTheStartAreAskedForAgainWithRetry() =>
        Ui.RunAsync(async () =>
        {
            var (window, model, answers, http) = Open("#/", out var started, failing: true);
            answers.SetResult();
            await started;
            Ui.Settle();
            Texts(window).Should().Contain(t => t.Contains("fixture failure 500", StringComparison.Ordinal));
            Texts(window).Should().NotContain(t => t.StartsWith("No projects", StringComparison.Ordinal));

            Api(http).Failures.Clear();
            Button(window, "RetryLists").Command!.Execute(null);
            await Ui.UntilAsync(() => model.Page is HomePage);
            model.Error.Should().BeNull();
            window.Close();
            http.Dispose();
        });

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, FixtureApi> Apis = [];

    private static FixtureApi Api(HttpClient http) =>
        Apis.TryGetValue(http, out var api) ? api : throw new InvalidOperationException();

    /// <summary>The main view started, its lists not answered until the returned source completes.</summary>
    private static (Window Window, MainViewModel Model, TaskCompletionSource Answers, HttpClient Http) Open(
        string address,
        out Task started,
        bool failing = false,
        bool known = false
    )
    {
        var machine = new Machine();
        var answers = new TaskCompletionSource();
        if (known)
        {
            // what the server answers at once: names, and no state yet
            foreach (var id in Machine.Ids)
            {
                machine.Set(id, "checking");
            }
            machine.Server.Answers["/api/projects?wait=0"] = machine.Server.Answers["/api/projects"];
            foreach (var id in Machine.Ids)
            {
                machine.Set(id, "ok");
            }
        }
        machine.Server.Hold = path =>
            ListPaths.Contains(path)
            && !(known && machine.Server.GetsWithQuery.Count(g => g.StartsWith(path, StringComparison.Ordinal)) is 1)
                ? answers.Task
                : Task.CompletedTask;
        if (failing)
        {
            machine.Server.Failures["/api/projects"] = HttpStatusCode.InternalServerError;
        }
        var http = new HttpClient(machine.Server) { BaseAddress = Ui.Server };
        Apis.Add(http, machine.Server);
#pragma warning disable CA2000 // disposed by the window's Closed handler
        var services = Ui.Services(http, navigation: new InMemoryNavigation(address));
#pragma warning restore CA2000
        var model = new MainViewModel(services);
        var window = Ui.Show(new MainView { DataContext = model }, 1280, 800);
        window.Closed += (_, _) =>
        {
            model.Dispose();
            services.Dispose();
        };
        started = model.StartAsync(TestContext.Current.CancellationToken);
        return (window, model, answers, http);
    }

    /// <summary>The sidebar's project rows, top to bottom.</summary>
    private static AppLink[] Rows(Window window) => Links(window.GetVisualDescendants().OfType<Sidebar>().Single());

    private static AppLink[] Links(Control under) =>
        [
            .. under
                .GetVisualDescendants()
                .OfType<AppLink>()
                .Where(l => l.DataContext is NavProject && !l.Classes.Contains("ws")),
        ];

    /// <summary>The state mark of a project's sidebar row.</summary>
    private static Icon Mark(Window window, string id) =>
        Rows(window)
            .Single(l => l.DataContext is NavProject p && p.Id == id)
            .GetVisualDescendants()
            .OfType<Icon>()
            .Single(i => i.Classes.Contains("state"));

    private static Control Named(Window window, string name) =>
        window.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);

    private static Button Button(Window window, string name) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name && b.IsEffectivelyVisible);

    private static string[] Texts(Window window) =>
        [
            .. window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text ?? ""),
        ];
}
