using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Syncing a project that is not synced (TASK-0290): the project page's notice with the reason and Sync now, its
/// progress and its end, the sidebar row's Sync and its state mark, one sync per project at a time, and the UI checks
/// at every size and theme.
/// </summary>
public sealed class ProjectSyncTests
{
    private const string Fix = "/api/projects/prj_fixture/fix";
    private const string Overview = "#/p/prj_fixture/overview";

    private const string Never =
        "this worktree has never been synced; provider indexes may not reflect it (run 'harness sync')";

    private const string Moved =
        "HEAD moved since the last sync (0123456789ab -> ba9876543210); indexed results may be out of date (run 'harness sync')";

    private const string Ok = """{"ok":true,"message":"harness sync done","output":""}""";

    private const string Failed =
        """{"ok":false,"message":"harness sync failed (exit 1)","output":"syncing...\nerror: database is locked"}""";

    /// <summary>The fixture's projects with the fixture project's index stale for <paramref name="stale"/>.</summary>
    private static string Projects(string? stale)
    {
        var projects = JsonNode.Parse(Fixtures.Projects)!;
        if (stale is not null)
        {
            projects["projects"]![0]!["live"]!["stale"] = stale;
        }
        return projects.ToJsonString();
    }

    private static T Named<T>(Window window, string name)
        where T : Control =>
        window
            .GetVisualDescendants()
            .OfType<ProjectPageView>()
            .Single()
            .GetVisualDescendants()
            .OfType<T>()
            .Single(c => c.Name == name);

    /// <summary>The fixture project's row in the sidebar (a member of the main workspace).</summary>
    private static AppLink Row(Window window) =>
        window
            .GetVisualDescendants()
            .OfType<Sidebar>()
            .Single()
            .GetVisualDescendants()
            .OfType<AppLink>()
            .Single(l => l.DataContext is NavProject { Id: "prj_fixture" });

    private static Icon StateMark(AppLink row) =>
        row.GetVisualDescendants().OfType<Icon>().Single(i => i.Classes.Contains("state"));

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        int width,
        int height,
        FixtureApi api,
        string address = Overview
    )
    {
        var opened = await Ui.OpenMainAsync(width, height, api: api, address: address);
        await Ui.UntilAsync(() =>
            opened.Model.Page
                is ProjectPage { Body: OverviewViewModel { Summary.HasContent: true, Activity.HasContent: true } }
                    or ProjectPage { Body: HealthViewModel { HasContent: true } }
        );
        Ui.Settle();
        return opened;
    }

    [Fact]
    public Task ASyncedProjectShowsNoNotice() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync(1280, 800, new FixtureApi());
            Named<Border>(window, "SyncNotice").IsVisible.Should().BeFalse();
            ((ProjectPage)model.Page!).Sync.Needed.Should().BeFalse();
            ToolTip.GetTip(StateMark(Row(window))).Should().Be("ok");
            window.Close();
        });

    [Fact]
    public Task ANotSyncedProjectShowsWhyAndSyncNowSyncsItOnceThenTheNoticeGoes() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi { Reply = (path, _) => path == Fix ? Ok : null };
            api.Answers["/api/projects"] = Projects(Never);
            var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Fix] = synced.Task;
            var (window, _, model) = await OpenAsync(1280, 800, api);
            var page = (ProjectPage)model.Page!;
            var notice = Named<Border>(window, "SyncNotice");
            notice.IsEffectivelyVisible.Should().BeTrue("the project has never been synced");
            Named<TextBlock>(window, "SyncHeading").Text.Should().Be("This project is not synced");
            Named<SelectableTextBlock>(window, "SyncReason").Text.Should().Be(Never);
            var button = Named<Button>(window, "SyncNow");
            button.Content.Should().Be("Sync now");
            AutomationProperties.GetName(button).Should().Be("Sync now");
            var refreshed = model.Services.Live.Refreshed;

            button.Command!.Execute(null);
            Ui.Settle();
            // while it runs: progress on the page and on the sidebar's mark
            page.Sync.Running.Should().BeTrue();
            button.Content.Should().Be("Syncing…");
            Named<TextBlock>(window, "SyncHeading").Text.Should().Be("Syncing this project…");
            ToolTip.GetTip(StateMark(Row(window))).Should().Be("syncing…");
            // again from the page and from the sidebar while it runs: joined, not a second sync
            button.Command.Execute(null);
            model.SyncProjectCommand.Execute("prj_fixture");
            model.Services.Toasts.Items.Select(t => t.Text).Should().Contain("Fixture project is already syncing");

            api.Answers["/api/projects"] = Fixtures.Projects;
            synced.SetResult();
            await Ui.UntilAsync(() => !page.Sync.Running);
            await Ui.UntilAsync(() => !notice.IsVisible);
            api.Posts.Where(p => p.Path == Fix).Select(p => p.Body).Should().Equal("""{"sync":true}""");
            model.Services.Syncs.Started.Should().Be(1);
            model
                .Services.Toasts.Items.Select(t => t.Text)
                .Should()
                .Contain(["Syncing Fixture project…", "Synced Fixture project"]);
            model
                .Services.Live.Refreshed.Should()
                .BeGreaterThan(refreshed, "the project's sections reload after the sync");
            page.Sync.Needed.Should().BeFalse();
            window.Close();
        });

    [Fact]
    public Task AFailedSyncShowsItsErrorAndWhatToDo() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi { Reply = (path, _) => path == Fix ? Failed : null };
            api.Answers["/api/projects"] = Projects(Moved);
            var (window, _, model) = await OpenAsync(1280, 800, api);
            var page = (ProjectPage)model.Page!;

            await page.SyncNowCommand.ExecuteAsync(null);
            Ui.Settle();

            var notice = Named<Border>(window, "SyncNotice");
            notice.IsEffectivelyVisible.Should().BeTrue();
            notice.Classes.Should().Contain("bad");
            Named<TextBlock>(window, "SyncHeading").Text.Should().Be("The sync failed");
            Named<SelectableTextBlock>(window, "SyncReason").Text.Should().Be(Moved, "it is still not synced");
            Named<SelectableTextBlock>(window, "SyncError").Text.Should().Be("harness sync failed (exit 1)");
            Named<TextBlock>(window, "SyncFix").IsEffectivelyVisible.Should().BeTrue();
            Named<Button>(window, "SyncNow").Content.Should().Be("Sync now", "it can be tried again");
            var toast = model.Services.Toasts.Items.Single(t => t.Bad);
            toast.Text.Should().Be("harness sync failed (exit 1)");
            toast.Detail.Should().Contain("database is locked");

            // a refused request is a note too, never an unhandled failure
            api.Failures[Fix] = System.Net.HttpStatusCode.InternalServerError;
            await page.SyncNowCommand.ExecuteAsync(null);
            page.Sync.Error.Should().StartWith("harness sync failed: ");
            window.Close();
        });

    [Fact]
    public Task TheSidebarRowsSyncSyncsThatProjectFromAnotherProjectsPage() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi { Reply = (path, _) => path == Fix ? Ok : null };
            api.Answers["/api/projects"] = Projects(Moved);
            var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Fix] = synced.Task;
            var (window, _, model) = await OpenAsync(1280, 800, api, "#/p/prj_other/health");
            ((ProjectPage)model.Page!).Id.Should().Be("prj_other");

            // marked: its state mark says why it is not synced
            var row = Row(window);
            var mark = StateMark(row);
            mark.Classes.Should().Contain("g-stale");
            ToolTip.GetTip(mark).Should().Be("not synced: " + Moved);
            AutomationProperties.GetName(mark).Should().Be("not synced: " + Moved);

            var items = row.ContextMenu!.Items.OfType<MenuItem>().ToArray();
            items.Select(i => (string?)i.Header).Should().Equal("Open in new tab", "Copy link", "Copy text", "Sync");
            var sync = items[^1];
            AutomationProperties.GetName(sync).Should().Be("Sync");
            sync.IsEnabled.Should().BeTrue();
            sync.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Ui.Settle();

            model.Services.Syncs.For("prj_fixture").Running.Should().BeTrue();
            Row(window).Should().BeSameAs(row, "the row is kept: only its mark follows the sync");
            ToolTip.GetTip(mark).Should().Be("syncing…");
            model.Services.Toasts.Items.Select(t => t.Text).Should().Contain("Syncing Fixture project…");
            synced.SetResult();
            await Ui.UntilAsync(() => !model.Services.Syncs.For("prj_fixture").Running);
            api.Posts.Select(p => p.Path).Should().Equal(Fix);
            ((ProjectPage)model.Page).Id.Should().Be("prj_other", "the page shown stays");
            model.Services.Toasts.Items.Select(t => t.Text).Should().Contain("Synced Fixture project");

            // a synced project offers Sync too (a manual re-sync)
            api.Answers["/api/projects"] = Fixtures.Projects;
            model.Services.Live.RefreshAll();
            // the synced row is a new record (its state changed): wait until it is the only one left
            await Ui.UntilAsync(() =>
                window
                    .GetVisualDescendants()
                    .OfType<AppLink>()
                    .Where(l => l.DataContext is NavProject { Id: "prj_fixture" })
                    .ToArray()
                    is [var synced]
                && ToolTip.GetTip(StateMark(synced)) is "ok"
            );
            Row(window).ContextMenu!.Items.OfType<MenuItem>().Select(i => (string?)i.Header).Should().Contain("Sync");
            window.Close();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TheSyncNoticeAndTheSidebarsMarkPassTheUiChecks(bool failed) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi { Reply = (path, _) => path == Fix ? Failed : null };
                    api.Answers["/api/projects"] = Projects(Moved);
                    var (window, _, model) = await OpenAsync(width, height, api);
                    if (failed)
                    {
                        await ((ProjectPage)model.Page!).SyncNowCommand.ExecuteAsync(null);
                        Ui.Settle();
                    }
                    Named<Border>(window, "SyncNotice").IsVisible.Should().BeTrue();
                    return window;
                }
            )
        );
}
