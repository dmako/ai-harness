using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The projects filter of a workspace's Board and Tasks: all or a chosen set of projects, what the closed picker
/// says, its check boxes by keyboard, the views following it in place, and the UI checks with 20 projects.
/// </summary>
public sealed class ProjectFilterTests
{
    private const string Root = "/api/workspaces/main";

    [Fact]
    public Task AllIsNoChoiceAndAChosenSetStaysAsChosen() =>
        Ui.RunAsync(() =>
        {
            var picks = new List<string>();
            var filter = new ProjectFilterViewModel(ids => picks.Add(string.Join(",", ids)));
            filter.Show(Members("Api", "Web"));
            filter.IsAll.Should().BeTrue();
            filter.Shown.Should().BeEmpty();
            (filter.Text, filter.Tip, filter.AccessibleName)
                .Should()
                .Be(("all projects", "All projects", "Projects: all projects"));

            filter.Items[1].Chosen = true;
            (filter.Text, filter.Tip, filter.AccessibleName).Should().Be(("Web", "Web", "Projects: Web"));
            filter.Items[0].Chosen = true;
            (filter.Text, filter.Tip, filter.AccessibleName)
                .Should()
                .Be(("2 projects", "Api, Web", "Projects: 2 projects: Api, Web"));
            picks.Should().Equal("p1", "p0,p1");

            // added later: not in the chosen set, although it was every project when chosen
            filter.Show(Members("Api", "Web", "Core"));
            filter.Shown.Should().Equal("p0", "p1");
            filter.Items[2].Chosen.Should().BeFalse();

            // one that left is ignored; when none of the chosen ones is left, all are shown
            filter.Show([Member("p1", "Web"), Member("p2", "Core")]);
            filter.Shown.Should().Equal("p1");
            filter.Show([Member("p2", "Core")]);
            filter.IsAll.Should().BeTrue();
            filter.Text.Should().Be("all projects");
            picks.Should().HaveCount(2, "showing the workspace's projects picks nothing");

            // back again, it is still chosen; unchecking the last one is all projects
            filter.Show(Members("Api", "Web"));
            filter.Shown.Should().Equal("p0", "p1");
            filter.Items[0].Chosen = false;
            filter.Items[1].Chosen = false;
            picks[^1].Should().BeEmpty();
            filter.IsAll.Should().BeTrue();

            filter.Items[0].Chosen = true;
            filter.ChooseAllCommand.Execute(null);
            filter.IsAll.Should().BeTrue();
            picks[^1].Should().BeEmpty();
            var count = picks.Count;
            filter.ChooseAllCommand.Execute(null);
            picks.Should().HaveCount(count, "all projects already: nothing changes");
            filter.Show(Members("Api", "Web", "Core"));
            filter.IsAll.Should().BeTrue("all projects includes those added later");
            return Task.CompletedTask;
        });

    [Fact]
    public Task TasksListChipsAndCountLineFollowAnySetAndKeepItOverALiveUpdate() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(3);
            var (window, _, model) = await OpenAsync("tasks", api);
            var tasks = (WorkspaceTasksViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => tasks.HasContent);
            Ui.Settle();
            tasks.Rows.Select(r => r.Project).Should().Equal("p0", "p1", "p2");
            tasks.CountText.Should().Be("3 tasks shown of 6 in 3 projects");

            var kept = Rows(window).Single(r => ((WorkspaceTaskRow)r.DataContext!).Project == "p0");
            tasks.ProjectFilter.Items[0].Chosen = true;
            tasks.ProjectFilter.Items[2].Chosen = true;
            Ui.Settle();

            tasks.Rows.Select(r => r.Project).Should().Equal("p0", "p2");
            tasks.StatusChips.Single(c => c.Key == "ready").Count.Should().Be(2);
            tasks.StatusChips.Single(c => c.Key == "done").Count.Should().Be(2);
            tasks.CountText.Should().Be("2 tasks shown of 4 in 2 of 3 projects");
            Rows(window).Should().Contain(kept, "an unchanged row keeps its controls");

            // a live update: the list is read again and the choice stays, without the project added meanwhile
            api.Answers[Root + "/tasks"] = TasksJson(4);
            await tasks.RefreshAsync(force: true);
            tasks.ProjectFilter.Items.Should().HaveCount(4);
            tasks.ProjectFilter.Shown.Should().Equal("p0", "p2");
            tasks.Rows.Select(r => r.Project).Should().Equal("p0", "p2");
            tasks.CountText.Should().Be("2 tasks shown of 4 in 2 of 4 projects");
            api.Posts.Should().BeEmpty("the choice on Tasks is not saved");
        });

    [Fact]
    public Task TheBoardKeepsItsUnchangedCardsAndScrollPositionWhenProjectsArePicked() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(3, ready: 16);
            var (window, _, model) = await OpenAsync("board", api);
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent && board.Pending is 0);
            Ui.Settle();
            var column = board.Columns.Single(c => c.Status == "ready");
            column.Count.Should().Be(48);
            var scroller = window
                .GetVisualDescendants()
                .OfType<TaskCard>()
                .First(c => ((TaskCardViewModel)c.DataContext!).Key.StartsWith("p0", StringComparison.Ordinal))
                .FindAncestorOfType<ScrollViewer>()!;
            scroller.Offset = new Vector(0, 200);
            Ui.Settle();
            var kept = Cards(window).Where(c => CardKey(c).StartsWith("p0", StringComparison.Ordinal)).ToArray();
            kept.Should().HaveCount(17);

            foreach (var item in new[] { 0, 1 })
            {
                board.ProjectFilter.Items[item].Chosen = true;
                await board.SavingProjects;
                await Ui.UntilAsync(() => board.Pending is 0);
                Ui.Settle();
            }

            column.Count.Should().Be(32);
            column.Tasks.Select(c => c.Key[..2]).Distinct().Should().Equal("p0", "p1");
            board.Columns.Single(c => c.Status == "done").Count.Should().Be(2);
            Cards(window).Where(c => kept.Contains(c)).Should().HaveCount(kept.Length, "unchanged cards are kept");
            scroller.Offset.Y.Should().Be(200);
            api.Posts[^1].Body.Should().Be("""{"projects":["p0","p1"]}""", "the latest pick is saved last");
        });

    [Fact]
    public Task AReadFromBeforeAPickDoesNotUndoIt() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(3);
            var (_, _, model) = await OpenAsync("board", api);
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent);

            // the next read is answered as things stand now, and kept back until after the pick
            var release = new TaskCompletionSource();
            api.Hold = _ => release.Task;
            var gets = api.Gets.Count;
            var stale = board.RefreshAsync(force: true);
            await Ui.UntilAsync(() => api.Gets.Count > gets);
            api.Hold = null;
            board.ProjectFilter.Items[0].Chosen = true;
            release.SetResult();
            await stale;
            await board.SavingProjects;

            board.ProjectFilter.Shown.Should().Equal("p0");
            board.Columns.Single(c => c.Status == "ready").Count.Should().Be(1);
        });

    [Fact]
    public Task AChoiceThatIsNotSavedIsAToastAndThePickerShowsWhatIsShown() =>
        Ui.RunAsync(async () =>
        {
            var api = Api(3);
            var (_, _, model) = await OpenAsync("board", api);
            var board = (BoardViewModel)((WorkspacePage)model.Page!).Body!;
            await Ui.UntilAsync(() => board.HasContent);

            api.Failures[Root + "/board"] = System.Net.HttpStatusCode.BadRequest;
            board.ProjectFilter.Items[0].Chosen = true;
            await board.SavingProjects;
            model.Services.Toasts.Items.Should().ContainSingle(t => t.Text == "The Board's choice was not saved");

            api.Failures.Clear();
            await board.RefreshAsync(force: true);
            board.ProjectFilter.IsAll.Should().BeTrue();
        });

    [Theory]
    [InlineData("board")]
    [InlineData("tasks")]
    public Task ThePickerWorksByKeyboardAndStaysOpenWhileSeveralArePicked(string view) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await OpenAsync(view, Api(20));
            var picker = window.GetVisualDescendants().OfType<ProjectFilter>().Single();
            var filter = (ProjectFilterViewModel)picker.DataContext!;
            await Ui.UntilAsync(() => filter.Items.Count is 20);
            Ui.Settle();
            var open = picker.FindControl<Button>("Open")!;
            var flyout = (Flyout)open.Flyout!;

            open.Focus(NavigationMethod.Tab);
            Press(window, Key.Enter, PhysicalKey.Enter);
            await Ui.UntilAsync(() => Focused(window) is CheckBox { Name: "All" });
            Press(window, Key.Tab, PhysicalKey.Tab);
            Press(window, Key.Space, PhysicalKey.Space);
            Press(window, Key.Tab, PhysicalKey.Tab);
            Press(window, Key.Space, PhysicalKey.Space);
            await Ui.UntilAsync(() => filter.Shown.Count is 2);
            filter.Shown.Should().Equal("p0", "p1");
            flyout.IsOpen.Should().BeTrue();
            open.GetValue(Avalonia.Automation.AutomationProperties.NameProperty)
                .Should()
                .Be("Projects: 2 projects: Project 0, Project 1");

            // round to the last one, which is scrolled into view, and on to All projects again
            for (var i = 0; i < 18; i++)
            {
                Press(window, Key.Tab, PhysicalKey.Tab);
            }
            var last = (CheckBox)Focused(window)!;
            ((ProjectFilterItem)last.DataContext!).Name.Should().Be("Project 19");
            var scroller = last.FindAncestorOfType<ScrollViewer>()!;
            scroller.Offset.Y.Should().BeGreaterThan(0);
            Press(window, Key.Tab, PhysicalKey.Tab);
            Focused(window).Should().BeOfType<CheckBox>().Which.Name.Should().Be("All");
            Press(window, Key.Space, PhysicalKey.Space);
            await Ui.UntilAsync(() => filter.IsAll);
            var all = (CheckBox)Focused(window)!;
            all.IsChecked.Should().BeTrue();
            Press(window, Key.Space, PhysicalKey.Space);
            all.IsChecked.Should().BeTrue("All projects does not toggle off");
            flyout.IsOpen.Should().BeTrue();

            Press(window, Key.Escape, PhysicalKey.Escape);
            flyout.IsOpen.Should().BeFalse();
            Focused(window).Should().BeSameAs(open);
        });

    [Theory]
    [InlineData("board")]
    [InlineData("tasks")]
    public Task TheViewAndItsOpenPickerPassTheUiChecksWith20Projects(string view) =>
        Ui.RunAsync(async () =>
        {
            await UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, _) = await OpenAsync(view, Api(20), width, height);
                    return window;
                }
            );

            var problems = new List<string>();
            foreach (var theme in UiChecks.Themes)
            {
                foreach (var (width, height) in UiChecks.Sizes)
                {
                    var (window, _, _) = await OpenAsync(view, Api(20), width, height);
                    window.RequestedThemeVariant = theme;
                    var picker = window.GetVisualDescendants().OfType<ProjectFilter>().Single();
                    var filter = (ProjectFilterViewModel)picker.DataContext!;
                    await Ui.UntilAsync(() => filter.Items.Count is 20);
                    filter.Items[0].Chosen = true;
                    filter.Items[19].Chosen = true;
                    Ui.Settle();
                    var open = picker.FindControl<Button>("Open")!;
                    open.Flyout!.ShowAt(open);
                    await Ui.UntilAsync(() => Boxes(window).Length is 20);
                    Ui.Settle();

                    var presenter = window.GetVisualDescendants().OfType<FlyoutPresenter>().Single();
                    var at = presenter.TranslatePoint(default, window)!.Value;
                    var box = new Rect(at, presenter.Bounds.Size);
                    if (!new Rect(window.ClientSize).Inflate(1).Contains(box))
                    {
                        problems.Add($"[{width}x{height} {theme}] the popup {box} leaves the window");
                    }
                    var scroller = Boxes(window)[0].FindAncestorOfType<ScrollViewer>()!;
                    scroller.Extent.Height.Should().BeGreaterThan(scroller.Viewport.Height, "20 projects scroll");
                    problems.AddRange(
                        UiChecks.Check(window, popups: true).Select(p => $"[{width}x{height} {theme}] {p}")
                    );
                    // the box of a chosen project is filled with its colour
                    var chosen = Boxes(window)[0];
                    var square = chosen
                        .GetVisualDescendants()
                        .OfType<Border>()
                        .Single(b => b.Name == "NormalRectangle");
                    Application.Current!.TryGetResource("Bp.teal", theme, out var teal).Should().BeTrue();
                    ((Avalonia.Media.ISolidColorBrush)square.Background!)
                        .Color.Should()
                        .Be(((Avalonia.Media.ISolidColorBrush)teal!).Color);
                    window.Close();
                }
            }
            problems.Should().BeEmpty(string.Join("\n", problems));
        });

    private static void Press(Window window, Key key, PhysicalKey physical)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Ui.Settle();
    }

    private static object? Focused(Window window) => window.FocusManager.GetFocusedElement();

    private static CheckBox[] Boxes(Window window) =>
        [.. window.GetVisualDescendants().OfType<CheckBox>().Where(c => c.Classes.Contains("projcheck"))];

    private static TaskCard[] Cards(Window window) => [.. window.GetVisualDescendants().OfType<TaskCard>()];

    private static string CardKey(TaskCard card) => ((TaskCardViewModel)card.DataContext!).Key;

    private static Border[] Rows(Window window) =>
        [.. window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("trow"))];

    private static TaskProject Member(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Tasks = 0,
        };

    private static TaskProject[] Members(params string[] names) => [.. names.Select((n, i) => Member("p" + i, n))];

    private static string MembersJson(int count) =>
        string.Join(
            ",",
            Enumerable.Range(0, count).Select(i => $$"""{"id":"p{{i}}","name":"Project {{i}}","tasks":2}""")
        );

    private static string TaskJson(int project, string id, string status) =>
        $$"""{"id":"{{id}}","title":"Work {{id}} of {{project}}","status":"{{status}}","priority":"medium","type":"feature","project":"p{{project}}"}""";

    /// <summary>Each project has one ready and one done task.</summary>
    private static string TasksJson(int count)
    {
        var tasks = Enumerable
            .Range(0, count)
            .SelectMany(p => new[] { TaskJson(p, "T-1", "ready"), TaskJson(p, "T-2", "done") });
        return $$"""{"projects":[{{MembersJson(count)}}],"tasks":[{{string.Join(",", tasks)}}]}""";
    }

    /// <summary>The Board of the chosen projects (none: all), each with <paramref name="ready"/> ready and one done task.</summary>
    private static string BoardJson(int count, int ready, params string[] chosen)
    {
        var shown = Enumerable.Range(0, count).Where(p => chosen.Length is 0 || chosen.Contains("p" + p)).ToArray();
        var readyTasks = shown.SelectMany(p => Enumerable.Range(0, ready).Select(i => TaskJson(p, "R-" + i, "ready")));
        var done = shown.Select(p => TaskJson(p, "D-1", "done"));
        return $$"""
            {"settings":{"sort":"priority","hide_done_days":7,"projects":[{{string.Join(
                ",",
                chosen.Select(c => $"\"{c}\"")
            )}}]},
             "defaults":{"sort":"priority","hide_done_days":7},
             "sorts":["priority","id","name","created","changed"],
             "hide_done_days_options":[1,3,7,14],
             "projects":[{{MembersJson(count)}}],
             "columns":[
               {"status":"ready","tasks":[{{string.Join(",", readyTasks)}}]},
               {"status":"done","tasks":[{{string.Join(",", done)}}]}],
             "blueprints":[]}
            """;
    }

    private static string ProjectJson(int i) =>
        $$"""{"id":"p{{i}}","title":"Project {{i}}","root":"C:/repos/p{{i}}","live":{"state":"ok","pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,"pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0},"workspaces":["main"]}""";

    private static FixtureApi Api(int count, int ready = 1)
    {
        var api = new FixtureApi();
        api.Answers["/api/projects"] =
            $$"""{"projects":[{{string.Join(",", Enumerable.Range(0, count).Select(ProjectJson))}}]}""";
        var members = string.Join(
            ",",
            Enumerable
                .Range(0, count)
                .Select(i => $$"""{"project_id":"p{{i}}","project":"p{{i}}","root":"C:/repos/p{{i}}"}""")
        );
        api.Answers["/api/workspaces"] =
            $$"""{"workspaces":[{"id":"ws_main","name":"main","title":"Main workspace","created":"2026-11-01T10:00:00Z","members":[{{members}}]}]}""";
        api.Answers[Root + "/board"] = BoardJson(count, ready);
        api.Answers[Root + "/tasks"] = TasksJson(count);
        // the Board is read again after a pick: answer it with what was saved, as the server does
        api.Reply = (path, body) =>
        {
            if (path is Root + "/board" && JsonNode.Parse(body)!["projects"] is JsonArray chosen)
            {
                api.Answers[path] = BoardJson(count, ready, [.. chosen.Select(c => c!.GetValue<string>())]);
            }
            return "{}";
        };
        return api;
    }

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        string view,
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var opened = await Ui.OpenMainAsync(width, height, api: api, address: $"#/w/main/{view}");
        await Ui.UntilAsync(() => opened.Model.Page is WorkspacePage { Body: SectionViewModel { HasContent: true } });
        Ui.Settle();
        return opened;
    }
}
