using System.Net;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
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
/// The Avalonia Work against the fixture API: Blueprints (cards, filter, create, edit, colour, remove, order), Tasks
/// (filters, rows, the task dialog, create, edit, move, delete), the Inbox (approve and reject each kind), the Board's
/// card id, dragging with the pointer, and the UI checks at every size and theme. Each action's request is checked.
/// </summary>
public sealed class WorkViewTests
{
    private const string Root = "/api/projects/prj_fixture";

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task TaskRowsKeepTitleAndMetadataReadable(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var tasks = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(Fixtures.Folder, "api/projects/{id}/tasks.json"))
            )!;
            tasks["tasks"]![0]!["title"] =
                "A long task title that must remain readable when the available space is narrow";
            api.Answers[Root + "/tasks"] = tasks.ToJsonString();
            var (window, _, _) = await OpenAsync("tasks", api, width, 800);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var row = window
                .GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            row.Padding.Top.Should().BeGreaterThan(4);
            var heading = row.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("task-heading"));
            var icon = heading.GetVisualDescendants().OfType<Harness.Ui.Controls.Icon>().Single();
            var title = heading
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Text?.StartsWith("A long task title", StringComparison.Ordinal) == true);
            var iconRight = icon.TranslatePoint(new Point(icon.Bounds.Width, 0), row)!.Value.X;
            var titleLeft = title.TranslatePoint(default, row)!.Value.X;
            (titleLeft - iconRight).Should().BeInRange(0, 8);
            title.Bounds.Width.Should().BeGreaterThan(0);
            title.TextWrapping.Should().Be(Avalonia.Media.TextWrapping.Wrap);
            var metadata = row.GetVisualDescendants().OfType<Grid>().Single(p => p.Classes.Contains("task-metadata"));
            metadata
                .Children[0]
                .Should()
                .BeOfType<TextBlock>()
                .Which.Text.Should()
                .Be(((TaskRow)row.DataContext!).Acceptance);
            metadata.Children[1].Should().BeOfType<StackPanel>();
            metadata.Children[2].Should().BeOfType<Border>();
            var headingRight = heading.TranslatePoint(new Point(heading.Bounds.Width, 0), row)!.Value.X;
            var metadataLeft = metadata.TranslatePoint(default, row)!.Value.X;
            if (width < 760)
            {
                metadata
                    .TranslatePoint(default, row)!
                    .Value.Y.Should()
                    .BeGreaterThan(heading.TranslatePoint(default, row)!.Value.Y);
            }
            else
            {
                headingRight.Should().BeLessThanOrEqualTo(metadataLeft);
            }
            row.GetVisualDescendants()
                .OfType<Button>()
                .Count(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) is "Edit TASK-0001" or "Delete TASK-0001"
                )
                .Should()
                .Be(2);
            var other = window
                .GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0003" });
            var otherHeading = other
                .GetVisualDescendants()
                .OfType<Grid>()
                .Single(g => g.Classes.Contains("task-heading"));
            var otherMetadata = other
                .GetVisualDescendants()
                .OfType<Grid>()
                .Single(g => g.Classes.Contains("task-metadata"));
            for (var i = 0; i < 3; i++)
            {
                heading
                    .ColumnDefinitions[i]
                    .ActualWidth.Should()
                    .BeApproximately(otherHeading.ColumnDefinitions[i].ActualWidth, 1);
                metadata
                    .ColumnDefinitions[i]
                    .ActualWidth.Should()
                    .BeApproximately(otherMetadata.ColumnDefinitions[i].ActualWidth, 1);
                metadata
                    .Children[i]
                    .TranslatePoint(default, row)!
                    .Value.X.Should()
                    .BeApproximately(otherMetadata.Children[i].TranslatePoint(default, other)!.Value.X, 1);
            }
            UiChecks.Check(window).Should().BeEmpty();
            window.Close();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task TaskDialogsKeepActionsVisibleWithLongContent(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var tasks = System.Text.Json.Nodes.JsonNode.Parse(
                File.ReadAllText(Path.Combine(Fixtures.Folder, "api/projects/{id}/tasks.json"))
            )!;
            tasks["tasks"]![0]!["goal"] = string.Join("\n", Enumerable.Repeat("Long task detail", 80));
            api.Answers[Root + "/tasks"] = tasks.ToJsonString();
            var (window, _, model) = await OpenAsync("tasks", api, width, 600);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var detail = await DialogAsync<TaskDialog>(model);
            await detail.Loaded;
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var detailScroll = layer.FindControl<ScrollViewer>("DialogScroll")!;
            detailScroll.Extent.Height.Should().BeGreaterThan(detailScroll.Viewport.Height);
            var accept = layer.FindControl<Button>("Accept")!;
            accept
                .TranslatePoint(new Point(0, accept.Bounds.Height), window)!
                .Value.Y.Should()
                .BeLessThanOrEqualTo(window.Bounds.Height);
            detail.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            _ = Work(model).Plan.NewTaskCommand.ExecuteAsync(null);
            var form = await DialogAsync<TaskFormDialog>(model);
            form.Goal = string.Join("\n", Enumerable.Repeat("Long task description", 80));
            Ui.Settle();
            var scroll = layer.FindControl<ScrollViewer>("DialogScroll")!;
            accept = layer.FindControl<Button>("Accept")!;
            scroll.Extent.Height.Should().BeGreaterThan(scroll.Viewport.Height);
            accept
                .TranslatePoint(new Point(0, accept.Bounds.Height), window)!
                .Value.Y.Should()
                .BeLessThanOrEqualTo(window.Bounds.Height);
            form.Cancel();
            window.Close();
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task NeutralButtonGetsAnAccentOutlineOnHover(bool dark) =>
        Ui.RunAsync(() =>
        {
            var window = Ui.Show(new StyleGallery(), 1280, 800);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var button = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Neutral"));
            window.MouseMove(Center(button, window));
            Ui.Settle();
            button.TryFindResource("Accent", button.ActualThemeVariant, out var accent).Should().BeTrue();
            button
                .GetVisualDescendants()
                .OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter")
                .BorderBrush.Should()
                .BeEquivalentTo(accent);
            window.Close();
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("tasks", false)]
    [InlineData("tasks", true)]
    [InlineData("blueprints", false)]
    [InlineData("blueprints", true)]
    public Task RemoveControlsRevealOnHoverAndFocus(string section, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await OpenAsync(section);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var button = window
                .GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.Classes.Contains("hover-remove") && b.IsEffectivelyVisible);
            button.Opacity.Should().Be(1, "touch and other non-hover input starts with visible actions");
            button.TryFindResource("Critical", button.ActualThemeVariant, out var critical).Should().BeTrue();
            button
                .GetVisualDescendants()
                .OfType<Harness.Ui.Controls.Icon>()
                .Single()
                .Foreground.Should()
                .BeEquivalentTo(critical);
            window.MouseMove(new Point(1, 1));
            await Ui.UntilAsync(() => button.Opacity < 0.01);
            button.Focus();
            await Ui.UntilAsync(() => button.Opacity > 0.99);
            window.MouseMove(Center(button, window));
            Ui.Settle();
            button.Opacity.Should().Be(1);
            button
                .GetVisualDescendants()
                .OfType<Harness.Ui.Controls.Icon>()
                .Single()
                .Foreground.Should()
                .BeEquivalentTo(critical);
            button
                .GetVisualDescendants()
                .OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter")
                .BorderBrush.Should()
                .BeEquivalentTo(critical);
            window.Close();
        });

    // a blueprint's task rows are not virtualized: each row is laid out in Grids, 28 visuals before TASK-0015 and 25
    // since (its item presenter aside)
    [Fact]
    public Task ATaskRowIsBuiltFromFewVisuals() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await OpenAsync("tasks");

            var rows = window
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("drag-task"))
                .ToArray();
            rows.Should().NotBeEmpty();
            rows.Should().AllSatisfy(r => r.GetSelfAndVisualDescendants().Count().Should().BeLessThanOrEqualTo(25));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task TaskTypeMarksUseBoardColorsInRowsAndEditor(bool dark) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("tasks");
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var row = window
                .GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            var mark = row.GetVisualDescendants().OfType<Harness.Ui.Controls.Icon>().First(i => i.Kind == "spike");
            mark.Classes.Should().Contain("ty-spike");
            _ = Work(model).Plan.NewTaskCommand.ExecuteAsync("BP-009");
            await DialogAsync<TaskFormDialog>(model);
            var picker = window.GetVisualDescendants().OfType<ListBox>().Single(x => x.Name == "TypePicker");
            var icons = picker.GetVisualDescendants().OfType<Harness.Ui.Controls.Icon>().ToArray();
            foreach (var type in TaskStates.Types)
            {
                var icon = icons.Single(i => i.Kind == type);
                icon.Classes.Should().Contain("ty-" + type);
                icon.Foreground.Should().NotBeNull();
            }
            icons.Single(i => i.Kind == "spike").Foreground.Should().BeEquivalentTo(mark.Foreground);
            window.Close();
        });

    [Fact]
    public Task BlueprintsShowEachBlueprintsStateProgressAndDoneWhen() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("blueprints");
            var plan = Work(model).Plan;

            plan.CardChips.Single(c => c.On).Key.Should().Be("open");
            plan.Cards.Select(c => (c.Id, c.StateLabel)).Should().Equal(("BP-009", "in progress"));
            var bp9 = plan.Cards[0];
            bp9.Heading.Should().Be("V13 Features and bugfixes");
            bp9.FrameClass.Should().Be("bp-yellow");
            bp9.ProgressText.Should().Be("0 of 2 tasks done");
            bp9.Counts.Select(c => c.Text).Should().Equal("ready 1");
            bp9.ExitShown.Should().Equal("Released", "Documented");
            bp9.HasNotes.Should().BeTrue();

            plan.CardChips.Single(c => c.Key == "all").On = true;

            plan.Cards.Select(c => (c.Id, c.StateLabel)).Should().Equal(("BP-009", "in progress"), ("BP-008", "done"));
            plan.Cards[0].CanMoveUp.Should().BeFalse();
            plan.Cards[0].CanMoveDown.Should().BeTrue();
        });

    [Fact]
    public Task BlueprintGoalsAndNotesAndTaskGoalsRenderAsMarkdown() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("blueprints");
            var plan = Work(model).Plan;
            plan.CardChips.Single(c => c.Key == "all").On = true;
            Ui.Settle();

            static HarnessMarkdown Shown(Visual root, string markdown) =>
                root.GetVisualDescendants().OfType<HarnessMarkdown>().Single(m => m.Markdown == markdown);
            static bool Has(Visual viewer, string style) =>
                viewer.GetVisualDescendants().OfType<Control>().Any(c => c.Classes.Contains(style));

            // a markdown goal (BP-008) and notes (BP-009) render as lists; a plain goal stays one paragraph
            var goal = Shown(window, "Release **v12**:\n\n- the `harness` binary\n- the docs");
            var notes = Shown(window, "- one\n- two");
            var plain = Shown(window, "Ship v13");
            await Ui.UntilAsync(() =>
                Has(goal, "markdown-list") && Has(notes, "markdown-list") && Has(plain, "markdown-paragraph")
            );
            Has(plain, "markdown-list").Should().BeFalse();

            // the line above a blueprint's tasks is its goal as plain text, without markup characters
            MarkdownText.Plain(goal.Markdown).Should().Be("Release v12: the harness binary the docs");
            plan.Groups.Single(g => g.Id == "BP-009").GoalText.Should().Be("Ship v13");

            // a task's goal in its dialog
            _ = plan.OpenTaskCommand.ExecuteAsync("TASK-0003");
            var detail = await DialogAsync<TaskDialog>(model);
            await detail.Loaded;
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var taskGoal = layer.GetVisualDescendants().OfType<HarnessMarkdown>().Single(m => m.Name == "Goal");
            taskGoal.Markdown.Should().Be("Make it **work**:\n\n- `harness` reads it\n- the docs say so");
            await Ui.UntilAsync(() => Has(taskGoal, "markdown-list"));
            detail.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);

            _ = plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            detail = await DialogAsync<TaskDialog>(model);
            await detail.Loaded;
            Ui.Settle();
            taskGoal = layer.GetVisualDescendants().OfType<HarnessMarkdown>().Single(m => m.Name == "Goal");
            await Ui.UntilAsync(() => Has(taskGoal, "markdown-paragraph"));
            Has(taskGoal, "markdown-list").Should().BeFalse("a plain goal reads as before");
            detail.Cancel();
            window.Close();
        });

    [Fact]
    public Task ANewBlueprintIsSentWithItsSuggestedIdAndChosenColour() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("blueprints");

            _ = Work(model).Plan.NewBlueprintCommand.ExecuteAsync(null);
            var form = await DialogAsync<BlueprintFormDialog>(model);
            await Ui.UntilAsync(() => form.BlueprintId == "BP-010");
            form.Colors[0].IsAuto.Should().BeTrue("a new blueprint may leave its colour to harness");
            await form.AcceptCommand.ExecuteAsync(null);
            form.Error.Should().StartWith("Title");
            form.BlueprintTitle = "Search works offline";
            form.Goal = "No network needed";
            form.Exit[0].Text = "Works on a plane";
            form.Color = form.Colors.Single(c => c.Name == "teal");
            await form.AcceptCommand.ExecuteAsync(null);

            var post = api.Posts.Should().ContainSingle().Subject;
            post.Path.Should().Be(Root + "/blueprints");
            post.Body.Should()
                .Be(
                    """{"id":"BP-010","title":"Search works offline","goal":"No network needed","exit":["Works on a plane"],"notes":"","color":"teal"}"""
                );
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Blueprint BP-010 created");
        });

    [Fact]
    public Task EditingABlueprintKeepsItsIdAndRemovingOneAsksAboutItsTasks() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("blueprints");
            var plan = Work(model).Plan;

            _ = plan.EditBlueprintCommand.ExecuteAsync(plan.Cards[0]);
            var form = await DialogAsync<BlueprintFormDialog>(model);
            form.AsksId.Should().BeFalse();
            form.Color.Name.Should().Be("yellow");
            form.Notes = "";
            await form.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be(Root + "/blueprints/BP-009/edit");
            api.Posts[^1]
                .Body.Should()
                .Be(
                    """{"title":"V13 Features and bugfixes","goal":"Ship v13","exit":["Released","Documented"],"notes":"","color":"yellow"}"""
                );

            _ = plan.RemoveBlueprintCommand.ExecuteAsync(plan.Cards[0]);
            var remove = await DialogAsync<RemoveBlueprintDialog>(model);
            remove.Sub.Should().Be("It has 2 tasks. What happens to them?");
            remove.MoveTo = remove.Targets.Single(t => t.Value == "BP-008");
            await remove.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be(Root + "/blueprints/BP-009/remove");
            api.Posts[^1].Body.Should().Be("""{"tasks":"move","move_to":"BP-008"}""");

            _ = plan.RemoveBlueprintCommand.ExecuteAsync(plan.Cards[0]);
            remove = await DialogAsync<RemoveBlueprintDialog>(model);
            remove.Delete = true;
            remove.Move.Should().BeFalse();
            await remove.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Body.Should().Be("""{"tasks":"delete"}""");
        });

    [Fact]
    public Task MovingABlueprintDownSavesTheWholeOrder() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("blueprints");
            var plan = Work(model).Plan;
            plan.CardChips.Single(c => c.Key == "all").On = true;

            await plan.MoveCardDownCommand.ExecuteAsync(plan.Cards[0]);

            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be((Root + "/blueprints-order", """{"order":["BP-008","BP-009"]}""", api.Posts[0].Origin, "1"));
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Blueprint order saved");
        });

    [Fact]
    public Task TasksShowTheOpenOnesByBlueprintAndFilterByStatusAndBlueprint() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("tasks");
            var plan = Work(model).Plan;

            plan.StatusChips.Where(c => c.On)
                .Select(c => c.Key)
                .Should()
                .Equal("ready", "claimed", "in_progress", "review", "blocked");
            plan.Groups.Select(g => g.Id).Should().Equal("BP-009");
            var rows = plan.Groups[0].Rows;
            rows.Select(r => (r.Id, r.Status, r.Acceptance, r.Editable))
                .Should()
                .Equal(("TASK-0001", "ready", "0/1", true), ("TASK-0003", "claimed", "", false));
            rows[1].Claim.Should().StartWith("claude-code");
            plan.Groups[0].CountText.Should().Be("2 shown");
            plan.Targets.Select(t => t.Id).Should().Equal("BP-008", "—");
            plan.DoneText.Should().Be("1 of 3 tasks done");
            plan.Parts.Select(p => p.Text).Should().Equal("1 done", "1 in flight", "1 ready");

            plan.StatusChips.Single(c => c.Key == "done").On = true;
            plan.Groups.Select(g => g.Id).Should().Equal("BP-009", "BP-008");

            plan.SelectedBlueprint = plan.BlueprintChoices.Single(c => c.Value == "BP-008");
            plan.Groups.Select(g => g.Id).Should().Equal("BP-008");
            plan.Groups[0].Movable.Should().BeFalse("blueprints are ordered while all are shown");
        });

    [Fact]
    public Task StuckTasksAreListed() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/tasks"] = Fixtures.Tasks(("TASK-0009", "blocked", "Stuck"));
            var (_, _, model) = await OpenAsync("tasks", api);
            var plan = Work(model).Plan;

            plan.Stuck.Select(s => (s.Id, s.Why)).Should().Contain(("TASK-0009", "blocked: waits for the server"));
            plan.StuckNote.Should().EndWith("stuck");
        });

    [Fact]
    public Task TheTaskDialogShowsTheTaskItsSessionsAndItsAuditTrail() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("tasks");

            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;

            dialog.HasCancel.Should().BeFalse();
            dialog.Task!.Title.Should().Be("Ready one");
            dialog.CriteriaHead.Should().Be("Acceptance criteria · 0 of 1 met");
            dialog.Criteria.Select(c => (c.Mark, c.Text)).Should().Equal(("○", "It runs"));
            dialog.CriteriaCount.Should().Be("0 of 1 met");
            (dialog.StatusWord, dialog.StatusClass).Should().Be(("ready", "st-ready"));
            dialog.HasScope.Should().BeTrue();
            dialog.HasValidation.Should().BeTrue();
            dialog.HasDone.Should().BeFalse();
            dialog.Actions.Select(a => a.Label).Should().Equal("Delete…", "Edit…", "Defer…");
            dialog.EditCommand.CanExecute(null).Should().BeTrue();
            dialog.Editable.Should().BeTrue();
            dialog.SessionsNote.Should().StartWith("None recorded.");
            api.Gets.Should().Contain(Root + "/tasks/TASK-0001/sessions");

            MainView.RequestFind();
            var view = window.GetVisualDescendants().OfType<MainView>().Single();
            view.FindControl<TextBox>("FindInput")!.Text = "It runs";
            Ui.Settle();
            view.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Should()
                .Contain(t => t.Text == "It runs" && t.Classes.Contains("find-current"));
            view.FindControl<Button>("FindClose")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            await dialog.ShowTrailCommand.ExecuteAsync(null);
            dialog
                .Trail.Select(e => (e.Event, e.Move))
                .Should()
                .Equal(("imported", ""), ("unlocked", "backlog → ready"));

            dialog.MoveTo = dialog.MoveChoices.Single(c => c.Value == "BP-008");
            await dialog.MoveCommand.ExecuteAsync(null);
            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be((Root + "/tasks/TASK-0001/blueprint", """{"blueprint":"BP-008"}""", api.Posts[0].Origin, "1"));
        });

    [Fact]
    public Task SessionsSayWhatTheyUsed() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/tasks/{task}/sessions"] = """
                {"sessions":[{"client":"claude-code","session_id":"0123456789abcdef","origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z","model":"claude-fable-5-2","input_tokens":12000,"output_tokens":3000,"cache_read_tokens":500000,"cache_write_tokens":0,"reasoning_tokens":0,"active_ms":600000,"cost_usd":1.5}],
                 "totals":{"input_tokens":12000,"output_tokens":3000,"cache_read_tokens":500000,"cache_write_tokens":0,"reasoning_tokens":0,"active_ms":600000,"cost_usd":1.5}}
                """;
            var (_, _, model) = await OpenAsync("tasks", api);

            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0003");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;

            var session = dialog.Sessions.Should().ContainSingle().Subject;
            (session.Client, session.ShortId, session.Status).Should().Be(("Claude Code", "01234567", "working"));
            session
                .Usage.Should()
                .Be(
                    "claude-fable-5-2 · 515.0k tokens · in 12.0k · cache read 500.0k · cache write 0 · out 3000 · $1.50 API-equivalent · active 10 min"
                );
            api.Answers[Root + "/tasks/TASK-0003/sessions/claude-code/0123456789abcdef/tail"] = """
                {"entries":[{"kind":"user","text":"Hello"},{"kind":"tool","tool":"Read","text":"file.cs"}],
                 "resume":"claude --resume 0123456789abcdef"}
                """;
            session.ToggleTranscriptCommand.Execute(null);
            await session.TranscriptLoaded;
            session
                .Transcript.Should()
                .Be("You: Hello\n\nRead: file.cs\n\nResume in a terminal: claude --resume 0123456789abcdef");
            dialog.Editable.Should().BeFalse("a claimed task's definition is fixed");
        });

    [Fact]
    public Task APriceTakenFromAnotherModelSaysSoInTheSessionAndTheTotal() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers[Root + "/tasks/{task}/sessions"] = """
                        {"sessions":[
                          {"client":"claude-code","session_id":"0123456789abcdef","origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z","model":"claude-opus-5-9","input_tokens":12000,"output_tokens":3000,"cache_read_tokens":500000,"cache_write_tokens":90000,"cache_write_1h_tokens":80000,"active_ms":600000,"cost_usd":1.5,"cost_estimates":[{"model":"claude-opus-5-9","priced_as":"claude-opus-5"}]},
                          {"client":"codex","session_id":"fedcba9876543210","origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z","model":"gpt-6.1-terra","input_tokens":12000,"output_tokens":3000,"cost_usd":0.03}],
                         "totals":{"input_tokens":24000,"output_tokens":6000,"cache_read_tokens":500000,"cache_write_tokens":90000,"cache_write_1h_tokens":80000,"active_ms":600000,"cost_usd":1.53,"cost_estimates":[{"model":"claude-opus-5-9","priced_as":"claude-opus-5"}]}}
                        """;
                    var (window, _, model) = await OpenAsync("tasks", api, width, height);
                    _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0003");
                    var dialog = await DialogAsync<TaskDialog>(model);
                    await dialog.Loaded;
                    Ui.Settle();

                    const string Mark = " API-equivalent (estimate: claude-opus-5-9 priced as claude-opus-5)";
                    dialog
                        .SessionsUsage.Should()
                        .Contain("$1.53" + Mark)
                        .And.Contain("cache write 90.0k (80.0k for 1 h)");
                    dialog.Sessions[0].Usage.Should().Contain("$1.50" + Mark);
                    dialog.Sessions[1].Usage.Should().Contain("$0.03 API-equivalent").And.NotContain("estimate");
                    // the mark is part of the text shown, so a screen reader reads it with the price
                    var shown = window
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Where(t => t.IsEffectivelyVisible && t.Text?.Contains(Mark, StringComparison.Ordinal) is true)
                        .ToList();
                    shown.Should().HaveCount(2);
                    shown
                        .Select(t => Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(t).GetName())
                        .Should()
                        .OnlyContain(name => name.Contains(Mark, StringComparison.Ordinal));
                    shown[0].BringIntoView();
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Fact]
    public Task TheTranscriptTogglesAndEveryShowReadsItAgain() =>
        Ui.RunAsync(async () =>
        {
            const string Tail = Root + "/tasks/TASK-0003/sessions/claude-code/0123456789abcdef/tail";
            var api = new FixtureApi();
            api.Answers[Root + "/tasks/{task}/sessions"] = """
                {"sessions":[{"client":"claude-code","session_id":"0123456789abcdef","origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z"}],
                 "totals":{}}
                """;
            api.Answers[Tail] =
                """{"entries":[{"kind":"user","text":"First"}],"resume":"claude --resume 0123456789abcdef"}""";
            var (window, _, model) = await OpenAsync("tasks", api);
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0003");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            var session = dialog.Sessions.Should().ContainSingle().Subject;
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            Button Toggle() => layer.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "TranscriptToggle");
            SelectableTextBlock[] Shown() =>
                [
                    .. layer
                        .GetVisualDescendants()
                        .OfType<SelectableTextBlock>()
                        .Where(t => t.Name == "Transcript" && t.IsEffectivelyVisible),
                ];
            int Reads() => api.Gets.Count(g => g == Tail);
            async Task ClickAsync()
            {
                var toggle = Toggle();
                toggle.BringIntoView();
                Ui.Settle();
                var at = toggle
                    .TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window)!
                    .Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                await session.TranscriptLoaded;
                Ui.Settle();
            }

            Toggle().Content.Should().Be("Show transcript");
            Shown().Should().BeEmpty();
            Reads().Should().Be(0);

            await ClickAsync();
            Toggle().Content.Should().Be("Hide transcript");
            AutomationProperties.GetName(Toggle()).Should().Be("Hide transcript");
            Shown()
                .Should()
                .ContainSingle()
                .Which.Text.Should()
                .Be("You: First\n\nResume in a terminal: claude --resume 0123456789abcdef");
            Reads().Should().Be(1);

            await ClickAsync();
            Toggle().Content.Should().Be("Show transcript");
            AutomationProperties.GetName(Toggle()).Should().Be("Show transcript");
            Shown().Should().BeEmpty();
            Reads().Should().Be(1, "hiding reads nothing");

            api.Answers[Tail] =
                """{"entries":[{"kind":"user","text":"First"},{"kind":"text","text":"Later"}],"resume":"claude --resume 0123456789abcdef"}""";
            for (var round = 0; round < 3; round++)
            {
                await ClickAsync();
                Shown().Should().ContainSingle().Which.Text.Should().StartWith("You: First\n\nLater");
                await ClickAsync();
            }
            Reads().Should().Be(4, "every show reads the transcript again");
            layer
                .GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Count(t => t.Name == "Transcript")
                .Should()
                .Be(0, "a hidden transcript is not built (TASK-0013)");

            // A slow read shows that it is loading; hiding meanwhile drops it, so it never shows when it arrives
            var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Tail] = tail.Task;
            session.ToggleTranscriptCommand.Execute(null);
            var slow = session.TranscriptLoaded;
            Ui.Settle();
            layer
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Should()
                .Contain(t => t.Text == "Loading the transcript…" && t.IsEffectivelyVisible);
            Shown().Should().BeEmpty();
            session.ToggleTranscriptCommand.Execute(null);
            tail.SetResult();
            await slow;
            Ui.Settle();
            (session.TranscriptShown, session.Transcript).Should().Be((false, null));
            api.Gates.Remove(Tail);

            // An error stands in place of the transcript, and the next show tries again
            api.Failures[Tail] = HttpStatusCode.InternalServerError;
            await ClickAsync();
            session.TranscriptFailed.Should().BeTrue();
            Shown().Should().BeEmpty();
            layer
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Name == "TranscriptError")
                .IsEffectivelyVisible.Should()
                .BeTrue();
            Checked(window);
            await ClickAsync();
            api.Failures.Remove(Tail);
            await ClickAsync();
            session.TranscriptFailed.Should().BeFalse();
            Shown().Should().ContainSingle().Which.Text.Should().StartWith("You: First");
            Checked(window);
            window.Close();

            static void Checked(Window window)
            {
                foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
                {
                    window.RequestedThemeVariant = theme;
                    UiChecks.Check(window).Should().BeEmpty($"the transcript must pass the UI checks in {theme}");
                }
            }
        });

    [Fact]
    public Task StartingAnAgentOffersModelsAndModes() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/tasks/{task}/sessions"] = """
                {"sessions":[],"totals":{},"hosts":[],"permission_modes":{"claude-code":[
                  {"id":"auto","label":"Auto","description":"Automatic","default":true,"unsafe":false},
                  {"id":"bypass","label":"Bypass","description":"Unrestricted","default":false,"unsafe":true}]}}
                """;
            api.Answers[Root + "/agent-models"] = """
                {"clients":{"claude-code":{"default":{"id":"sonnet","label":"Sonnet"},
                 "models":[{"id":"opus","label":"Opus","source":"seen"}],"refreshing":false}}}
                """;
            var (_, _, model) = await OpenAsync("tasks", api);
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            var form = dialog.AgentSessions;
            form.FormOpen = true;
            await Ui.UntilAsync(() => form.Models.Any(m => m.Value == "opus"));
            form.Models.Select(m => m.Label).Should().Equal("Default (Sonnet)", "Opus (seen)", "Other…");
            form.Modes[1].Display.Should().Contain("unsafe");
            form.Mode = form.Modes[1];
            form.Model = form.Models[^1];
            form.OtherModel = "custom-model";
            form.Prompt = "Do it";
            await form.StartCommand.ExecuteAsync(null);
            api.UiGets.Should().Contain(Root + "/agent-models");
            api.Posts.Should()
                .ContainSingle(p =>
                    p.Path == Root + "/tasks/TASK-0001/agents"
                    && p.Body.Contains("\"model\":\"custom-model\"", StringComparison.Ordinal)
                    && p.Body.Contains("\"mode\":\"bypass\"", StringComparison.Ordinal)
                );
            dialog.Cancel();
        });

    private const string NoAgentSessions = """
        {"sessions":[],"totals":{},"hosts":[],
         "permission_modes":{"claude-code":[{"id":"auto","label":"Auto","description":"Automatic","default":true}],
                             "codex":[{"id":"auto","label":"Auto","description":"Automatic","default":true}]},
         "agent_clients":[
           {"client":"claude-code","label":"Claude Code","available":false,"command":"claude",
            "hint":"Claude Code (claude) was not found: install it so that 'claude' is on PATH, or set HARNESS_CLAUDE_COMMAND to its executable, then restart harness ui"},
           {"client":"codex","label":"Codex","available":false,"command":"codex",
            "hint":"Codex (codex) was not found: install it so that 'codex' is on PATH, or set HARNESS_CODEX_COMMAND to its executable, then restart harness ui"}]}
        """;

    [Fact]
    public Task TheStartFormOffersOnlyTheInstalledAgents() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/agent-models"] = """{"clients":{}}""";
            api.Answers[Root + "/tasks/{task}/sessions"] = NoAgentSessions.Replace(
                "\"codex\",\"label\":\"Codex\",\"available\":false",
                "\"codex\",\"label\":\"Codex\",\"available\":true",
                StringComparison.Ordinal
            );
            var (window, _, model) = await OpenAsync("tasks", api);
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            var form = dialog.AgentSessions;
            form.Clients.Select(c => c.Label).Should().Equal("Codex");
            form.Client!.Value.Should().Be("codex");
            (form.CanStartAgents, form.Unavailable, form.StartCommand.CanExecute(null)).Should().Be((true, null, true));
            form.FormOpen = true;
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var expander = layer
                .GetVisualDescendants()
                .OfType<Expander>()
                .Single(e => Equals(e.Header, "Start an agent on this task"));
            expander.IsEffectivelyEnabled.Should().BeTrue();
            expander
                .GetVisualDescendants()
                .OfType<ComboBox>()
                .First()
                .Items.Cast<Choice>()
                .Select(c => c.Label)
                .Should()
                .Equal("Codex");
            window.Close();
        });

    [Fact]
    public Task WithoutAnInstalledAgentTheStartFormIsDisabledAndSaysWhy() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers[Root + "/agent-models"] = """{"clients":{}}""";
                    api.Answers[Root + "/tasks/{task}/sessions"] = NoAgentSessions;
                    var (window, _, model) = await OpenAsync("tasks", api, width, height);
                    _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
                    var dialog = await DialogAsync<TaskDialog>(model);
                    await dialog.Loaded;
                    var form = dialog.AgentSessions;
                    form.Clients.Should().BeEmpty();
                    form.Client.Should().BeNull();
                    form.CanStartAgents.Should().BeFalse();
                    form.StartCommand.CanExecute(null).Should().BeFalse();
                    form.Unavailable.Should()
                        .StartWith("No agent can be started on this machine.")
                        .And.Contain("HARNESS_CLAUDE_COMMAND")
                        .And.Contain("HARNESS_CODEX_COMMAND");
                    Ui.Settle();
                    var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
                    var expander = layer
                        .GetVisualDescendants()
                        .OfType<Expander>()
                        .Single(e => Equals(e.Header, "Start an agent on this task"));
                    expander.IsEffectivelyEnabled.Should().BeFalse("no agent can be started");
                    expander.IsExpanded.Should().BeFalse();
                    layer
                        .GetVisualDescendants()
                        .OfType<TextBlock>()
                        .Single(t => Equals(t.GetValue(AutomationProperties.NameProperty), "No agent available"))
                        .IsEffectivelyVisible.Should()
                        .BeTrue();
                    return window;
                }
            )
        );

    [Fact]
    public Task AgentLogReplaysThenFollowsAndAcceptsCommands() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/tasks/{task}/sessions"] = """
                {"sessions":[],"totals":{},"hosts":[{"key":"host1234","client":"codex","status":"idle","alive":true,
                  "requested_model":"unknown","model_unlisted":true}],"permission_modes":{}}
                """;
            api.Answers[Root + "/agents/host1234/log"] = """
                {"status":"idle","alive":true,"events":[{"seq":1,"event":"text","text":"first"}]}
                """;
            api.Delays[Root + "/agents/host1234/log"] = TimeSpan.FromMilliseconds(250);
            // test live timings: with the real 3 s reconnect the replay after Drop() left too little of UntilAsync's 5 s
            // on a slow runner (failed on macos-15)
            var (_, _, model) = await OpenAsync("tasks", api, fastLive: true);
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            var panel = dialog.AgentSessions.Hosts.Should().ContainSingle().Subject;
            panel.Heading.Should().Contain("unknown").And.Contain("not in the model list");
            api.Agent(
                """{"project":"prj_fixture","key":"host1234","events":[{"seq":2,"event":"approval","id":"a1","tool":"Read","text":"file"},{"seq":3,"event":"text","text":"second"}]}"""
            );
            await Ui.UntilAsync(() => panel.Entries.Count is 3);
            panel.Entries.Select(e => e.Text).Should().Equal("first", "Wants to use Read: file", "second");
            await panel.Entries[1].AllowCommand.ExecuteAsync(null);
            api.Agent(
                """{"project":"prj_fixture","key":"host1234","events":[{"seq":4,"event":"answered","id":"a1","allow":true}]}"""
            );
            await Ui.UntilAsync(() => panel.Entries[1].Answer == "allowed");
            panel.Message = "Continue";
            await panel.SendCommand.ExecuteAsync(null);
            await panel.StopCommand.ExecuteAsync(null);
            api.Posts.Select(p => p.Path)
                .Should()
                .ContainInOrder(
                    Root + "/agents/host1234/approve",
                    Root + "/agents/host1234/send",
                    Root + "/agents/host1234/stop"
                );
            api.Answers[Root + "/agents/host1234/log"] = """
                {"status":"idle","alive":true,"events":[{"seq":5,"event":"text","text":"after reconnect"}]}
                """;
            api.Drop();
            await Ui.UntilAsync(() => panel.Entries.Any(e => e.Text == "after reconnect"));
            api.GetsWithQuery.Should().Contain(Root + "/agents/host1234/log?after=4");
            dialog.Cancel();
        });

    [Fact]
    public Task AgentSessionFormPassesTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers[Root + "/agent-models"] = """{"clients":{}}""";
                    api.Answers[Root + "/tasks/{task}/sessions"] = """
                        {"sessions":[{"client":"claude-code","session_id":"6f1e2d3c-0000-4000-8000-000000000001",
                         "origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z"}],
                         "totals":{},"hosts":[{"key":"host1234","client":"codex","status":"idle","alive":true}],
                         "permission_modes":{"claude-code":[{"id":"auto","label":"Auto","description":"Automatic","default":true}]}}
                        """;
                    api.Answers[Root + "/agents/host1234/log"] = """
                        {"status":"idle","alive":true,"events":[{"seq":1,"event":"approval","id":"a","tool":"Read","text":"file"}]}
                        """;
                    var (window, _, model) = await OpenAsync("tasks", api, width, height);
                    _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
                    var dialog = await DialogAsync<TaskDialog>(model);
                    await dialog.Loaded;
                    dialog.AgentSessions.FormOpen = true;
                    await Ui.UntilAsync(() => dialog.AgentSessions.Hosts[0].Entries.Count is 1);
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Fact]
    public Task AgentLogPollsWhenTheStreamIsOffline() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var path = Root + "/agents/host1234/log";
            api.Answers[path] = """{"status":"idle","alive":true,"events":[]}""";
            using var http = new HttpClient(api) { BaseAddress = Ui.Server };
            using var services = Ui.Services(http, fastLive: true);
            using var panel = new AgentPanel(
                services,
                "prj_fixture",
                "TASK-0001",
                new AgentHost
                {
                    Key = "host1234",
                    Client = "codex",
                    Status = "idle",
                    Alive = true,
                },
                () => Task.CompletedTask
            );
            await Ui.UntilAsync(() => api.Gets.Contains(path));
            api.Answers[path] = """
                {"status":"idle","alive":true,"events":[{"seq":1,"event":"text","text":"polled"}]}
                """;
            await Ui.UntilAsync(() => panel.Entries.Count is 1);
            panel.Entries[0].Text.Should().Be("polled");
            api.Gets.Count(p => p == path).Should().BeGreaterThanOrEqualTo(2);
        });

    [Fact]
    public Task ANewTaskIsCheckedThenSentWithEveryField() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("tasks");

            _ = Work(model).Plan.NewTaskCommand.ExecuteAsync("BP-009");
            var form = await DialogAsync<TaskFormDialog>(model);
            await Ui.UntilAsync(() => form.IdHint == "TASK-0005");
            form.Blueprint.Value.Should().Be("BP-009");
            await form.AcceptCommand.ExecuteAsync(null);
            form.Error.Should().StartWith("Title");
            form.TaskTitle = "Add offline search";
            form.Goal = "Search without a network";
            form.TaskType = "bug";
            form.Priority = "high";
            form.Criteria[0].Text = "Works offline";
            form.AddCriterionCommand.Execute(null);
            form.Criteria[1].Text = "Documented";
            form.ToggleDependencyCommand.Execute("TASK-0001");
            form.DependsQuery = "other:TASK-0007";
            form.AddTypedDependencyCommand.Execute(null);
            form.ScopeText = "src/search, doc";
            form.AddScopeCommand.Execute(null);
            form.Options.Select(o => o.Id).Should().Equal("TASK-0001", "TASK-0003");
            await form.AcceptCommand.ExecuteAsync(null);

            var post = api.Posts.Should().ContainSingle().Subject;
            post.Path.Should().Be(Root + "/tasks");
            post.Body.Should()
                .Be(
                    """{"title":"Add offline search","goal":"Search without a network","type":"bug","priority":"high","blueprint":"BP-009","depends_on":["TASK-0001","other:TASK-0007"],"acceptance":["Works offline","Documented"],"scope":["src/search","doc"]}"""
                );
        });

    [Fact]
    public Task TheTaskFormsListsAndChipFieldsWorkFromTheKeyboard() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("tasks");
            _ = Work(model).Plan.NewTaskCommand.ExecuteAsync("BP-009");
            var form = await DialogAsync<TaskFormDialog>(model);

            // Done when (app.js listBuilder): Enter adds the next criterion after this one; Backspace in an empty one removes it
            var view = window.GetVisualDescendants().OfType<TaskFormView>().Single();
            var first = view.GetVisualDescendants().OfType<TextBox>().Single(t => t.DataContext == form.Criteria[0]);
            first.Text = "Works offline";
            first.RaiseEvent(
                new KeyEventArgs
                {
                    RoutedEvent = InputElement.KeyDownEvent,
                    Key = Key.Enter,
                    Source = first,
                }
            );
            Ui.Settle();
            form.Criteria.Select(c => c.Text).Should().Equal("Works offline", "");
            model.Services.Dialogs.Current.Should().BeSameAs(form, "Enter in a criterion does not send the form");
            form.RemoveEmptyCriterion(form.Criteria[1]).Should().BeSameAs(form.Criteria[0]);
            form.Criteria.Should().ContainSingle();
            form.RemoveEmptyCriterion(form.Criteria[0])
                .Should()
                .BeNull("a criterion with words, or the last one, stays");

            // Scope (app.js tokenInput): a comma takes the paths before it; Backspace in the empty field drops the last chip
            form.ScopeText = "src/search, doc,";
            form.Scope.Should().Equal("src/search", "doc");
            form.ScopeText.Should().BeEmpty();
            form.RemoveLastScope();
            form.Scope.Should().Equal("src/search");

            // Depends on (app.js taskPicker): Enter picks the first task shown, or takes another project's as typed
            form.DependsQuery = "Claimed";
            form.PickDependency();
            form.Depends.Should().Equal("TASK-0003");
            form.DependsQuery = "other:TASK-0007";
            form.PickDependency();
            form.Depends.Should().Equal("TASK-0003", "other:TASK-0007");
            form.RemoveLastDependency();
            form.Depends.Should().Equal("TASK-0003");
            form.Cancel();
            window.Close();
        });

    [Fact]
    public Task EditingATaskKeepsItsIdAndDeletingOneAsksFirst() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("tasks");
            var plan = Work(model).Plan;

            await plan.EditTaskCommand.ExecuteAsync("TASK-0003");
            model.Services.Dialogs.IsOpen.Should().BeFalse("a claimed task cannot be edited");

            _ = plan.EditTaskCommand.ExecuteAsync("TASK-0001");
            var form = await DialogAsync<TaskFormDialog>(model);
            form.IdEditable.Should().BeFalse();
            form.Criteria.Select(c => c.Text).Should().Equal("It runs");
            form.TaskTitle = "Ready one, restated";
            await form.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be(Root + "/tasks/TASK-0001/edit");
            api.Posts[^1]
                .Body.Should()
                .Be(
                    """{"title":"Ready one, restated","goal":"Try it out","type":"spike","priority":"high","blueprint":"BP-009","depends_on":[],"acceptance":["It runs"],"scope":["src"]}"""
                );
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "TASK-0001 saved");

            var deleting = plan.DeleteTaskCommand.ExecuteAsync("TASK-0001");
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.Danger.Should().BeTrue();
            await confirm.AcceptCommand.ExecuteAsync(null);
            await deleting;
            api.Posts[^1].Should().Be((Root + "/tasks/TASK-0001/delete", "{}", api.Posts[^1].Origin, "1"));
        });

    [Fact]
    public Task TheInboxListsEachKindAndApprovesOrRejectsIt() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("inbox");
            var inbox = Work(model).Inbox;

            inbox.TaskCards.Single().Title.Should().Be("Proposed task");
            inbox
                .TaskCards[0]
                .Provenance.Should()
                .StartWith("depends on TASK-0001 · scope src · proposed by agent:test");
            inbox.BlueprintCards.Single().Head.Should().Be("New blueprint");
            inbox.BlueprintCards[0].List.Should().Equal("Done when shipped");
            inbox.ArchCards.Single().Head.Should().Be("Task from the agent's observation");
            inbox.ArchCards[0].Tags.Should().Equal("the agent's reading");

            _ = inbox.ApproveCommand.ExecuteAsync(inbox.TaskCards[0]);
            var task = await DialogAsync<TaskFormDialog>(model);
            task.TaskTitle.Should().Be("Proposed task");
            task.Depends.Should().Equal("TASK-0001");
            await task.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be(Root + "/task-proposals/tpr_d83fd9b21428d3a1/approve");
            api.Posts[^1]
                .Body.Should()
                .Be(
                    """{"task":{"title":"Proposed task","goal":"Its goal","type":"feature","priority":"medium","blueprint":"BP-009","depends_on":["TASK-0001"],"acceptance":["Checked"],"scope":["src"]}}"""
                );

            _ = inbox.ApproveCommand.ExecuteAsync(inbox.BlueprintCards[0]);
            var blueprint = await DialogAsync<BlueprintFormDialog>(model);
            blueprint.AsksId.Should().BeFalse();
            await blueprint.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be(Root + "/blueprint-proposals/bpr_d5e2ea05446c7188/approve");
            api.Posts[^1]
                .Body.Should()
                .Be(
                    """{"edit":{"title":"Proposed blueprint","goal":"Its goal","exit":["Done when shipped"],"notes":"a note"}}"""
                );

            _ = inbox.ApproveCommand.ExecuteAsync(inbox.ArchCards[0]);
            var arch = await DialogAsync<ArchApproveDialog>(model);
            arch.IsTask.Should().BeTrue();
            await arch.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    (
                        Root + "/arch-proposals/apr_94991f3b07840fe6/approve",
                        """{"title":"Split the service","body":"It does two things"}""",
                        api.Posts[^1].Origin,
                        "1"
                    )
                );

            _ = inbox.RejectCommand.ExecuteAsync(inbox.ArchCards[0]);
            var reject = await DialogAsync<RejectDialog>(model);
            reject.Note = "not now";
            await reject.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    (
                        Root + "/arch-proposals/apr_94991f3b07840fe6/reject",
                        """{"note":"not now"}""",
                        api.Posts[^1].Origin,
                        "1"
                    )
                );
        });

    [Fact]
    public Task TheInboxFiltersByStatus() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("inbox");
            var inbox = Work(model).Inbox;
            api.Answers[Root + "/task-proposals"] = """{"proposals":[]}""";
            api.Answers[Root + "/blueprint-proposals"] = """{"proposals":[]}""";
            api.Answers[Root + "/arch-proposals"] = """{"proposals":[]}""";

            inbox.StatusChips.Single(c => c.Key == "rejected").On = true;

            await Ui.UntilAsync(() => inbox.Empty is not null);
            inbox.Empty.Should().Be("No rejected proposals.");
            inbox.StatusChips.Where(c => c.On).Select(c => c.Key).Should().Equal("rejected");
        });

    [Fact]
    public Task ATasksAddressOpensItsDialog() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/p/prj_fixture/work/TASK-0001");

            var dialog = await DialogAsync<TaskDialog>(model);
            Work(model).Section.Should().Be("tasks");
            dialog.Title.Should().Be("TASK-0001 · Ready one");
            dialog.Sub.Should().Be("In blueprint BP-009");
        });

    [Fact]
    public Task TheBoardsCardIdOpensTheSameTaskDialog() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800);

            var open = window
                .GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.Name == "OpenTask" && (string?)b.Content == "TASK-0001");
            open.Command!.Execute(open.CommandParameter);

            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            dialog.Task!.Id.Should().Be("TASK-0001");
        });

    [Fact]
    public Task DraggingATaskOntoAnotherBlueprintMovesIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("tasks");
            var view = window.GetVisualDescendants().OfType<WorkView>().Single();
            var row = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            var from = Center(row, window);

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 20));
            Ui.Settle();
            var target = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b =>
                    b.Classes.Contains("drop-blueprint")
                    && b.DataContext is TaskGroup { Id: "BP-008" }
                    && b.IsEffectivelyVisible
                );
            var to = Center(target, window);
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);

            await Ui.UntilAsync(() => api.Posts.Count > 0);
            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be((Root + "/tasks/TASK-0001/blueprint", """{"blueprint":"BP-008"}""", api.Posts[0].Origin, "1"));
            model.Services.Dialogs.IsOpen.Should().BeFalse("a drop is not a click");
        });

    [Fact]
    public Task ADropThatTimesOutIsAToast() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("tasks", height: 1800);
            api.Timeouts.UnionWith([Root + "/tasks/TASK-0001/blueprint", Root + "/blueprints-order"]);
            var view = window.GetVisualDescendants().OfType<WorkView>().Single();
            var row = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            var from = Center(row, window);
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 20));
            Ui.Settle();
            var target = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b =>
                    b.Classes.Contains("drop-blueprint")
                    && b.DataContext is TaskGroup { Id: "BP-008" }
                    && b.IsEffectivelyVisible
                );
            var to = Center(target, window);
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);

            await Ui.UntilAsync(() => model.Services.Toasts.Items.Count is 1);
            var toast = model.Services.Toasts.Items[0];
            toast.Bad.Should().BeTrue();
            toast.Text.Should().Be($"POST {Root}/tasks/TASK-0001/blueprint: no answer within 100 s");

            // the other drop the handler makes: a blueprint placed
            await Work(model).Plan.PlaceAsync("BP-009", "BP-008", after: true);
            model.Services.Toasts.Items.Should().HaveCount(2).And.OnlyContain(t => t.Bad);
        });

    [Fact]
    public Task DraggingATaskHighlightsTheBlueprintItWouldMoveTo() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, _) = await OpenAsync("tasks");
            var view = window.GetVisualDescendants().OfType<WorkView>().Single();
            var row = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            var own = row.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("drop-blueprint"));
            Border[] Highlighted() =>
                [.. view.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("droptarget"))];
            var from = Center(row, window);

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 20));
            Ui.Settle();
            Highlighted().Should().BeEmpty("the task's own blueprint is no target");

            var target = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b =>
                    b.Classes.Contains("drop-blueprint")
                    && b.DataContext is TaskGroup { Id: "BP-008" }
                    && b.IsEffectivelyVisible
                );
            target.Should().NotBeSameAs(own);
            var bounds = target.Bounds;
            window.MouseMove(Center(target, window));
            Ui.Settle();
            Highlighted().Should().ContainSingle().Which.Should().BeSameAs(target);
            target
                .Background.Should()
                .BeSameAs(
                    window.TryFindResource("AccentWash", window.ActualThemeVariant, out var wash) ? wash : null,
                    "the target is tinted with the theme's AccentWash"
                );
            target.Bounds.Should().Be(bounds, "highlighting does not move the layout");

            // a chip of the Move to strip is a target too
            if (
                view.GetVisualDescendants()
                    .OfType<Border>()
                    .FirstOrDefault(b =>
                        b.Classes.Contains("bpframe") && b.Classes.Contains("drop-blueprint") && b.IsEffectivelyVisible
                    ) is
                { } chip
            )
            {
                window.MouseMove(Center(chip, window));
                Ui.Settle();
                Highlighted()
                    .Should()
                    .ContainSingle()
                    .Which.Should()
                    .BeSameAs(chip, "the highlight follows the pointer");
            }

            window.MouseMove(new Point(1, 1));
            Ui.Settle();
            Highlighted().Should().BeEmpty("off every target nothing is highlighted");

            // Escape cancels: nothing highlighted, and the release moves nothing
            window.MouseMove(Center(target, window));
            Ui.Settle();
            Highlighted().Should().ContainSingle();
            window.KeyPress(
                Avalonia.Input.Key.Escape,
                Avalonia.Input.RawInputModifiers.None,
                Avalonia.Input.PhysicalKey.Escape,
                null
            );
            Ui.Settle();
            Highlighted().Should().BeEmpty("Escape cancels the drag");
            window.MouseUp(Center(target, window), MouseButton.Left);
            Ui.Settle();
            api.Posts.Should().BeEmpty("a cancelled drag moves nothing");

            // dropped: moved, and the highlight is gone
            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 20));
            window.MouseMove(Center(target, window));
            Ui.Settle();
            Highlighted().Should().ContainSingle();
            window.MouseUp(Center(target, window), MouseButton.Left);
            Ui.Settle();
            Highlighted().Should().BeEmpty("the drop clears the highlight");
            await Ui.UntilAsync(() => api.Posts.Count > 0);
            api.Posts.Should().ContainSingle().Which.Body.Should().Be("""{"blueprint":"BP-008"}""");
        });

    [Fact]
    public Task DraggingABlueprintOntoAnotherReordersThem() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("blueprints", height: 1800);
            Work(model).Plan.CardChips.Single(c => c.Key == "all").On = true;
            Ui.Settle();
            var cards = window
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("bpcard"))
                .ToArray();
            var bp8 = cards.Single(c => ((BlueprintCard)c.DataContext!).Id == "BP-008");
            var bp9 = cards.Single(c => ((BlueprintCard)c.DataContext!).Id == "BP-009");
            var from = Center(bp8, window) + new Point(0, -bp8.Bounds.Height / 4);
            // the upper half of BP-009: before it
            var to = bp9.TranslatePoint(new Point(bp9.Bounds.Width / 2, bp9.Bounds.Height / 4), window)!.Value;

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(-20, 0));
            window.MouseMove(to);
            window.MouseUp(to, MouseButton.Left);

            await Ui.UntilAsync(() => api.Posts.Count > 0);
            api.Posts.Should().ContainSingle().Which.Body.Should().Be("""{"order":["BP-008","BP-009"]}""");
        });

    [Fact]
    public Task DraggingABlueprintCardMarksWhereItLands() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("blueprints", height: 1800);
            Work(model).Plan.CardChips.Single(c => c.Key == "all").On = true;
            Ui.Settle();
            var cards = window
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("bpcard"))
                .ToArray();
            var bp8 = cards.Single(c => ((BlueprintCard)c.DataContext!).Id == "BP-008");
            var bp9 = cards.Single(c => ((BlueprintCard)c.DataContext!).Id == "BP-009");
            var from = Center(bp8, window) + new Point(0, -bp8.Bounds.Height / 4);
            var bounds = bp9.Bounds;

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(-20, 0));
            Markers(cards).Should().BeEmpty("the dragged blueprint itself is no place to land");

            window.MouseMove(At(bp9, 0.25, window));
            Ui.Settle();
            var before = Markers(cards).Should().ContainSingle().Which;
            before.Target.Should().BeSameAs(bp9);
            before.Marker.After.Should().BeFalse("the upper half places it before");
            before.Marker.Bounds.Height.Should().Be(DropMarker.Thickness);
            before
                .Marker.Background.Should()
                .BeSameAs(
                    window.TryFindResource("Accent", window.ActualThemeVariant, out var accent) ? accent : null,
                    "the bar is Accent"
                );
            var top = before.Marker.TranslatePoint(new Point(), window)!.Value.Y;
            top.Should()
                .BeLessThan(bp9.TranslatePoint(new Point(), window)!.Value.Y, "the bar sits in the gap above the card");
            bp9.Bounds.Should().Be(bounds, "marking a target does not move the layout");

            window.MouseMove(At(bp9, 0.75, window));
            Ui.Settle();
            var after = Markers(cards).Should().ContainSingle().Which;
            after.Target.Should().BeSameAs(bp9);
            after.Marker.After.Should().BeTrue("the lower half places it after");
            after
                .Marker.TranslatePoint(new Point(), window)!
                .Value.Y.Should()
                .BeGreaterThan(bp9.TranslatePoint(new Point(0, bp9.Bounds.Height), window)!.Value.Y, "below the card");

            window.MouseMove(new Point(1, 1));
            Markers(cards).Should().BeEmpty("off every blueprint nothing is marked");

            window.MouseMove(At(bp9, 0.75, window));
            window.MouseUp(At(bp9, 0.75, window), MouseButton.Left);
            Markers(cards).Should().BeEmpty("the drop clears the mark");
            await Ui.UntilAsync(() => api.Posts.Count > 0);
            Order(api.Posts.Should().ContainSingle().Which.Body).Should().ContainInOrder("BP-009", "BP-008");
        });

    [Fact]
    public Task DraggingATaskGroupMarksWhereItLands() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync("tasks", height: 1800);
            // with the done tasks shown, BP-009 and BP-008 both have a group
            Work(model).Plan.StatusChips.Single(c => c.Key == "done").On = true;
            Ui.Settle();
            var groups = window
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("group") && b.DataContext is TaskGroup { Movable: true })
                .ToArray();
            groups.Should().HaveCountGreaterThan(1);
            var (first, second) = (groups[0], groups[1]);
            var header = second
                .GetVisualDescendants()
                .OfType<DockPanel>()
                .First(d => d.Classes.Contains("drag-blueprint"));
            var title = header.GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible);
            var from = Center(title, window);

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, -20));
            window.MouseMove(At(first, 0.75, window));
            Ui.Settle();
            Markers(groups)
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<(Border Target, DropMarker Marker)>(m => m.Target == first && m.Marker.After);
            window.MouseMove(At(first, 0.1, window));
            Ui.Settle();
            Markers(groups)
                .Should()
                .ContainSingle()
                .Which.Should()
                .Match<(Border Target, DropMarker Marker)>(m => m.Target == first && !m.Marker.After);

            window.MouseUp(At(first, 0.1, window), MouseButton.Left);
            Markers(groups).Should().BeEmpty();
            await Ui.UntilAsync(() => api.Posts.Count > 0);
            Order(api.Posts.Should().ContainSingle().Which.Body)
                .Should()
                .ContainInOrder(((TaskGroup)second.DataContext!).Id, ((TaskGroup)first.DataContext!).Id);
        });

    [Fact]
    public Task DraggingATaskMarksNoBlueprintPlace() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await OpenAsync("tasks");
            var view = window.GetVisualDescendants().OfType<WorkView>().Single();
            var row = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Classes.Contains("drag-task") && b.DataContext is TaskRow { Id: "TASK-0001" });
            var from = Center(row, window);

            window.MouseDown(from, MouseButton.Left);
            window.MouseMove(from + new Point(0, 20));
            Ui.Settle();
            var target = view.GetVisualDescendants()
                .OfType<Border>()
                .First(b =>
                    b.Classes.Contains("drop-blueprint")
                    && b.DataContext is TaskGroup { Id: "BP-008" }
                    && b.IsEffectivelyVisible
                );
            window.MouseMove(At(target, 0.25, window));
            Markers(view.GetVisualDescendants().OfType<Border>())
                .Should()
                .BeEmpty("a task moves into a blueprint, not between them");
            window.MouseUp(At(target, 0.25, window), MouseButton.Left);
        });

    private static Point At(Control control, double height, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height * height), window)!.Value;

    private static (Border Target, DropMarker Marker)[] Markers(IEnumerable<Border> targets) =>
        [
            .. targets
                .Select(t => (t, AdornerLayer.GetAdorner(t) as DropMarker))
                .Where(m => m.Item2 is not null)
                .Select(m => (m.t, m.Item2!)),
        ];

    private static string[] Order(string body) =>
        [.. JsonElement.Parse(body).GetProperty("order").EnumerateArray().Select(x => x.GetString()!)];

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task BlueprintCardsFillOneColumn(int width) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("blueprints", width: width, height: 1800);
            Work(model).Plan.CardChips.Single(c => c.Key == "all").On = true;
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<WorkView>().Single();
            var list = view.FindControl<ItemsControl>("Cards")!;
            var cards = list.GetVisualDescendants()
                .OfType<Border>()
                .Where(card => card.Classes.Contains("bpcard"))
                .ToArray();
            cards.Should().HaveCountGreaterThan(1);
            foreach (var card in cards)
            {
                card.Bounds.Width.Should().BeApproximately(list.Bounds.Width, 1);
            }
            var positions = cards.Select(card => card.TranslatePoint(new Point(), list)!.Value).ToArray();
            positions[1].X.Should().BeApproximately(positions[0].X, 1);
            positions[1].Y.Should().BeGreaterThanOrEqualTo(positions[0].Y + cards[0].Bounds.Height);
        });

    [Theory]
    [InlineData("blueprints")]
    [InlineData("tasks")]
    [InlineData("inbox")]
    public Task WorkPassesTheUiChecks(string section) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers[Root + "/tasks"] = Fixtures.Tasks(
                        ("TASK-0009", "blocked", "A blocked task whose title is long enough to wrap on a phone")
                    );
                    return (await OpenAsync(section, api, width, height)).Window;
                }
            )
        );

    [Theory]
    [InlineData("task")]
    [InlineData("form")]
    [InlineData("blueprint")]
    public Task WorkDialogsPassTheUiChecks(string which) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, model) = await OpenAsync("tasks", null, width, height);
                    var plan = Work(model).Plan;
                    switch (which)
                    {
                        case "task":
                            _ = plan.OpenTaskCommand.ExecuteAsync("TASK-0001");
                            await (await DialogAsync<TaskDialog>(model)).Loaded;
                            break;
                        case "form":
                            _ = plan.NewTaskCommand.ExecuteAsync(null);
                            await DialogAsync<TaskFormDialog>(model);
                            break;
                        default:
                            _ = plan.NewBlueprintCommand.ExecuteAsync(null);
                            await DialogAsync<BlueprintFormDialog>(model);
                            break;
                    }
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Fact]
    public Task TheAgentFormAndATranscriptAreBuiltOnlyWhenOpened() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/tasks/{task}/sessions"] = """
                {"sessions":[{"client":"claude-code","session_id":"0123456789abcdef","origin":"hooks","status":"working","started_at":"2026-11-13T09:00:00Z","ended_at":"2026-11-13T09:30:00Z"}],
                 "totals":{}}
                """;
            api.Answers[Root + "/tasks/TASK-0003/sessions/claude-code/0123456789abcdef/tail"] =
                """{"entries":[{"kind":"user","text":"First"}],"resume":""}""";
            var (window, _, model) = await OpenAsync("tasks", api);
            _ = Work(model).Plan.OpenTaskCommand.ExecuteAsync("TASK-0003");
            var dialog = await DialogAsync<TaskDialog>(model);
            await dialog.Loaded;
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var form = layer
                .GetVisualDescendants()
                .OfType<Expander>()
                .Single(e => Equals(e.Header, "Start an agent on this task"));
            Border? Well() =>
                layer.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Name == "TranscriptWell");

            // the form to start an agent: its fields come with the open fold (TASK-0013)
            OnDemandChecks.Body(form).Should().BeNull("the closed form is not built");
            form.GetVisualDescendants().OfType<ComboBox>().Should().BeEmpty();
            dialog.AgentSessions.FormOpen = true;
            Ui.Settle();
            form.GetVisualDescendants()
                .OfType<ComboBox>()
                .Select(c => c.GetValue(AutomationProperties.NameProperty))
                .Should()
                .Equal("Agent", "Model", "Permission mode");
            form.GetVisualDescendants()
                .OfType<Button>()
                .Should()
                .Contain(b => Equals(b.Content, "Start") && b.IsEffectivelyVisible);
            dialog.AgentSessions.FormOpen = false;
            Ui.Settle();
            OnDemandChecks.Body(form).Should().BeNull("closing the fold drops the form");

            // a session's transcript: its well comes with Show transcript
            var session = dialog.Sessions.Single();
            Well().Should().BeNull("a hidden transcript is not built");
            session.ToggleTranscriptCommand.Execute(null);
            await session.TranscriptLoaded;
            Ui.Settle();
            Well().Should().NotBeNull();
            Well()!.IsEffectivelyVisible.Should().BeTrue();
            Well()!
                .GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Single(t => t.Name == "Transcript")
                .Text.Should()
                .Contain("First");
            session.ToggleTranscriptCommand.Execute(null);
            Ui.Settle();
            Well().Should().BeNull("hiding the transcript drops its well");
            window.Close();
        });

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        string section,
        FixtureApi? api = null,
        int width = 1280,
        int height = 800,
        bool fastLive = false
    )
    {
        var opened = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            fastLive: fastLive,
            address: $"#/p/prj_fixture/work/{section}"
        );
        await Ui.UntilAsync(() =>
            opened.Model.Page is ProjectPage { Body: WorkViewModel { Plan.HasContent: true, Inbox.HasContent: true } }
        );
        Ui.Settle();
        return opened;
    }

    private static WorkViewModel Work(MainViewModel model) => (WorkViewModel)((ProjectPage)model.Page!).Body!;

    private static async Task<T> DialogAsync<T>(MainViewModel model)
        where T : DialogViewModel
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is T);
        Ui.Settle();
        return (T)model.Services.Dialogs.Current!;
    }

    private static Point Center(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
}
