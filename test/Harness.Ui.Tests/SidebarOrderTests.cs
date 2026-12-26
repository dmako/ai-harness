using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The sidebar's own order (TASK-0262): rows are dragged into place, a project dragged onto a workspace joins it, out
/// of one leaves it (with Undo), between two moves; Escape cancels a drag, Alt+Up/Down moves the focused row, the order
/// is kept on the server and Sort by name forgets it.
/// </summary>
public sealed class SidebarOrderTests
{
    private const string Ok =
        "\"live\":{\"state\":\"ok\",\"pending_proposals\":0,\"pending_arch_proposals\":0,\"pending_task_proposals\":0,\"pending_blueprint_proposals\":0,\"removed_from_project\":0,\"checks_failed\":0,\"checks_warned\":0}";

    /// <summary>
    /// A machine with workspaces alpha (Apple, Banana, Cherry) and beta (Date), and Elder and Fig outside: it answers
    /// the sidebar's lists and its writes (join, leave, the order) as the server would.
    /// </summary>
    private sealed class Machine
    {
        private readonly (string Id, string Name, string Title, List<string> Members)[] _workspaces =
        [
            ("ws_a", "alpha", "Alpha", ["p1", "p2", "p3"]),
            ("ws_b", "beta", "Beta", ["p4"]),
        ];

        private readonly (string Id, string Title)[] _projects =
        [
            ("p1", "Apple"),
            ("p2", "Banana"),
            ("p3", "Cherry"),
            ("p4", "Date"),
            ("p5", "Elder"),
            ("p6", "Fig"),
        ];

        private JsonObject _order = Empty();

        public FixtureApi Api { get; } = new();

        public Machine(JsonObject? order = null)
        {
            _order = order ?? Empty();
            Api.Reply = Reply;
            Publish();
        }

        private static JsonObject Empty() =>
            new()
            {
                ["workspaces"] = new JsonArray(),
                ["projects"] = new JsonArray(),
                ["members"] = new JsonObject(),
            };

        private void Publish()
        {
            Api.Answers["/api/projects"] =
                "{\"projects\":["
                + string.Join(
                    ",",
                    _projects.Select(p =>
                        $"{{\"id\":\"{p.Id}\",\"title\":\"{p.Title}\",\"root\":\"/{p.Id}\",{Ok},\"workspaces\":[{string.Join(",", _workspaces.Where(w => w.Members.Contains(p.Id)).Select(w => $"\"{w.Name}\""))}]}}"
                    )
                )
                + "]}";
            Api.Answers["/api/workspaces"] =
                "{\"workspaces\":["
                + string.Join(
                    ",",
                    _workspaces.Select(w =>
                        $"{{\"id\":\"{w.Id}\",\"name\":\"{w.Name}\",\"title\":\"{w.Title}\",\"members\":[{string.Join(",", w.Members.Select(m => $"{{\"project_id\":\"{m}\"}}"))}]}}"
                    )
                )
                + "]}";
            Api.Answers["/api/sidebar"] = _order.ToJsonString();
        }

        private string? Reply(string path, string body)
        {
            var change = JsonNode.Parse(body)!.AsObject();
            if (path == "/api/sidebar")
            {
                if (change["clear"]?.GetValue<bool>() is true)
                {
                    _order = Empty();
                }
                foreach (var key in new[] { "workspaces", "projects" })
                {
                    if (change[key] is JsonArray list)
                    {
                        _order[key] = list.DeepClone();
                    }
                }
                if (change["members"] is JsonObject members)
                {
                    foreach (var (id, list) in members)
                    {
                        _order["members"]![id] = list!.DeepClone();
                    }
                }
                Publish();
                return _order.ToJsonString();
            }
            var parts = path.Split('/');
            var workspace = _workspaces.Single(w => w.Name == parts[3]);
            if (parts[4] == "join")
            {
                workspace.Members.AddRange(change["project_ids"]!.AsArray().Select(n => n!.GetValue<string>()));
            }
            else if (parts[4] == "leave")
            {
                workspace.Members.Remove(change["project_id"]!.GetValue<string>());
            }
            Publish();
            return "{}";
        }
    }

    private static Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        Machine machine,
        int width = 1280
    ) => Ui.OpenMainAsync(width, 900, api: machine.Api, address: "#/");

    private static Sidebar Bar(Window window) => window.GetVisualDescendants().OfType<Sidebar>().Single();

    private static string[] WorkspaceTitles(MainViewModel model) => [.. model.Workspaces.Select(w => w.Title)];

    private static string[] Members(MainViewModel model, string title) =>
        [.. model.Workspaces.Single(w => w.Title == title).Members.Select(p => p.Name)];

    private static string[] Outside(MainViewModel model) => [.. model.Outside.Select(p => p.Name)];

    private static StackPanel Block(Window window, string title) =>
        Bar(window)
            .GetVisualDescendants()
            .OfType<StackPanel>()
            .First(p => p.Classes.Contains("wsblock") && p.DataContext is NavWorkspace w && w.Title == title);

    private static AppLink Header(Window window, string title) =>
        Block(window, title).GetVisualDescendants().OfType<AppLink>().First(l => l.Classes.Contains("ws"));

    private static AppLink Project(Window window, string name) =>
        Bar(window)
            .GetVisualDescendants()
            .OfType<AppLink>()
            .First(l => l.DataContext is NavProject p && p.Name == name && l.IsEffectivelyVisible);

    private static Point Top(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, 3), window)!.Value;

    private static Point Center(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    /// <summary>Presses on <paramref name="row"/> and moves far enough for a drag.</summary>
    private static void Grab(Window window, Control row)
    {
        var from = Center(row, window);
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(from + new Point(0, 12));
        Ui.Settle();
    }

    private static void Release(Window window, Point at)
    {
        window.MouseMove(at);
        Ui.Settle();
        window.MouseUp(at, MouseButton.Left);
    }

    private static Control[] Highlighted(Window window) =>
        [.. Bar(window).GetVisualDescendants().OfType<Control>().Where(c => c.Classes.Contains("droptarget"))];

    [Fact]
    public Task WithNoStoredOrderTheSidebarIsByNameAndAStoredOrderWinsWithNewItemsLast() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync(new Machine());
            WorkspaceTitles(model).Should().Equal("Alpha", "Beta");
            Members(model, "Alpha").Should().Equal("Apple", "Banana", "Cherry");
            Outside(model).Should().Equal("Elder", "Fig");
            Bar(window).FindControl<Button>("SortByName")!.IsVisible.Should().BeFalse("there is no order to forget");
            window.Close();

            var order = new JsonObject
            {
                ["workspaces"] = new JsonArray("ws_b"),
                ["projects"] = new JsonArray("p6"),
                ["members"] = new JsonObject { ["ws_a"] = new JsonArray("p3") },
            };
            var machine = new Machine(order);
            (window, _, model) = await OpenAsync(machine);
            WorkspaceTitles(model).Should().Equal("Beta", "Alpha");
            Members(model, "Alpha").Should().Equal("Cherry", "Apple", "Banana");
            Outside(model).Should().Equal("Fig", "Elder");

            // Sort by name forgets it
            var sort = Bar(window).FindControl<Button>("SortByName")!;
            sort.IsEffectivelyVisible.Should().BeTrue();
            sort.Command!.Execute(null);
            await Ui.UntilAsync(() => !model.HasOrder);
            machine
                .Api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Match<(string Path, string Body, string?, string?)>(p =>
                    p.Path == "/api/sidebar" && p.Body == """{"clear":true}"""
                );
            WorkspaceTitles(model).Should().Equal("Alpha", "Beta");
            Members(model, "Alpha").Should().Equal("Apple", "Banana", "Cherry");
            Outside(model).Should().Equal("Elder", "Fig");
            window.Close();
        });

    [Fact]
    public Task DraggingAMemberAboveAnotherReordersItsWorkspace() =>
        Ui.RunAsync(async () =>
        {
            var machine = new Machine();
            var (window, api, model) = await OpenAsync(machine);
            var cherry = Project(window, "Cherry");
            Grab(window, cherry);
            Bar(window).Dragging.Should().BeTrue();
            cherry.Classes.Should().Contain("dragged", "the dragged row is dimmed");

            var apple = Project(window, "Apple");
            window.MouseMove(Top(apple, window));
            Ui.Settle();
            AdornerLayer
                .GetAdorner(apple)
                .Should()
                .BeOfType<DropMarker>()
                .Which.After.Should()
                .BeFalse("the bar is above Apple");
            Release(window, Top(apple, window));

            await Ui.UntilAsync(() => Members(model, "Alpha")[0] == "Cherry");
            api.Posts.Should().ContainSingle().Which.Body.Should().Be("""{"members":{"ws_a":["p3","p1","p2"]}}""");
            Members(model, "Alpha").Should().Equal("Cherry", "Apple", "Banana");
            Bar(window)
                .GetVisualDescendants()
                .OfType<Control>()
                .Should()
                .NotContain(c => c.Classes.Contains("dragged"));
            model.Route.Page.Should().Be("home", "a drop is not a click");
            model.HasOrder.Should().BeTrue();
            window.Close();
        });

    [Fact]
    public Task DraggingAWorkspaceAboveAnotherReordersTheWorkspaces() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            Grab(window, Header(window, "Beta"));
            Block(window, "Beta").Classes.Should().Contain("dragged");
            var alpha = Block(window, "Alpha");
            window.MouseMove(Top(alpha, window));
            Ui.Settle();
            AdornerLayer.GetAdorner(alpha).Should().BeOfType<DropMarker>();
            Release(window, Top(alpha, window));

            await Ui.UntilAsync(() => WorkspaceTitles(model)[0] == "Beta");
            api.Posts.Should().ContainSingle().Which.Body.Should().Be("""{"workspaces":["ws_b","ws_a"]}""");
            window.Close();
        });

    [Fact]
    public Task DroppingAProjectOnAWorkspaceHighlightsItAndJoinsIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            Grab(window, Project(window, "Elder"));
            Bar(window)
                .FindControl<Border>("OutsideDrop")!
                .IsVisible.Should()
                .BeFalse("a project outside workspaces has nothing to leave");
            var beta = Header(window, "Beta");
            window.MouseMove(Center(beta, window));
            Ui.Settle();
            Highlighted(window).Should().ContainSingle().Which.Should().BeSameAs(Block(window, "Beta"));
            Block(window, "Beta")
                .Background.Should()
                .BeSameAs(
                    window.TryFindResource("AccentWash", window.ActualThemeVariant, out var wash) ? wash : null,
                    "the workspace is tinted"
                );
            Release(window, Center(beta, window));

            await Ui.UntilAsync(() => Members(model, "Beta").Contains("Elder"));
            api.Posts[0]
                .Should()
                .Match<(string Path, string Body, string?, string?)>(p =>
                    p.Path == "/api/workspaces/beta/join" && p.Body == """{"project_ids":["p5"]}"""
                );
            Members(model, "Beta").Should().Equal("Date", "Elder");
            Outside(model).Should().Equal("Fig");
            Highlighted(window).Should().BeEmpty();
            window.Close();
        });

    [Fact]
    public Task DraggingAMemberOutLeavesItsWorkspaceAndUndoPutsItBack() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            Grab(window, Project(window, "Apple"));
            var zone = Bar(window).FindControl<Border>("OutsideDrop")!;
            Ui.Settle();
            zone.IsEffectivelyVisible.Should().BeTrue("a workspace's project can be dropped outside");
            window.MouseMove(Center(zone, window));
            Ui.Settle();
            Highlighted(window).Should().ContainSingle().Which.Should().BeSameAs(zone);
            Release(window, Center(zone, window));

            await Ui.UntilAsync(() => Outside(model).Contains("Apple"));
            api.Posts.Select(p => p.Path).Should().StartWith(["/api/workspaces/alpha/leave"]);
            Members(model, "Alpha").Should().Equal("Banana", "Cherry");
            zone.IsVisible.Should().BeFalse();
            var toast = model.Services.Toasts.Items.Should().ContainSingle().Which;
            toast.Text.Should().Be("Removed Apple from Alpha");
            toast.HasAction.Should().BeTrue();
            toast.ActionLabel.Should().Be("Undo");

            await toast.Action!.ExecuteAsync(null);
            await Ui.UntilAsync(() => Members(model, "Alpha").Contains("Apple"));
            api.Posts.Should()
                .Contain(p => p.Path == "/api/workspaces/alpha/join" && p.Body == """{"project_ids":["p1"]}""");
            Members(model, "Alpha").Should().Equal(["Apple", "Banana", "Cherry"], "Undo puts it back where it was");
            Outside(model).Should().Equal("Elder", "Fig");
            window.Close();
        });

    [Fact]
    public Task DraggingAMemberIntoAnotherWorkspaceMovesIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            Grab(window, Project(window, "Date"));
            var banana = Project(window, "Banana");
            window.MouseMove(Top(banana, window));
            Ui.Settle();
            AdornerLayer.GetAdorner(banana).Should().BeOfType<DropMarker>();
            Release(window, Top(banana, window));

            await Ui.UntilAsync(() => Members(model, "Alpha").Contains("Date"));
            api.Posts.Select(p => p.Path)
                .Should()
                .Equal("/api/workspaces/alpha/join", "/api/workspaces/beta/leave", "/api/sidebar");
            api.Posts[2].Body.Should().Be("""{"members":{"ws_a":["p1","p4","p2","p3"]}}""");
            Members(model, "Alpha").Should().Equal("Apple", "Date", "Banana", "Cherry");
            Members(model, "Beta").Should().BeEmpty();
            model.Services.Toasts.Items.Should().BeEmpty("a move between workspaces removes nothing");
            window.Close();
        });

    [Fact]
    public Task EscapeCancelsADrag() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            var elder = Project(window, "Elder");
            Grab(window, elder);
            var beta = Header(window, "Beta");
            window.MouseMove(Center(beta, window));
            Ui.Settle();
            Highlighted(window).Should().ContainSingle();

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Ui.Settle();
            Bar(window).Dragging.Should().BeFalse();
            Highlighted(window).Should().BeEmpty();
            elder.Classes.Should().NotContain("dragged");
            window.MouseUp(Center(beta, window), MouseButton.Left);
            Ui.Settle();
            await Task.Delay(100);
            Ui.Settle();
            api.Posts.Should().BeEmpty("a cancelled drag moves nothing");
            Members(model, "Beta").Should().Equal("Date");
            window.Close();
        });

    [Fact]
    public Task AMoveThatTimesOutIsAToastAndLeavesTheSidebarAsItWas() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            // the pointer's drop: the write and the reload after it both time out
            api.Timeouts.UnionWith(["/api/sidebar", "/api/projects", "/api/workspaces", "/api/workspaces/{name}/join"]);
            Grab(window, Header(window, "Beta"));
            Release(window, Top(Block(window, "Alpha"), window));
            await Ui.UntilAsync(() => model.Services.Toasts.Items.Count is 1 && model.Error is not null);
            model.Services.Toasts.Items[0].Text.Should().Be("The sidebar's order was not saved");
            model.Services.Toasts.Items[0].Detail.Should().Be("POST /api/sidebar: no answer within 100 s");

            Grab(window, Project(window, "Elder"));
            Release(window, Center(Header(window, "Beta"), window));
            await Ui.UntilAsync(() => model.Services.Toasts.Items.Count is 2);
            model.Services.Toasts.Items[1].Text.Should().Be("The project was not moved");

            // Alt+Down
            Project(window, "Apple").Focus(NavigationMethod.Tab);
            window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            await Ui.UntilAsync(() => model.Services.Toasts.Items.Count is 3);
            Ui.Settle();

            WorkspaceTitles(model).Should().Equal("Alpha", "Beta");
            Members(model, "Alpha").Should().Equal("Apple", "Banana", "Cherry");
            Outside(model).Should().Equal("Elder", "Fig");
            window.Close();
        });

    [Fact]
    public Task AListReloadStartedBeforeAMoveDoesNotBringTheOldOrderBack() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            var held = new TaskCompletionSource();
            api.Hold = path => path is "/api/projects" ? held.Task : Task.CompletedTask;
            var before = api.Gets.Count(g => g is "/api/projects");
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => api.Gets.Count(g => g is "/api/projects") == before + 1);

            // the order is saved while that reload, which read the old one, still runs
            var orders = new List<string>();
            model.Workspaces.CollectionChanged += (_, _) => orders.Add(string.Join(",", WorkspaceTitles(model)));
            var moved = model.MoveWorkspaceAsync("beta", "alpha");
            await Ui.UntilAsync(() => api.Posts.Count is 1);
            api.Gets.Count(g => g is "/api/projects").Should().Be(before + 1, "the running reload is joined");
            held.SetResult();
            await moved;

            WorkspaceTitles(model).Should().Equal("Beta", "Alpha");
            orders.SkipWhile(o => o is not "Beta,Alpha").Should().OnlyContain(o => o == "Beta,Alpha");
            api.Gets.Count(g => g is "/api/projects").Should().Be(before + 2);
            window.Close();
        });

    [Fact]
    public Task AltUpAndDownMoveTheFocusedRow() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(new Machine());
            Project(window, "Apple").Focus(NavigationMethod.Tab);
            window.KeyPress(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            window.KeyRelease(Key.Down, RawInputModifiers.Alt, PhysicalKey.ArrowDown, null);
            await Ui.UntilAsync(() => Members(model, "Alpha")[0] == "Banana");
            api.Posts.Should().ContainSingle().Which.Body.Should().Be("""{"members":{"ws_a":["p2","p1","p3"]}}""");
            Ui.Settle();
            (window.FocusManager.GetFocusedElement() as AppLink)
                ?.DataContext.Should()
                .BeOfType<NavProject>()
                .Which.Name.Should()
                .Be("Apple", "the focus stays on the moved row");

            // a workspace too; at the top Alt+Up does nothing
            Header(window, "Beta").Focus(NavigationMethod.Tab);
            window.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
            window.KeyRelease(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
            await Ui.UntilAsync(() => WorkspaceTitles(model)[0] == "Beta");
            window.KeyPress(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
            window.KeyRelease(Key.Up, RawInputModifiers.Alt, PhysicalKey.ArrowUp, null);
            Ui.Settle();
            api.Posts.Should().HaveCount(2);
            window.Close();
        });

    [Theory]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    [InlineData(390, false)]
    [InlineData(390, true)]
    public Task AnArrangedSidebarPassesTheUiChecks(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var order = new JsonObject { ["workspaces"] = new JsonArray("ws_b") };
            var (window, _, _) = await OpenAsync(new Machine(order), width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<ToggleButton>("Menu")!.IsChecked = true;
            Ui.Settle();
            Bar(window).FindControl<Button>("SortByName")!.IsEffectivelyVisible.Should().BeTrue();
            UiChecks.Check(window).Should().BeEmpty();

            // mid-drag: the dimmed row, the drop zone and a tinted workspace pass too
            Grab(window, Project(window, "Apple"));
            window.MouseMove(Center(Header(window, "Beta"), window));
            Ui.Settle();
            UiChecks.Check(window).Should().BeEmpty();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            window.Close();
        });
}
