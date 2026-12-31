using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Setting a task aside and bringing it back in its dialog (TASK-0337): where Defer… and Bring back are offered, the
/// reason asked for, a refusal shown in the dialog, the keyboard, what follows without a reload and the UI checks.
/// </summary>
public sealed class TaskDeferTests
{
    private const string Root = "/api/projects/prj_fixture";
    private const string Claimed =
        "TASK-0001: claude-code has claimed it (status claimed), so it cannot be deferred; "
        + "the claim is kept and nothing changed";
    private const string NotDeferred = "TASK-0005: not deferred any more (status blocked); nothing changed";

    private static readonly (string Id, string Status)[] All =
    [
        ("TASK-0001", "ready"),
        ("TASK-0002", "backlog"),
        ("TASK-0003", "claimed"),
        ("TASK-0004", "blocked"),
        ("TASK-0005", "deferred"),
        ("TASK-0006", "done"),
        ("TASK-0007", "in_progress"),
        ("TASK-0008", "review"),
    ];

    [Fact]
    public Task DeferAndBringBackAreOfferedOnlyWhereTheStatusAllowsThem() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync(Api());
            foreach (var (id, status) in All)
            {
                var dialog = await OpenTaskAsync(model, id);
                var expected = status switch
                {
                    "ready" or "backlog" or "blocked" => "Defer…",
                    "deferred" => "Bring back",
                    _ => null,
                };
                string[] labels = expected is null ? ["Delete…", "Edit…"] : ["Delete…", "Edit…", expected];
                dialog.Actions.Select(a => a.Label).Should().Equal(labels, status);
                await CloseAsync(model);
            }
            window.Close();
        });

    [Fact]
    public Task DeferringAsksForAReasonAndListFilterAndCountsFollow() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Reply = (path, body) =>
            {
                if (path == Root + "/tasks/TASK-0001/defer")
                {
                    Set(api, "TASK-0001", "deferred", (string)JsonNode.Parse(body)!["reason"]!);
                }
                return "{}";
            };
            var (window, _, model) = await OpenAsync(api);
            var plan = Work(model).Plan;
            int Count(string status) => plan.StatusChips.Single(c => c.Key == status).Count;
            (Count("ready"), Count("deferred")).Should().Be((1, 1));

            Start(await OpenTaskAsync(model, "TASK-0001"));
            var form = await DialogAsync<DeferTaskDialog>(model);
            form.Title.Should().Be("Defer TASK-0001?");
            form.Reason = "  ";
            await form.AcceptCommand.ExecuteAsync(null);
            form.Error.Should().Be("A reason is required.");
            api.Posts.Should().BeEmpty();

            form.Reason = " next quarter ";
            await form.AcceptCommand.ExecuteAsync(null);
            api.Posts.Should().ContainSingle();
            (api.Posts[0].Path, api.Posts[0].Body, api.Posts[0].Ui)
                .Should()
                .Be((Root + "/tasks/TASK-0001/defer", """{"reason":"next quarter"}""", "1"));
            api.Posts[0].Origin.Should().NotBeNull();
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "TASK-0001 deferred");
            await Ui.UntilAsync(() => Count("deferred") is 2);
            Count("ready").Should().Be(0);
            Rows(model).Should().NotContain("TASK-0001", "the open statuses leave deferred tasks out");

            plan.StatusChips.Single(c => c.Key == "deferred").On = true;
            Rows(model).Should().Contain(["TASK-0001", "TASK-0005"]);
            var dialog = await OpenTaskAsync(model, "TASK-0001");
            dialog.Callout.Should().Be("Deferred: next quarter");
            dialog.Actions[^1].Label.Should().Be("Bring back");
            window.Close();
        });

    [Theory]
    [InlineData("ready", "TASK-0005 is back and ready")]
    [InlineData("backlog", "TASK-0005 is back, in the backlog until its dependencies are done")]
    public Task BringingBackSaysWhereTheTaskWentAndTheListFollows(string status, string said) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Reply = (_, _) =>
            {
                Set(api, "TASK-0005", status);
                return $$$"""{"task":{"id":"TASK-0005","status":"{{{status}}}"}}""";
            };
            var (window, _, model) = await OpenAsync(api);
            var chips = Work(model).Plan.StatusChips;
            chips.Single(c => c.Key == "deferred").On = true;
            var dialog = await OpenTaskAsync(model, "TASK-0005");

            await InvokeAsync(dialog);

            (api.Posts[^1].Path, api.Posts[^1].Body).Should().Be((Root + "/tasks/TASK-0005/resume", "{}"));
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            model.Services.Toasts.Items.Should().Contain(t => t.Text == said);
            await Ui.UntilAsync(() => chips.Single(c => c.Key == "deferred").Count is 0);
            chips.Single(c => c.Key == status).Count.Should().Be(2);
            window.Close();
        });

    [Fact]
    public Task ATaskClaimedMeanwhileIsRefusedInTheDialog() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Refusals[Root + "/tasks/TASK-0001/defer"] = Claimed;
            var (window, _, model) = await OpenAsync(api);
            Start(await OpenTaskAsync(model, "TASK-0001"));
            var form = await DialogAsync<DeferTaskDialog>(model);
            form.Reason = "later";

            await form.AcceptCommand.ExecuteAsync(null);
            Ui.Settle();

            model.Services.Dialogs.Current.Should().BeSameAs(form, "it stays open with the server's words");
            form.Error.Should().Be("400: " + Claimed);
            form.Reason.Should().Be("later");
            model.Services.Toasts.Items.Should().BeEmpty();
            window.Close();
        });

    [Fact]
    public Task BringingBackATaskThatChangedMeanwhileSaysSoAndOffersWhatItsStatusAllows() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Refusals[Root + "/tasks/TASK-0005/resume"] = NotDeferred;
            var (window, _, model) = await OpenAsync(api);
            var dialog = await OpenTaskAsync(model, "TASK-0005");
            Set(api, "TASK-0005", "blocked", "waits for a key");

            await InvokeAsync(dialog);

            model.Services.Dialogs.Current.Should().BeSameAs(dialog);
            dialog.Error.Should().Be("400: " + NotDeferred);
            dialog.StatusWord.Should().Be("blocked");
            dialog.Callout.Should().Be("Blocked: waits for a key");
            dialog.Actions.Select(a => a.Label).Should().Equal("Delete…", "Edit…", "Defer…");
            window.Close();
        });

    [Fact]
    public Task ARefusalUnderALongTaskIsScrolledIntoSight() =>
        Ui.RunAsync(async () =>
        {
            var (window, _) = await ShowAsync("not back", 800, 300);
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var scroll = layer.FindControl<ScrollViewer>("DialogScroll")!;
            var error = layer.FindControl<Border>("Error")!;
            scroll.Extent.Height.Should().BeGreaterThan(scroll.Viewport.Height);

            await Ui.UntilAsync(() =>
                error.Bounds.Height > 0
                && error.TranslatePoint(new Point(0, error.Bounds.Height), scroll)!.Value.Y <= scroll.Bounds.Height + 1
            );
            scroll.Offset.Y.Should().BePositive();
            window.Close();
        });

    [Fact]
    public Task ATaskIsDeferredAndBroughtBackByKeyboard() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Reply = (path, _) =>
            {
                var deferring = path.EndsWith("/defer", StringComparison.Ordinal);
                Set(api, "TASK-0001", deferring ? "deferred" : "ready", deferring ? "later" : null);
                return """{"task":{"id":"TASK-0001","status":"ready"}}""";
            };
            var (window, _, model) = await OpenAsync(api);
            await OpenTaskAsync(model, "TASK-0001");

            PressAction(window, "Defer…");
            var form = await DialogAsync<DeferTaskDialog>(model);
            await Ui.UntilAsync(() => Focused(window) is TextBox { Name: "ReasonField" });
            window.KeyTextInput("later");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            api.Posts[^1].Body.Should().Be("""{"reason":"later"}""");
            form.Reason.Should().Be("later");

            await OpenTaskAsync(model, "TASK-0001");
            PressAction(window, "Bring back");
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            api.Posts[^1].Path.Should().Be(Root + "/tasks/TASK-0001/resume");

            // Esc leaves the reason without sending
            await OpenTaskAsync(model, "TASK-0001");
            PressAction(window, "Defer…");
            await DialogAsync<DeferTaskDialog>(model);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            api.Posts.Should().HaveCount(2);
            window.Close();
        });

    [Fact]
    public Task TheBoardFollowsADeferWithoutAReload() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Reply = (_, _) =>
            {
                var board = JsonNode.Parse(Fixtures.Board())!;
                board["columns"]!.AsArray().Single(c => (string?)c!["status"] == "ready")!["tasks"] = new JsonArray();
                api.Answers[Root + "/board"] = board.ToJsonString();
                return "{}";
            };
            var (window, _, model) = await Ui.OpenMainAsync(1600, 900, api: api, address: "#/p/prj_fixture/board");
            var board = model.Board!;
            _ = board.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            Start(dialog);
            var form = await DialogAsync<DeferTaskDialog>(model);
            form.Reason = "later";

            await form.AcceptCommand.ExecuteAsync(null);

            var ready = board.Columns.Single(c => c.Status == "ready");
            await Ui.UntilAsync(() => ready.Count is 0);
            ready.Tasks.Should().BeEmpty();
            api.Posts.Should().ContainSingle();
            window.Close();
        });

    [Theory]
    [InlineData("offered")]
    [InlineData("reason")]
    [InlineData("refused")]
    [InlineData("deferred")]
    [InlineData("not back")]
    public Task EveryWidthAndThemePassesTheUiChecks(string state) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(async (width, height) => (await ShowAsync(state, width, height)).Window)
        );

    private static async Task<(Window Window, MainViewModel Model)> ShowAsync(string state, int width, int height)
    {
#pragma warning disable CA2000 // the window disposes the client that owns it
        var api = Api();
#pragma warning restore CA2000
        api.Refusals[Root + "/tasks/TASK-0001/defer"] = Claimed;
        api.Refusals[Root + "/tasks/TASK-0005/resume"] = NotDeferred;
        var (window, _, model) = await OpenAsync(api, width, height);
        var id = state is "deferred" or "not back" ? "TASK-0005" : "TASK-0001";
        var dialog = await OpenTaskAsync(model, id);
        if (state is "not back")
        {
            await InvokeAsync(dialog);
        }
        else if (state is "reason" or "refused")
        {
            Start(dialog);
            var form = await DialogAsync<DeferTaskDialog>(model);
            if (state is "refused")
            {
                form.Reason = "Waits for the next quarter's budget";
                await form.AcceptCommand.ExecuteAsync(null);
            }
        }
        Ui.Settle();
        return (window, model);
    }

    private static FixtureApi Api()
    {
        var api = new FixtureApi();
        var tasks = new JsonArray();
        foreach (var (id, status) in All)
        {
            tasks.Add(
                new JsonObject
                {
                    ["id"] = id,
                    ["title"] = $"The {status.Replace('_', ' ')} one",
                    ["status"] = status,
                    ["priority"] = "medium",
                    ["type"] = "feature",
                    ["blueprint"] = "BP-009",
                    ["goal"] = "Try it out",
                    ["blocked_reason"] = status is "blocked" or "deferred" ? "not yet" : null,
                }
            );
        }
        api.Answers[Root + "/tasks"] = new JsonObject { ["tasks"] = tasks }.ToJsonString();
        return api;
    }

    /// <summary>Changes a task in what the server answers from now on.</summary>
    private static void Set(FixtureApi api, string id, string status, string? reason = null)
    {
        var answer = JsonNode.Parse(api.Answers[Root + "/tasks"])!;
        var task = answer["tasks"]!.AsArray().Single(t => (string?)t!["id"] == id)!;
        task["status"] = status;
        task["blocked_reason"] = reason;
        api.Answers[Root + "/tasks"] = answer.ToJsonString();
    }

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var opened = await Ui.OpenMainAsync(width, height, api: api, address: "#/p/prj_fixture/work/tasks");
        await Ui.UntilAsync(() =>
            opened.Model.Page is ProjectPage { Body: WorkViewModel { Plan.HasContent: true, Inbox.HasContent: true } }
        );
        Ui.Settle();
        return opened;
    }

    private static WorkViewModel Work(MainViewModel model) => (WorkViewModel)((ProjectPage)model.Page!).Body!;

    private static IEnumerable<string> Rows(MainViewModel model) =>
        Work(model).Plan.Groups.SelectMany(g => g.Rows).Select(r => r.Id);

    private static async Task<T> DialogAsync<T>(MainViewModel model)
        where T : Services.DialogViewModel
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is T);
        Ui.Settle();
        return (T)model.Services.Dialogs.Current!;
    }

    private static async Task<TaskDialog> OpenTaskAsync(MainViewModel model, string id)
    {
        _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync(id);
        var dialog = await DialogAsync<TaskDialog>(model);
        await dialog.Loaded;
        Ui.Settle();
        return dialog;
    }

    private static async Task CloseAsync(MainViewModel model)
    {
        model.Services.Dialogs.Current!.Cancel();
        await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
    }

    /// <summary>The footer's last button, Defer… or Bring back.</summary>
    private static Task InvokeAsync(TaskDialog dialog) =>
        ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)dialog.Actions[^1].Command).ExecuteAsync(null);

    private static void Start(TaskDialog dialog) => _ = InvokeAsync(dialog);

    private static IInputElement? Focused(Window window) => window.FocusManager?.GetFocusedElement();

    /// <summary>Tabs to the footer's button named <paramref name="name"/> and presses Enter on it.</summary>
    private static void PressAction(Window window, string name)
    {
        for (var i = 0; i < 40; i++)
        {
            if (Focused(window) is Button button && Avalonia.Automation.AutomationProperties.GetName(button) == name)
            {
                window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
                Ui.Settle();
                return;
            }
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Shift);
            Ui.Settle();
        }
        throw new InvalidOperationException($"Tab does not reach {name}");
    }
}
