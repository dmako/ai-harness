using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The page frame (TASK-0146): the sidebar's workspaces and projects with their states and badges, Home, the project
/// and workspace headers and tabs, following links, Back, unknown pages, and the UI checks on each page.
/// </summary>
public sealed class ShellTests
{
    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task HeaderSpansTheWindowAndBreadcrumbsFollowNavigation(int width) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(width, 800, address: "#/p/prj_fixture/architecture");
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            var header = main.FindControl<Border>("Header")!;
            var frame = main.FindControl<Grid>("Frame")!;
            header.Bounds.Width.Should().BeApproximately(frame.Bounds.Width, 1);
            model.Breadcrumbs.Select(c => c.Label).Should().Equal("Home", "Fixture project", "Architecture");
            model.Breadcrumbs[1].Href.Should().Be("#/p/prj_fixture/overview");
            model.Navigate("#/w/main/members");
            await Ui.UntilAsync(() => model.Route.Page is "workspace");
            model.Breadcrumbs.Select(c => c.Label).Should().Equal("Home", "Main workspace", "Members");
            var breadcrumbs = main.FindControl<ItemsControl>("Breadcrumbs")!;
            var home = breadcrumbs.GetVisualDescendants().OfType<AppLink>().First(link => link.Href == "#/");
            main.FindControl<Image>("BrandIcon")!.Source.Should().NotBeNull();
            AutomationProperties.GetName(home).Should().Be("Home");
            home.GetVisualDescendants().OfType<Icon>().Should().Contain(icon => icon.Kind == "home" && icon.IsVisible);
            breadcrumbs
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Count(text => text.Text == "›" && text.IsVisible)
                .Should()
                .Be(2);
            home.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            model.Route.Page.Should().Be("home");
            window.Close();
        });

    [Fact]
    public Task AStackAnswerFillsOnlyItsBadgeAndKeepsHomesCards() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[$"/api/projects/{Fixtures.ProjectId}/stack"] = answer.Task;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/");
            var home = (HomePage)model.Page!;
            await Ui.UntilAsync(() => home.WorkspaceCards.Count > 0 && home.Outside.Count > 0);
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<HomeView>().Single();
            var cards = view.FindControl<ItemsControl>("WorkspaceCards")!;
            var card = home.WorkspaceCards[0];
            var member = card.Members[0];
            var control = cards.ContainerFromIndex(0)!;
            var outside = view.FindControl<ItemsControl>("OutsideCards")!.ContainerFromIndex(0)!;
            member.HasLanguage.Should().BeFalse("its stack has not answered yet");

            answer.SetResult();
            await Ui.UntilAsync(() => member.HasLanguage);
            Ui.Settle();

            member.Language.Should().Be("C# · .NET 10");
            home.WorkspaceCards[0].Should().BeSameAs(card, "the workspace card's record was kept");
            cards.ContainerFromIndex(0).Should().BeSameAs(control, "and so were its controls: only the badge changed");
            control
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Should()
                .Contain(t => t.Text == "C# · .NET 10" && t.IsEffectivelyVisible);
            view.FindControl<ItemsControl>("OutsideCards")!.ContainerFromIndex(0).Should().BeSameAs(outside);
            home.Outside[0].HasLanguage.Should().BeFalse("another project's answer does not reach its card");
            window.Close();
        });

    [Fact]
    public Task ProjectHeaderShowsIdentityHealthAndStack() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/p/prj_fixture/architecture");
            await Ui.UntilAsync(() => model.Page is ProjectPage { Stack: not null });
            var page = (ProjectPage)model.Page!;
            var view = window.GetVisualDescendants().OfType<ProjectPageView>().Single();
            view.GetVisualDescendants()
                .OfType<Border>()
                .Should()
                .Contain(mark => mark.Classes.Contains("project-mark"));
            view.GetVisualDescendants().OfType<AppLink>().Should().Contain(link => link.Href == page.HealthHref);
            page.Project.Mark.Should().Be("FP");
            page.Project.Live.HealthWords.Should().Be("1 warning");
            page.Stack!.Language.Should().Be("C#");
            window.Close();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task ProjectBadgesUseTheSameColorsInTheHeaderAndSidebar(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(width, 800, address: "#/p/prj_fixture/architecture");
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            await Ui.UntilAsync(() => model.Page is ProjectPage { Stack: not null });
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<ToggleButton>("Menu")!.IsChecked = true;
            Ui.Settle();
            var header = window
                .GetVisualDescendants()
                .OfType<ProjectPageView>()
                .Single()
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.Classes.Contains("project-mark"));
            var projectView = window.GetVisualDescendants().OfType<ProjectPageView>().Single();
            projectView
                .FindControl<Border>("LanguageMark")!
                .Bounds.Center.Y.Should()
                .BeApproximately(projectView.FindControl<TextBlock>("LanguageBadge")!.Bounds.Center.Y, 1);
            var color = "pc" + ((ProjectPage)model.Page!).Project.MarkColor;
            var sidebar = main.FindControl<Border>("Sidebar")!
                .GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("project-mark") && b.Classes.Contains(color));
            header.Classes.Should().Contain(color);
            foreach (var mark in new[] { header, sidebar })
            {
                mark.Bounds.Width.Should().BeApproximately(mark.Bounds.Height, 0.1);
            }
            ((ISolidColorBrush)header.Background!).Color.Should().Be(((ISolidColorBrush)sidebar.Background!).Color);
            ((ISolidColorBrush)header.BorderBrush!).Color.Should().Be(((ISolidColorBrush)sidebar.BorderBrush!).Color);
            var headerText = (TextBlock)header.Child!;
            var sidebarText = (TextBlock)sidebar.Child!;
            ((ISolidColorBrush)headerText.Foreground!)
                .Color.Should()
                .Be(((ISolidColorBrush)sidebarText.Foreground!).Color);
            window.Close();
        });

    [Theory]
    [InlineData("ok", 0, 0, null, "healthy", "ok")]
    [InlineData("ok", 1, 0, null, "1 check failing", "bad")]
    [InlineData("ok", 0, 2, null, "2 warnings", "warn")]
    [InlineData("ok", 0, 0, "stale", "index stale", "warn")]
    [InlineData("missing", 0, 0, null, "missing", "bad")]
    public void ProjectHealthUsesCurrentState(
        string state,
        int failed,
        int warned,
        string? stale,
        string words,
        string kind
    )
    {
        var live = new ProjectLive
        {
            State = state,
            ChecksFailed = failed,
            ChecksWarned = warned,
            Stale = stale,
            PendingProposals = 0,
            PendingArchProposals = 0,
            PendingTaskProposals = 0,
            PendingBlueprintProposals = 0,
            RemovedFromProject = 0,
        };
        live.HealthWords.Should().Be(words);
        live.HealthKind.Should().Be(kind);
    }

    [Fact]
    public Task HeaderThemeChoicesPersistAndApply() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/", preferences: preferences);
            var view = window.GetVisualDescendants().OfType<MainView>().Single();
            var button = view.FindControl<Button>("ThemeButton")!;
            var flyout = button.Flyout.Should().BeOfType<MenuFlyout>().Subject;
            var icon = button.Content.Should().BeOfType<Icon>().Subject;
            icon.Kind.Should().Be("theme");
            icon.Bounds.Center.X.Should().BeApproximately(button.Bounds.Width / 2, 1);
            Avalonia.Automation.AutomationProperties.GetName(button).Should().Be("Theme");
            flyout.ShowAt(button);
            Ui.Settle();
            flyout.Items.OfType<MenuItem>().Select(item => item.Header).Should().Equal("System", "Light", "Dark");
            foreach (
                var (name, variant) in new[]
                {
                    ("dark", ThemeVariant.Dark),
                    ("light", ThemeVariant.Light),
                    ("system", ThemeVariant.Default),
                }
            )
            {
                var item = flyout.Items.OfType<MenuItem>().Single(choice => (string)choice.CommandParameter! == name);
                item.Command.Should().NotBeNull();
                item.Command.Execute(item.CommandParameter);
                preferences.Get("theme").Should().Be(name);
                Avalonia.Application.Current!.RequestedThemeVariant.Should().Be(variant);
            }
            model.Navigate("#/machine");
            await Ui.UntilAsync(() => model.Page is MachinePage);
            model.SelectThemeCommand.Execute("dark");
            ((MachinePage)model.Page!).Theme.Value.Should().Be("dark", "the Machine picker stays in sync");
            window.Close();
            var (reopened, _, _) = await Ui.OpenMainAsync(1280, 800, address: "#/", preferences: preferences);
            Avalonia.Application.Current!.RequestedThemeVariant.Should().Be(ThemeVariant.Dark);
            reopened.Close();
            Avalonia.Application.Current.RequestedThemeVariant = ThemeVariant.Default;
        });

    [Fact]
    public Task LiveIndicatorShowsOfflineAndConnectedStates() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Failures["/api/events"] = System.Net.HttpStatusCode.ServiceUnavailable;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, fastLive: true, address: "#/");
            var view = window.GetVisualDescendants().OfType<MainView>().Single();
            var indicator = view.FindControl<TextBlock>("LiveState")!;
            await Ui.UntilAsync(() => model.Services.Live.State is "offline");
            indicator.Classes.Should().Contain("offline");
            indicator.Classes.Should().NotContain("connected");
            indicator.TryFindResource("Critical", indicator.ActualThemeVariant, out var offline).Should().BeTrue();
            indicator.Foreground.Should().Be(offline);
            api.Failures.Remove("/api/events");
            await Ui.UntilAsync(() => model.Services.Live.State is "live");
            indicator.Classes.Should().Contain("connected");
            indicator.Classes.Should().NotContain("offline");
            indicator.TryFindResource("GoodInk", indicator.ActualThemeVariant, out var connected).Should().BeTrue();
            indicator.Foreground.Should().Be(connected);
            window.Close();
        });

    [Fact]
    public Task FindHighlightsAndStepsThroughTheCurrentView() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/");
            var view = window.GetVisualDescendants().OfType<MainView>().Single();
            view.GetVisualDescendants().OfType<AppLink>().First(link => link.IsEffectivelyVisible).Focus();
            window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, "f");
            var bar = view.FindControl<Border>("FindBar")!;
            bar.IsVisible.Should().BeTrue();
            var input = view.FindControl<TextBox>("FindInput")!;
            input.Text = "fixture";
            Ui.Settle();
            var hits = view.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.Classes.Contains("find-hit"))
                .ToArray();
            hits.Should().NotBeEmpty();
            var first = hits.Single(t => t.Classes.Contains("find-current"));
            var next = view.FindControl<Button>("FindNext")!;
            next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (hits.Length > 1)
            {
                first.Classes.Should().NotContain("find-current");
            }
            input.Text = "e";
            Ui.Settle();
            var count = view.FindControl<TextBlock>("FindCount")!.Text!;
            var blocks = view.GetVisualDescendants().OfType<TextBlock>().Count(t => t.Classes.Contains("find-hit"));
            int.Parse(
                    count.Split(" of ", StringSplitOptions.None)[1],
                    System.Globalization.CultureInfo.InvariantCulture
                )
                .Should()
                .BeGreaterThan(blocks, "each occurrence in a text block is a separate match");
            view.FindControl<TextBlock>("FindPreview")!.Inlines.Should().HaveCount(3);
            model.Navigate("#/p/prj_fixture/overview");
            await Ui.UntilAsync(() => model.Page is ProjectPage { View: "overview" });
            input.Text.Should().BeEmpty("a new view must not keep matches from the previous one");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            bar.IsVisible.Should().BeFalse();
            view.GetVisualDescendants().OfType<TextBlock>().Should().OnlyContain(t => !t.Classes.Contains("find-hit"));
        });

    [Fact]
    public Task FindPassesTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, _) = await Ui.OpenMainAsync(width, height, address: "#/");
                    var view = window.GetVisualDescendants().OfType<MainView>().Single();
                    MainView.RequestFind();
                    view.FindControl<TextBox>("FindInput")!.Text = "project";
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Fact]
    public Task TheSidebarListsWorkspacesAndProjectsWithWhatWaits() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/");

            var workspace = model.Workspaces.Should().ContainSingle().Subject;
            workspace.Title.Should().Be("Main workspace");
            workspace.Waiting.Should().Be(3, "the fixture project waits with 1 knowledge and 2 task proposals");
            workspace
                .Members.Should()
                .ContainSingle(p => p.Name == "Fixture project" && p.StateKind == "ok" && p.Waiting == 3);
            var other = model.Outside.Should().ContainSingle().Subject;
            other.Name.Should().Be("other", "a project without a title is called by its folder");
            other.StateKind.Should().Be("bad");
            other.Waiting.Should().Be(2, "a failing check, and its state cannot be read");
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task LongSidebarNamesAreTruncatedAndHaveTooltips(int width) =>
        Ui.RunAsync(async () =>
        {
            const string Workspace = "A very long workspace name that should never stretch the navigation sidebar";
            const string Member = "A very long project name inside the workspace that must be truncated";
            const string Outside = "A very long project name outside the workspace that must be truncated";
            var api = new FixtureApi();
            api.Answers["/api/projects"] = $$$"""
                {"projects":[
                  {"id":"prj_fixture","title":"{{{Member}}}","root":"/fixture","live":{"state":"ok","pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,"pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0},"workspaces":["main"]},
                  {"id":"prj_other","title":"{{{Outside}}}","root":"/other","live":{"state":"ok","pending_proposals":0,"pending_arch_proposals":0,"pending_task_proposals":0,"pending_blueprint_proposals":0,"removed_from_project":0,"checks_failed":0,"checks_warned":0}}]}
                """;
            api.Answers["/api/workspaces"] = $$$"""
                {"workspaces":[{"id":"ws_fixture","name":"main","title":"{{{Workspace}}}","members":[{"project_id":"prj_fixture"}]}]}
                """;
            var (window, _, _) = await Ui.OpenMainAsync(width, 800, api: api, address: "#/");
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<ToggleButton>("Menu")!.IsChecked = true;
            Ui.Settle();
            var sidebar = main.FindControl<Border>("Sidebar")!;
            sidebar.Bounds.Width.Should().BeApproximately(264, 1);
            foreach (var name in new[] { Workspace, Member, Outside })
            {
                var text = sidebar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == name);
                text.TextTrimming.Should().Be(TextTrimming.CharacterEllipsis);
                ToolTip.GetTip(text).Should().Be(name);
                text.Bounds.Width.Should().BeLessThan(220);
            }
            window.Close();
        });

    [Fact]
    public Task HomeShowsTheTilesTheWorkspacesAndTheProjectsOutside() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/");

            var home = model.Page.Should().BeOfType<HomePage>().Subject;
            home.Tiles.Select(t => (t.Label, t.Value))
                .Should()
                .Equal(
                    ("Projects", "2"),
                    ("Waiting for you", "5"),
                    ("Proposals to review", "3"),
                    ("Failing checks", "1")
                );
            home.Tiles[0].Note.Should().Be("1 unreadable");
            home.WorkspaceCards.Should().ContainSingle(w => w.Title == "Main workspace");
            home.Outside.Should().ContainSingle(p => p.Name == "other");
            home.OutsideTitle.Should().Be("Projects outside workspaces");
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task HomeShowsVisitProjectDetailsAndActivity(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            preferences.Set(
                "seen.home",
                DateTimeOffset.UtcNow.AddHours(-3).ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            );
            var now = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            var api = new FixtureApi();
            var projects = System.Text.Json.Nodes.JsonNode.Parse(Fixtures.Projects)!;
            projects["projects"]![0]!["title"] =
                "A very long project name that must stay within its Home card and be ellipsized";
            projects["projects"]![0]!["last_mcp"] = now;
            projects["projects"]![0]!["live"]!["context_answers_30d"] = 10;
            projects["projects"]![0]!["live"]!["context_hit_rate_30d"] = 0.6;
            api.Answers["/api/projects"] = projects.ToJsonString();
            api.Answers["/api/activity"] = $$$"""
                {"days":7,"items":[
                  {"at":"{{{now}}}","kind":"task","title":"TASK-1 done: Finished","ref":"TASK-1","project_id":"prj_fixture","project":"Fixture project"},
                  {"at":"{{{now}}}","kind":"task","title":"TASK-2 updated: Changed","ref":"TASK-2","project_id":"prj_fixture","project":"Fixture project"},
                  {"at":"{{{now}}}","kind":"session","title":"Codex used harness: 2 call(s) over 1 min, 1 failed","project_id":"prj_other","project":"Other"}]}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(
                width,
                800,
                api: api,
                address: "#/",
                preferences: preferences
            );
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var home = (HomePage)model.Page!;
            await Ui.UntilAsync(() =>
                home.Activity is { HasContent: true } && home.WorkspaceCards[0].Members[0].HasLanguage
            );
            home.Activity!.Since.Should().Contain("1 task done").And.Contain("1 other task change");
            home.Activity.Rows.Should().Contain(row => row.Meta.Contains("Fixture project", StringComparison.Ordinal));
            home.Activity.Bars.Sum(bar => bar.Calls).Should().Be(2);
            home.WorkspaceCards[0].Members[0].Language.Should().Be("C# · .NET 10");
            home.WorkspaceCards[0].Members[0].ContextLine.Should().Be("60% context hits");
            home.WorkspaceCards[0].Members[0].AgentLine.Should().StartWith("Agents ");
            var homeView = window.GetVisualDescendants().OfType<HomeView>().Single();
            Ui.Settle();
            var banner = homeView.FindControl<Border>("VisitBanner")!;
            banner.IsVisible.Should().BeTrue();
            banner.Background.Should().BeOfType<LinearGradientBrush>();
            homeView.FindControl<TextBlock>("SinceVisit")!.Text.Should().Be(home.Activity.Since);
            homeView.TryFindResource("Accent", homeView.ActualThemeVariant, out var accent).Should().BeTrue();
            var mark = banner.GetVisualDescendants().OfType<Icon>().Single();
            mark.Kind.Should().Be("feature");
            mark.Foreground.Should().Be(accent);
            var menu = window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "Menu");
            if (width < 760)
            {
                menu.IsChecked = true;
                Ui.Settle();
            }
            var sidebar = window.GetVisualDescendants().OfType<Sidebar>().Single();
            sidebar
                .GetVisualDescendants()
                .OfType<Icon>()
                .Where(i => i.Kind is "home" or "workspace")
                .Should()
                .HaveCountGreaterThanOrEqualTo(2)
                .And.OnlyContain(i => Equals(i.Foreground, accent));
            if (width < 760)
            {
                menu.IsChecked = false;
                Ui.Settle();
            }
            var chart = homeView.FindControl<Border>("ActivityChart")!;
            var legend = homeView.FindControl<WrapPanel>("ActivityLegend")!;
            legend
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Contain(["agents' calls", "failed", "a task or knowledge change"]);
            var bars = homeView.FindControl<DayBars>("HomeDayBars")!;
            var days = homeView.FindControl<ItemsControl>("ActivityDays")!;
            days.GetVisualDescendants()
                .OfType<Dots>()
                .Select(d => d.Count)
                .Should()
                .Equal(home.Activity.Week.Select(d => d.Changes));
            days.GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Equal(home.Activity.Week.Select(d => d.Label));
            bars.Bounds.Width.Should().BeApproximately(days.Bounds.Width, 0.1);
            chart.Bounds.Width.Should().BeLessThanOrEqualTo(homeView.Bounds.Width);
            banner.Bounds.Width.Should().BeLessThanOrEqualTo(homeView.Bounds.Width);
            var name = homeView
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .First(t => t.Text == home.WorkspaceCards[0].Members[0].Name);
            name.TextTrimming.Should().Be(TextTrimming.CharacterEllipsis);
            ToolTip.GetTip(name).Should().Be(name.Text);
            UiChecks.Check(window).Should().BeEmpty();
            window.Close();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task HomeExplainsFirstVisitAndNoChanges(bool returning) =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            if (returning)
            {
                preferences.Set(
                    "seen.home",
                    DateTimeOffset.UtcNow.AddHours(-2).ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                );
            }
            var api = new FixtureApi();
            api.Answers["/api/activity"] = """{"days":7,"items":[]}""";
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/",
                preferences: preferences
            );
            var home = (HomePage)model.Page!;
            await Ui.UntilAsync(() => home.Activity is { HasContent: true });
            if (returning)
            {
                home.Activity!.Since.Should().Contain("0 tasks done").And.Contain("0 other task changes");
            }
            else
            {
                home.Activity!.Since.Should().Contain("no previous visit");
            }
            home.Activity.Quiet.Should().BeTrue();
            window.Close();
        });

    [Fact]
    public Task FollowingTheSidebarAndTabsNavigatesAndBackReturns() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/");

            Follow(window, "#/p/prj_fixture/overview");
            await Ui.UntilAsync(() => model.Page is ProjectPage { View: "overview" });
            var page = (ProjectPage)model.Page!;
            page.Body.Should().BeOfType<OverviewViewModel>();
            page.Tabs.Select(t => t.Label)
                .Should()
                .Equal("Overview", "Architecture", "Knowledge", "Work", "Board", "Agents", "Health");
            page.Tabs.Single(t => t.View == "knowledge").Badge.Should().Be(1);
            page.Tabs.Single(t => t.View == "work").Badge.Should().Be(2);
            model.Workspaces[0].Members[0].Current.Should().BeTrue("the sidebar marks the shown project");

            Follow(window, "#/p/prj_fixture/board");
            await Ui.UntilAsync(() => model.Board is { Columns.Count: > 0 });
            model.Page.Should().BeSameAs(page, "a view of the same project keeps the page and its header");
            window.GetVisualDescendants().OfType<BoardView>().Should().ContainSingle();

            model.Navigation.Back();
            await Ui.UntilAsync(() => page.View is "overview");
            model.Navigation.Back();
            await Ui.UntilAsync(() => model.Page is HomePage);
        });

    [Fact]
    public Task AWorkspacePageShowsItsNameToCopyAndItsTabs() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/w/main/members");

            var page = model.Page.Should().BeOfType<WorkspacePage>().Subject;
            page.Copy.Should().Be("workspace:main");
            (page.HealthWords, page.HealthKind).Should().Be(("1 warning", "warn"));
            window.GetVisualDescendants().OfType<Border>().Should().Contain(b => b.Name == "HealthBadge");
            page.Tabs.Should().ContainSingle(t => t.Selected).Which.View.Should().Be("members");
            page.Path.Should().StartWith("1 project, created ");
            window
                .GetVisualDescendants()
                .OfType<Button>()
                .Should()
                .Contain(b => b.Name == "CopyName" && (string?)b.Content == "workspace:main");
        });

    [Fact]
    public Task UnknownPagesSayWhatJavaScriptSays() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/p/prj_gone/board");
            model
                .Page.Should()
                .BeOfType<MessagePage>()
                .Which.Message.Should()
                .Be("Project prj_gone is not registered on this machine.");

            model.Navigate("#/w/nowhere");
            await Ui.UntilAsync(() =>
                model.Page is MessagePage { Message: "There is no workspace nowhere on this machine." }
            );

            model.Navigate("#/p/prj_other/work");
            await Ui.UntilAsync(() => model.Page is ProjectPage);
            ((ProjectPage)model.Page)
                .Body.Should()
                .BeOfType<UnreadableBody>("its state is missing")
                .Which.HealthHref.Should()
                .Be("#/p/prj_other/health");
        });

    [Fact]
    public Task AnEarlierLayoutsAddressIsReplacedByWhereItMoved() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/prj_fixture/proposals");

            model.Navigation.Current.Href.Should().Be("#/p/prj_fixture/knowledge/inbox");
            model.Page.Should().BeOfType<ProjectPage>().Which.View.Should().Be("knowledge");
        });

    [Fact]
    public Task RenamingAProjectReviewsAndSendsTheChange() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await Ui.OpenMainAsync(1280, 800, address: "#/p/prj_fixture/overview");
            var page = (ProjectPage)model.Page!;

            _ = page.RenameCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is RenameDialog);
            var dialog = (RenameDialog)model.Services.Dialogs.Current!;
            dialog.Short = "fix ture";
            await dialog.AcceptCommand.ExecuteAsync(null);
            dialog.Error.Should().Contain("Short name");
            dialog.Short = "fixture2";
            await dialog.AcceptCommand.ExecuteAsync(null);
            dialog.ReviewText.Should().Be("Short name: fixture → fixture2");
            await dialog.AcceptCommand.ExecuteAsync(null);

            var post = api.Posts.Should().ContainSingle().Subject;
            post.Path.Should().Be("/api/projects/prj_fixture/rename");
            post.Body.Should().Be("""{"name":"fixture2"}""");
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Renamed");
        });

    [Fact]
    public Task ARegistryChangeReloadsTheSidebar() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, fastLive: true, address: "#/");
            api.Answers["/api/projects"] = Fixtures.Projects.Replace(
                "\"prj_other\"",
                "\"prj_third\"",
                StringComparison.Ordinal
            );

            model.Changed(new Harness.Ui.Api.LiveChange { Registry = true });

            await Ui.UntilAsync(() => model.Outside.Count is 1 && model.Outside[0].Id is "prj_third");
            model.Outside.Should().ContainSingle(p => p.Id == "prj_third");
        });

    [Theory]
    [InlineData("#/")]
    [InlineData("#/p/prj_fixture/overview")]
    [InlineData("#/w/main/overview")]
    [InlineData("#/p/gone/overview")]
    public Task EveryPagePassesTheUiChecks(string address) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) => (await Ui.OpenMainAsync(width, height, address: address)).Window
            )
        );

    [Fact]
    public Task OnANarrowScreenTheSidebarOpensOverThePageAndClosesOnALink() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(390, 844, address: "#/");
            var sidebar = window.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "Sidebar");
            var menu = window.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "Menu");
            sidebar.IsVisible.Should().BeFalse();
            menu.IsVisible.Should().BeTrue();

            menu.IsChecked = true;
            sidebar.IsVisible.Should().BeTrue();
            await Ui.UntilAsync(() => sidebar.Bounds.Width > 0);
            Follow(window, "#/p/prj_fixture/overview");
            await Ui.UntilAsync(() => model.Page is ProjectPage);
            sidebar.IsVisible.Should().BeFalse();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task NavigationToggleReclaimsSpaceAndWorksWithKeyboard(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await Ui.OpenMainAsync(width, 844, address: "#/");
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            var sidebar = main.FindControl<Border>("Sidebar")!;
            var menu = main.FindControl<ToggleButton>("Menu")!;
            var page = main.FindControl<ScrollViewer>("PageScroller")!;
            AutomationProperties.GetName(menu).Should().Be("Navigation");
            menu.Focus();
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Ui.Settle();
            sidebar.IsVisible.Should().Be(width < 760);
            menu.IsChecked.Should().Be(sidebar.IsVisible);
            var firstWidth = page.Bounds.Width;
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
            Ui.Settle();
            sidebar.IsVisible.Should().Be(width >= 760);
            menu.IsChecked.Should().Be(sidebar.IsVisible);
            if (width >= 760)
            {
                firstWidth.Should().BeGreaterThan(page.Bounds.Width);
            }
            menu.IsChecked = true;
            Ui.Settle();
            Application
                .Current!.TryGetResource("AccentWash", window.ActualThemeVariant, out var accentWash)
                .Should()
                .BeTrue();
            var presenter = menu.GetVisualDescendants()
                .OfType<ContentPresenter>()
                .Single(p => p.Name is "PART_ContentPresenter");
            ((ISolidColorBrush)presenter.Background!).Color.Should().Be(((ISolidColorBrush)accentWash!).Color);
            window.MouseMove(
                menu.TranslatePoint(new Point(menu.Bounds.Width / 2, menu.Bounds.Height / 2), window)!.Value
            );
            Ui.Settle();
            ((ISolidColorBrush)presenter.Background).Color.Should().Be(((ISolidColorBrush)accentWash).Color);
            window.Close();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task SidebarFooterAndProjectMarksKeepTheirLayout(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await Ui.OpenMainAsync(width, 844, address: "#/");
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<ToggleButton>("Menu")!.IsChecked = true;
            Ui.Settle();
            var sidebar = main.FindControl<Border>("Sidebar")!;
            var footer = sidebar.GetVisualDescendants().OfType<StackPanel>().Single(x => x.Name == "SidebarFooter");
            var bottom = footer.TranslatePoint(new Point(0, footer.Bounds.Height), sidebar)!.Value.Y;
            (bottom + footer.Margin.Bottom).Should().BeApproximately(sidebar.Bounds.Height, 1);
            footer
                .GetVisualDescendants()
                .OfType<AppLink>()
                .Select(x => x.Href)
                .Should()
                .Equal("#/knowledge", "#/machine", "#/docs");
            var marks = sidebar.GetVisualDescendants().OfType<Border>().Where(x => x.Classes.Contains("project-mark"));
            marks.Should().NotBeEmpty();
            foreach (var mark in marks)
            {
                mark.Bounds.Width.Should().BeApproximately(mark.Bounds.Height, 0.1);
                mark.DataContext.Should().BeOfType<NavProject>();
                var project = (NavProject)mark.DataContext;
                mark.Classes.Should().Contain("pc" + project.MarkColor);
                mark.Background.Should().NotBeNull();
                mark.Child.Should().BeOfType<TextBlock>().Which.Foreground.Should().NotBeNull();
            }
            window.Close();
        });

    /// <summary>Clicks the link to <paramref name="href"/> on the page (in the sidebar first).</summary>
    private static void Follow(Window window, string href) =>
        window
            .GetVisualDescendants()
            .OfType<AppLink>()
            .First(l => l.Href == href && l.IsEffectivelyVisible)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
