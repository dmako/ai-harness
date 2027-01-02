using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A task's dialog opens at once (TASK-0019): it shows what the card shows while the task is read, a card pointed at
/// for a moment reads the task ahead of the click, and what was read is reused briefly until a live change touches it.
/// </summary>
public sealed class TaskDetailsTests
{
    private const string Board = $"#/p/{Fixtures.ProjectId}/board";
    private const string Tasks = $"/api/projects/{Fixtures.ProjectId}/tasks";
    private const string Sessions = $"/api/projects/{Fixtures.ProjectId}/tasks/TASK-0002/sessions";

    [Fact]
    public Task ACardPointedAtIsReadAheadAndTheClickUsesIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync();
            Point(window, Card(window, "TASK-0002"));
            await Ui.UntilAsync(() => api.Gets.Contains(Tasks) && api.Gets.Contains(Sessions));
            var reads = api.Gets.Count;

            var dialog = Open(model, "TASK-0002");
            await dialog.Loaded;
            dialog.Task!.Id.Should().Be("TASK-0002");
            api.Gets.Skip(reads).Should().NotContain([Tasks, Sessions], "the click found them read");
            Close(model);
            window.Close();
        });

    [Fact]
    public Task APointerPassingOverReadsNothing() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, _) = await OpenAsync();
            Point(window, Card(window, "TASK-0002"));
            window.MouseMove(new Point(1, 1));
            await Task.Delay(HoverIntent.Delay * 2);
            Ui.Settle();
            api.Gets.Should().NotContain(Sessions);
            window.Close();
        });

    [Fact]
    public Task LeavingBeforeTheReadIsDoneCancelsIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync();
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Tasks] = read.Task;
            Point(window, Card(window, "TASK-0002"));
            await Ui.UntilAsync(() => model.Services.TaskDetails.HasPlan(Fixtures.ProjectId));
            window.MouseMove(new Point(1, 1));
            Ui.Settle();
            model.Services.TaskDetails.HasPlan(Fixtures.ProjectId).Should().BeFalse("dropped, nobody waits for it");
            read.SetResult();
            // time for a request still waiting to be answered
            await Task.Delay(200);
            Ui.Settle();
            api.Gets.Should().NotContain(Tasks, "the request was cancelled before it was answered");

            // a click afterwards reads again
            var dialog = Open(model, "TASK-0002");
            await dialog.Loaded;
            dialog.Task.Should().NotBeNull();
            Close(model);
            window.Close();
        });

    [Fact]
    public Task ADialogsReadIsNotCancelledWhenThePointerLeaves() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync();
            api.Delays[Tasks] = TimeSpan.FromMilliseconds(500);
            Point(window, Card(window, "TASK-0002"));
            await Ui.UntilAsync(() => model.Services.TaskDetails.HasPlan(Fixtures.ProjectId));
            var dialog = Open(model, "TASK-0002");
            // the dialog covers the card: the pointer leaves it
            window.MouseMove(new Point(1, 1));
            await dialog.Loaded;
            dialog.Task.Should().NotBeNull();
            dialog.LoadError.Should().BeNull();
            api.Gets.Count(g => g == Tasks).Should().Be(1, "the prefetch's read, shared");
            Close(model);
            window.Close();
        });

    [Fact]
    public Task WhatWasReadIsReusedBrieflyAndALiveChangeDropsIt() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync(fastLive: true);
            var first = Open(model, "TASK-0002");
            await first.Loaded;
            Close(model);
            var again = Open(model, "TASK-0002");
            await again.Loaded;
            Close(model);
            api.Gets.Count(g => g == Tasks).Should().Be(1, "read once, reused");
            api.Gets.Count(g => g == Sessions).Should().Be(1);

            // another project's change keeps it; this project's tasks drop it
            var reloads = model.LiveReloads;
            api.Change("""{"projects":["prj_other"],"kinds":{"prj_other":["tasks"]}}""");
            await Ui.UntilAsync(() => model.LiveReloads > reloads);
            model.Services.TaskDetails.HasPlan(Fixtures.ProjectId).Should().BeTrue();
            reloads = model.LiveReloads;
            api.Change(
                $$$"""{"projects":["{{{Fixtures.ProjectId}}}"],"kinds":{"{{{Fixtures.ProjectId}}}":["tasks"]}}"""
            );
            await Ui.UntilAsync(() => model.LiveReloads > reloads);
            model.Services.TaskDetails.HasPlan(Fixtures.ProjectId).Should().BeFalse();
            model.Services.TaskDetails.HasSessions(Fixtures.ProjectId, "TASK-0002").Should().BeFalse();

            var third = Open(model, "TASK-0002");
            await third.Loaded;
            api.Gets.Count(g => g == Tasks).Should().Be(2, "read anew after the change");
            Close(model);
            window.Close();
        });

    [Fact]
    public Task ADialogFromACardShowsTheCardAtOnceWhileTheTaskIsRead() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await OpenAsync();
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Tasks] = read.Task;
            var dialog = Open(model, "TASK-0002");
            Ui.Settle();
            dialog.Title.Should().StartWith("TASK-0002 · ");
            dialog.Previewing.Should().BeTrue();
            dialog.Waiting.Should().BeFalse("no blank Loading…");
            var view = window.GetVisualDescendants().OfType<TaskDialogView>().Single();
            var preview = view.FindControl<StackPanel>("Preview")!;
            preview.IsEffectivelyVisible.Should().BeTrue();
            preview.GetVisualDescendants().OfType<TextBlock>().First().Text.Should().Be(dialog.Preview!.Line);
            dialog.Preview.Line.Should().Contain("in progress");

            read.SetResult();
            await dialog.Loaded;
            Ui.Settle();
            dialog.Previewing.Should().BeFalse();
            preview.IsVisible.Should().BeFalse();
            Close(model);
            window.Close();
        });

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(bool fastLive = false)
    {
        var opened = await Ui.OpenMainAsync(1600, 900, address: Board, fastLive: fastLive);
        await Ui.UntilAsync(() => opened.Model.Board is { Loading: false });
        Ui.Settle();
        return opened;
    }

    private static TaskCard Card(Window window, string id) =>
        window
            .GetVisualDescendants()
            .OfType<TaskCard>()
            .Single(c => c.DataContext is TaskCardViewModel { Id: var i } && i == id);

    private static void Point(Window window, Control card)
    {
        var center = card.TranslatePoint(new Point(card.Bounds.Width / 2, card.Bounds.Height / 2), window)!.Value;
        window.MouseMove(center, RawInputModifiers.None);
        Ui.Settle();
    }

    private static TaskDialog Open(MainViewModel model, string id)
    {
        _ = model.Board!.OpenTaskCommand.ExecuteAsync(id);
        return (TaskDialog)model.Services.Dialogs.Current!;
    }

    private static void Close(MainViewModel model)
    {
        model.Services.Dialogs.Current!.Cancel();
        Ui.Settle();
    }
}
