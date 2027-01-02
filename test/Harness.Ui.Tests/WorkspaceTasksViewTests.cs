using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using CommunityToolkit.Mvvm.Input;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A workspace's Board and Tasks against the fixture API: every member's tasks, each naming its project in the
/// project's colour (two members may use the same task id), the project picker and what it saves, a task opened in
/// its own project, and a member that could not be read.
/// </summary>
public sealed class WorkspaceTasksViewTests
{
    private const string Root = "/api/workspaces/main";

    private const string Projects = """
        {"projects":[
          {"id":"prj_fixture","title":"Fixture project","root":"C:\\repos\\fixture","live":{"state":"ok","pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,"pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0},"workspaces":["main"]},
          {"id":"prj_api","name":"api","title":"Api","root":"C:\\repos\\api","live":{"state":"ok","pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,"pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0},"workspaces":["main"]}]}
        """;

    private const string Workspaces = """
        {"workspaces":[{"id":"ws_main","name":"main","title":"Main workspace","created":"2026-11-01T10:00:00Z","members":[
          {"project_id":"prj_fixture","project":"fixture","root":"C:/repos/fixture","title":"Fixture project"},
          {"project_id":"prj_api","project":"api","root":"C:/repos/api","title":"Api"},
          {"project_id":"prj_gone","project":"gone","root":"C:/repos/gone"}]}]}
        """;

    private const string Members = """
        [{"id":"prj_fixture","name":"fixture","title":"Fixture project","tasks":2},
         {"id":"prj_api","name":"api","title":"Api","tasks":2},
         {"id":"prj_gone","name":"prj_gone","tasks":0,"note":"not registered on this machine"}]
        """;

    private static string Board(params string[] chosen) =>
        $$"""
        {"settings":{"sort":"priority","hide_done_days":7,"projects":[{{string.Join(
            ",",
            chosen.Select(c => $"\"{c}\"")
        )}}]},
         "defaults":{"sort":"priority","hide_done_days":7},
         "sorts":["priority","id","name","created","changed"],
         "hide_done_days_options":[1,3,7,14],
         "projects":{{Members}},
         "columns":[
           {"status":"backlog","tasks":[]},
           {"status":"ready","tasks":[
             {"id":"TASK-0001","title":"Shared id in the api","status":"ready","priority":"high","type":"feature","blueprint":"BP-1","project":"prj_api"},
             {"id":"TASK-0001","title":"Shared id in the fixture","status":"ready","priority":"medium","type":"bug","project":"prj_fixture"}]},
           {"status":"claimed","tasks":[]},
           {"status":"in_progress","tasks":[
             {"id":"TASK-0002","title":"Fixture work","status":"in_progress","priority":"low","type":"chore","project":"prj_fixture"}]},
           {"status":"review","tasks":[]},
           {"status":"done","tasks":[
             {"id":"API-7","title":"Api done","status":"done","priority":"medium","type":"feature","project":"prj_api"}]},
           {"status":"blocked","tasks":[]}],
         "blueprints":[{"id":"BP-1","title":"Api blueprint","color":"rose","project":"prj_api"}]}
        """;

    private const string Tasks = $$"""
        {"projects":{{Members}},
         "tasks":[
           {"id":"TASK-0001","title":"Shared id in the fixture","status":"ready","priority":"medium","type":"bug","project":"prj_fixture"},
           {"id":"TASK-0002","title":"Fixture work","status":"in_progress","priority":"low","type":"chore","project":"prj_fixture"},
           {"id":"TASK-0001","title":"Shared id in the api","status":"ready","priority":"high","type":"feature","blueprint":"BP-1","project":"prj_api"},
           {"id":"API-7","title":"Api done","status":"done","priority":"medium","type":"feature","project":"prj_api"}]}
        """;

    [Fact]
    public Task TheWorkspaceHasTasksAndBoardTabs() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("overview", Api());

            ((WorkspacePage)model.Page!)
                .Tabs.Select(t => t.Label)
                .Should()
                .Equal("Overview", "Architecture", "Knowledge", "Tasks", "Board", "Issues", "Members");
        });

    [Fact]
    public Task TheBoardShowsEveryMembersCardsEachNamingItsProject() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("board", Api());
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent);
            Ui.Settle();

            model.Board.Should().BeSameAs(board, "the workspace's Board fills the window as a project's does");
            var cards = Cards(window);
            cards
                .Select(c => (TaskCardViewModel)c.DataContext!)
                .Select(c => c.ProjectName + ":" + c.Id)
                .Should()
                .Equal("Api:TASK-0001", "Fixture project:TASK-0001", "Fixture project:TASK-0002", "Api:API-7");
            var api = cards[0];
            var tag = api.FindControl<Border>("ProjectTag")!;
            tag.IsVisible.Should().BeTrue();
            tag.Classes.Should().Contain("bp-orange", "Api is the second member: the second colour");
            cards[1].FindControl<Border>("ProjectTag")!.Classes.Should().Contain("bp-teal");
            api.FindControl<Border>("BlueprintFrame")!
                .Classes.Should()
                .Contain("bp-rose", "the blueprint is the api's own");
            api.FindControl<Button>("OpenTask")!.CommandParameter.Should().Be("prj_api\u0001TASK-0001");
            ((TaskCardViewModel)api.DataContext!).Link.ToString().Should().EndWith("#/p/prj_api/work/tasks/TASK-0001");

            var view = window.GetVisualDescendants().OfType<BoardView>().Single();
            view.FindControl<ProjectFilter>("ProjectFilter")!.IsEffectivelyVisible.Should().BeTrue();
            view.FindControl<ComboBox>("BlueprintPicker")!.IsEffectivelyVisible.Should().BeFalse();
            board.ProjectFilter.Items.Select(p => p.Name).Should().Equal("Fixture project", "Api", "prj_gone");
            board.ProjectFilter.Items.Select(p => p.Color).Should().Equal("teal", "orange", "blue");
            board.ProjectFilter.Text.Should().Be("all projects");
            board.Unreadable.Should().Be("prj_gone: not registered on this machine");
        });

    [Fact]
    public Task PickingAProjectSavesItForTheWorkspaceAndReloads() =>
        Ui.RunAsync(async () =>
        {
            var fixture = Api();
            var (_, _, model) = await OpenAsync("board", fixture);
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent);
            var gets = fixture.Gets.Count(g => g == Root + "/board");
            fixture.Answers[Root + "/board"] = Board("prj_api");

            board.ProjectFilter.Items.Single(p => p.Id == "prj_api").Chosen = true;
            await board.SavingProjects;

            var post = fixture.Posts.Should().ContainSingle().Subject;
            post.Path.Should().Be(Root + "/board");
            post.Body.Should().Be("""{"projects":["prj_api"]}""");
            fixture.Gets.Count(g => g == Root + "/board").Should().Be(gets + 1);
            board.ProjectFilter.Text.Should().Be("Api");
        });

    [Fact]
    public Task OpeningACardOpensTheTaskInItsOwnProject() =>
        Ui.RunAsync(async () =>
        {
            var fixture = Api();
            var (_, _, model) = await OpenAsync("board", fixture);
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent);

            _ = board.OpenTaskCommand.ExecuteAsync("prj_api\u0001TASK-0001");
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is TaskDialog);

            var dialog = (TaskDialog)model.Services.Dialogs.Current!;
            dialog.Title.Should().Be("TASK-0001 · Shared id in the api");
            dialog.Sub.Should().Be("Api · In blueprint BP-1");
            await Ui.UntilAsync(() =>
                fixture.Gets.Any(g => g.StartsWith("/api/projects/prj_api/", StringComparison.Ordinal))
            );
            fixture
                .Gets.Should()
                .NotContain(g => g.StartsWith("/api/projects/prj_fixture/tasks/TASK-0001", StringComparison.Ordinal));
        });

    [Fact]
    public Task TheTasksListNamesEachRowsProjectAndFilters() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("tasks", Api());
            var tasks = (WorkspaceTasksViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => tasks.HasContent);
            Ui.Settle();

            // the open statuses at first: ready by priority, then in progress; done is filtered out
            tasks
                .Rows.Select(r => $"{r.ProjectName}:{r.Task.Id}")
                .Should()
                .Equal("Api:TASK-0001", "Fixture project:TASK-0001", "Fixture project:TASK-0002");
            tasks.Rows.Select(r => r.ProjectClass).Should().Equal("bp-orange", "bp-teal", "bp-teal");
            tasks.CountText.Should().Be("3 tasks shown of 4 in 3 projects");
            tasks.Unreadable.Should().Be("prj_gone: not registered on this machine");
            var view = window.GetVisualDescendants().OfType<WorkspaceTasksView>().Single();
            view.GetVisualDescendants()
                .OfType<Border>()
                .Count(b => b.Classes.Contains("projtag") && b.IsEffectivelyVisible)
                .Should()
                .Be(3, "every row shows its project");

            tasks.StatusChips.Single(c => c.Key == "done").On = true;
            tasks.Rows.Should().HaveCount(4);
            tasks.ProjectFilter.Items.Single(p => p.Id == "prj_api").Chosen = true;
            tasks.Rows.Select(r => r.Task.Title).Should().Equal("Shared id in the api", "Api done");
            tasks.StatusChips.Single(c => c.Key == "ready").Count.Should().Be(1);

            tasks.StatusChips.Single(c => c.Key == "ready").On = false;
            tasks.StatusChips.Single(c => c.Key == "done").On = false;
            tasks.Rows.Should().BeEmpty();
            tasks.Empty.Should().Be("No task matches these filters.");
        });

    [Theory]
    [InlineData("tasks")]
    [InlineData("board")]
    public Task ATaskIsDeferredFromTheWorkspaceInItsOwnProjectAndThePageFollows(string view) =>
        Ui.RunAsync(async () =>
        {
            const string Own = "/api/projects/prj_api/tasks";
            var fixture = Api();
            fixture.Answers[Own] = """
                {"tasks":[{"id":"TASK-0001","title":"Shared id in the api","status":"ready","priority":"high","type":"feature"}]}
                """;
            fixture.Answers["/api/projects/prj_api/blueprints"] = """{"blueprints":[]}""";
            fixture.Reply = (_, _) => "{}";
            var (_, _, model) = await OpenAsync(view, fixture);
            var page = ((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => ((SectionViewModel)page).HasContent);
            if (page is BoardViewModel board)
            {
                _ = board.OpenTaskCommand.ExecuteAsync("prj_api\u0001TASK-0001");
            }
            else
            {
                var tasks = (WorkspaceTasksViewModel)page;
                _ = tasks.OpenTaskCommand.ExecuteAsync(tasks.Rows[0]);
            }
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is TaskDialog);
            var dialog = (TaskDialog)model.Services.Dialogs.Current!;
            await dialog.Loaded;
            _ = ((IAsyncRelayCommand)dialog.Actions.Single(a => a.Label == "Defer…").Command).ExecuteAsync(null);
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is DeferTaskDialog);
            var form = (DeferTaskDialog)model.Services.Dialogs.Current!;
            var gets = fixture.Gets.Count(g => g == $"{Root}/{view}");
            form.Reason = "later";

            await form.AcceptCommand.ExecuteAsync(null);

            fixture.Posts.Should().ContainSingle().Which.Path.Should().Be(Own + "/TASK-0001/defer");
            await Ui.UntilAsync(() => fixture.Gets.Count(g => g == $"{Root}/{view}") == gets + 1);
        });

    [Fact]
    public Task AProjectTagLeadsToThatProjectsTasks() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("tasks", Api());
            var tasks = (WorkspaceTasksViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => tasks.HasContent);

            tasks.OpenProjectCommand.Execute(tasks.Rows[0]);
            await Ui.UntilAsync(() => model.Page is ProjectPage);

            model.Page.Should().BeOfType<ProjectPage>().Which.Id.Should().Be("prj_api");
        });

    private static List<TaskCard> Cards(Window window) => [.. window.GetVisualDescendants().OfType<TaskCard>()];

    private static FixtureApi Api()
    {
        var api = new FixtureApi();
        api.Answers["/api/projects"] = Projects;
        api.Answers["/api/workspaces"] = Workspaces;
        api.Answers[Root + "/board"] = Board();
        api.Answers[Root + "/tasks"] = Tasks;
        return api;
    }

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        string view,
        FixtureApi api
    )
    {
        var opened = await Ui.OpenMainAsync(1280, 800, api: api, address: $"#/w/main/{view}");
        await Ui.UntilAsync(() => opened.Model.Page is WorkspacePage { Body: not null });
        Ui.Settle();
        return opened;
    }
}
