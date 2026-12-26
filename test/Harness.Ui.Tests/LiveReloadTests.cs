using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Api;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Live reloads keep the user's place (TASK-0272): a reload diffs each list by key, so unchanged items keep their
/// view model (and their controls), changed ones are updated in place, and only what came or went is added or
/// removed. The three reported cases: Knowledge's list with a filter after sharing a memory, Architecture's
/// complexity group after a task is made from one of its findings, a blueprint's tasks when one is added or updated.
/// </summary>
public sealed class LiveReloadTests
{
    private const string Root = "/api/projects/prj_fixture";

    [Fact]
    public void AnInsertedItemLeavesTheOthersInPlace()
    {
        var list = new ObservableCollection<string>(["a", "b", "c"]);
        var changes = Record(list);

        Lists.Sync(list, ["a", "x", "b", "c"]);

        list.Should().Equal("a", "x", "b", "c");
        changes.Should().Equal((NotifyCollectionChangedAction.Add, 1));
    }

    [Fact]
    public void ARemovedItemGoesWithoutMovingTheOthers()
    {
        var list = new ObservableCollection<string>(["a", "b", "c", "d"]);
        var changes = Record(list);

        Lists.Sync(list, ["a", "c", "d"]);

        list.Should().Equal("a", "c", "d");
        changes.Should().Equal((NotifyCollectionChangedAction.Remove, 1));
    }

    [Fact]
    public void AChangedItemIsReplacedInItsPlaceAndAMovedOneMoved()
    {
        var list = new ObservableCollection<string>(["a", "b", "c"]);
        var changes = Record(list);

        Lists.Sync(list, ["a", "B", "c"]);
        Lists.Sync(list, ["c", "a", "B"]);

        list.Should().Equal("c", "a", "B");
        changes.Should().Equal((NotifyCollectionChangedAction.Replace, 1), (NotifyCollectionChangedAction.Move, 0));
    }

    [Fact]
    public void AKeyedSyncKeepsAndUpdatesTheItemsWhoseKeyStays()
    {
        var a = new Item("a", 1);
        var b = new Item("b", 2);
        var list = new ObservableCollection<Item>([a, b]);
        var changes = Record(list);

        Lists.Sync(
            list,
            [("a", 10), ("n", 3), ("b", 2)],
            d => d.Item1,
            i => i.Key,
            d => new Item(d.Item1, d.Item2),
            (i, d) => i.Value = d.Item2
        );

        list.Select(i => (i.Key, i.Value)).Should().Equal(("a", 10), ("n", 3), ("b", 2));
        list[0].Should().BeSameAs(a, "its key stayed: it is updated in place");
        list[2].Should().BeSameAs(b);
        changes.Should().Equal((NotifyCollectionChangedAction.Add, 1));

        Lists.Sync(
            list,
            [("b", 2)],
            d => d.Item1,
            i => i.Key,
            d => new Item(d.Item1, d.Item2),
            (i, d) => i.Value = d.Item2
        );
        list.Should().ContainSingle().Which.Should().BeSameAs(b);
    }

    [Fact]
    public Task SharingAMemoryWithAFilterKeepsTheListItsCardsAndItsScroll() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories?shared=removed"] = """{"memories":[]}""";
            api.Answers[Root + "/memories"] = Memories(sharedId: null);
            var (window, _, model) = await OpenKnowledgeAsync(api);
            var memories = Knowledge(model).Memories;
            // the filter: conventions hidden
            memories.Types.Single(t => t.Type == "convention").On = false;
            Ui.Settle();
            memories.Groups.Select(g => g.Type).Should().Equal("decision");
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "PageScroller");
            scroller.Offset = new Vector(0, 1200);
            Ui.Settle();
            var offset = scroller.Offset.Y;
            offset.Should().BeGreaterThan(0);
            var group = memories.Groups.Single();
            var cards = group.Cards.ToArray();
            var views = window
                .GetVisualDescendants()
                .OfType<MemoryCardView>()
                .Where(v => v.IsEffectivelyVisible)
                .ToArray();
            views.Should().NotBeEmpty();
            var shared = (MemoryCard)views[^1].DataContext!;
            shared.IsShared.Should().BeFalse();

            // Share with project: the server now says the memory is shared, and every section reloads
            api.Answers[Root + "/memories"] = Memories(sharedId: shared.Memory.Id);
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => shared.IsShared);
            Ui.Settle();

            memories.Groups.Should().ContainSingle().Which.Should().BeSameAs(group, "the filtered group is kept");
            SameInstances(cards, group.Cards);
            shared.ShareLabel.Should().Be("Withdraw from project", "the shared memory's card is updated in place");
            // the shared card shows one more mark, which may move what follows it by a pixel or two
            scroller.Offset.Y.Should().BeApproximately(offset, 4, "the list stays where it was");
            var after = window.GetVisualDescendants().OfType<MemoryCardView>().ToHashSet();
            views.Should().OnlyContain(v => after.Contains(v), "the cards in view keep their controls");
            memories.Types.Single(t => t.Type == "convention").On.Should().BeFalse("the filter stays");
            window.Close();
        });

    [Fact]
    public Task SharingAMemoryUnderNotSharedRemovesJustItsCardAndKeepsTheScroll() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories?shared=removed"] = """{"memories":[]}""";
            api.Answers[Root + "/memories"] = Memories([]);
            var (window, _, model) = await OpenKnowledgeAsync(api);
            var memories = Knowledge(model).Memories;
            memories.SharingChips.Single(c => c.Label == "Not shared").On = true;
            memories.Types.Single(t => t.Type == "convention").On = false;
            Ui.Settle();
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "PageScroller");
            scroller.Offset = new Vector(0, 1200);
            Ui.Settle();
            var offset = scroller.Offset.Y;
            offset.Should().BeGreaterThan(0);
            var group = memories.Groups.Single();
            var before = group.Cards.ToArray();
            var views = VisibleCards(window);
            var shared = (MemoryCard)views[^1].DataContext!;
            var others = views.Where(v => v.DataContext != shared).ToArray();

            api.Answers[Root + "/memories"] = Memories([shared.Memory.Id]);
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => !group.Cards.Contains(shared));
            Ui.Settle();

            memories.Groups.Should().ContainSingle().Which.Should().BeSameAs(group);
            group.Cards.Should().Equal(before.Where(c => c != shared), "just the shared memory's card went");
            scroller.Offset.Y.Should().BeApproximately(offset, 4, "the list stays where it was");
            var after = window.GetVisualDescendants().OfType<MemoryCardView>().ToHashSet();
            others.Should().OnlyContain(v => after.Contains(v));
            memories
                .SharingChips.Select(c => (c.Label, c.Count))
                .Should()
                .Equal(("All", 40), ("Not shared", 39), ("Shared", 1));
            memories.SharingChips.Single(c => c.Label == "Not shared").On.Should().BeTrue("the filter stays");
            window.Close();
        });

    [Fact]
    public Task WithdrawingAMemoryUnderSharedRemovesJustItsCardAndKeepsTheScroll() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories?shared=removed"] = """{"memories":[]}""";
            var everyDecision = Enumerable.Range(1, 40).Select(i => $"mem_{i:D4}").ToArray();
            api.Answers[Root + "/memories"] = Memories(everyDecision);
            var (window, _, model) = await OpenKnowledgeAsync(api);
            var memories = Knowledge(model).Memories;
            memories.SharingChips.Single(c => c.Label == "Shared").On = true;
            Ui.Settle();
            memories.Groups.Select(g => g.Type).Should().Equal("decision");
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "PageScroller");
            scroller.Offset = new Vector(0, 1200);
            Ui.Settle();
            var offset = scroller.Offset.Y;
            offset.Should().BeGreaterThan(0);
            var group = memories.Groups.Single();
            var before = group.Cards.ToArray();
            var views = VisibleCards(window);
            var withdrawn = (MemoryCard)views[^1].DataContext!;
            var others = views.Where(v => v.DataContext != withdrawn).ToArray();

            api.Answers[Root + "/memories"] = Memories(everyDecision.Where(id => id != withdrawn.Memory.Id));
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => !group.Cards.Contains(withdrawn));
            Ui.Settle();

            memories.Groups.Should().ContainSingle().Which.Should().BeSameAs(group);
            group.Cards.Should().Equal(before.Where(c => c != withdrawn));
            scroller.Offset.Y.Should().BeApproximately(offset, 4);
            var after = window.GetVisualDescendants().OfType<MemoryCardView>().ToHashSet();
            others.Should().OnlyContain(v => after.Contains(v));
            memories.SharingChips.Single(c => c.Label == "Shared").On.Should().BeTrue();
            window.Close();
        });

    private static MemoryCardView[] VisibleCards(Window window) =>
        [.. window.GetVisualDescendants().OfType<MemoryCardView>().Where(v => v.IsEffectivelyVisible)];

    [Fact]
    public Task MakingATaskFromAComplexFunctionLeavesItsGroupOpen() =>
        Ui.RunAsync(async () =>
        {
            var api = ArchitectureApi();
            var (window, model) = await OpenArchitectureAsync(api);
            var board = Architecture(model).Structure.Board;
            var cx = board.Groups.Single(g => g.Kind == "complexity");
            var expander = window
                .GetVisualDescendants()
                .OfType<Expander>()
                .Single(e => e.Name == "Group" && e.DataContext == cx);
            expander.IsExpanded = true;
            Ui.Settle();
            cx.IsOpen.Should().BeTrue();
            var rows = cx.Shown.ToArray();

            // Make a task… on Rules.Score: the server links the finding to the task, and every section reloads
            api.Answers[Root + "/structure"] = ArchitectureStructure.Replace(
                "\"key\":\"cx:2\",\"status\":\"same\"",
                "\"key\":\"cx:2\",\"status\":\"same\",\"mark\":{\"state\":\"task\",\"task_id\":\"ARCH-0002\"}",
                StringComparison.Ordinal
            );
            _ = board.TaskCommand.ExecuteAsync(rows[1]);
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog);
            await ((ConfirmDialog)model.Services.Dialogs.Current!).AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => cx.Shown[1].HasMark);
            Ui.Settle();

            board.Groups.Single(g => g.Kind == "complexity").Should().BeSameAs(cx, "the kind's group is kept");
            cx.IsOpen.Should().BeTrue("the group stays open");
            window.GetVisualDescendants().OfType<Expander>().Should().Contain(expander, "its control is kept");
            expander.IsExpanded.Should().BeTrue();
            cx.Shown[0].Should().BeSameAs(rows[0], "an unchanged finding keeps its row");
            cx.Shown[2].Should().BeSameAs(rows[2]);
            cx.Shown[1].MarkTag.Should().Be("task ARCH-0002");
            window.Close();
        });

    [Fact]
    public Task ABlueprintsTasksKeepTheirRowsWhenOneIsAddedOrUpdated() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var (window, model) = await OpenWorkAsync("tasks", api);
            var plan = Work(model).Plan;
            var group = plan.Groups.Single(g => g.Id == "BP-009");
            var rows = group.Rows.ToArray();
            rows.Select(r => r.Id).Should().Equal("TASK-0001", "TASK-0003");
            var controls = rows.Select(r => RowControl(window, r)).ToArray();

            // a task is added between the two
            var tasks = JsonNode.Parse(Fixtures.Tasks())!;
            tasks["tasks"]!
                .AsArray()
                .Insert(
                    1,
                    new JsonObject
                    {
                        ["id"] = "TASK-0010",
                        ["title"] = "Added one",
                        ["status"] = "ready",
                        ["priority"] = "medium",
                        ["type"] = "feature",
                        ["blueprint"] = "BP-009",
                    }
                );
            api.Answers[Root + "/tasks"] = tasks.ToJsonString();
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => group.Rows.Any(r => r.Id == "TASK-0010"));
            Ui.Settle();

            plan.Groups.Single(g => g.Id == "BP-009").Should().BeSameAs(group);
            group.Rows.Select(r => r.Id).Should().Equal("TASK-0001", "TASK-0010", "TASK-0003");
            group.Rows[0].Should().BeSameAs(rows[0], "the rows around the new one are kept");
            group.Rows[2].Should().BeSameAs(rows[1]);
            var visual = window.GetVisualDescendants().ToHashSet();
            controls.Should().OnlyContain(c => visual.Contains(c), "their controls are kept");

            // a task is updated
            var added = group.Rows[1];
            tasks["tasks"]![0]!["title"] = "Ready one, renamed";
            api.Answers[Root + "/tasks"] = tasks.ToJsonString();
            model.Services.Live.RefreshAll();
            await Ui.UntilAsync(() => group.Rows[0].Title == "Ready one, renamed");
            Ui.Settle();

            group.Rows.Select(r => r.Id).Should().Equal("TASK-0001", "TASK-0010", "TASK-0003");
            group.Rows[1].Should().BeSameAs(added, "the unchanged rows are kept");
            group.Rows[2].Should().BeSameAs(rows[1]);
            window.GetVisualDescendants().Should().Contain(controls[1]);
            window.Close();
        });

    [Fact]
    public Task AnArchitectureReloadKeepsEveryListsItems() =>
        Ui.RunAsync(async () =>
        {
            var (window, model) = await OpenArchitectureAsync(ArchitectureApi());
            var a = Architecture(model);
            IEnumerable[] Lists() =>
                [
                    a.Structure.Board.Groups,
                    .. a.Structure.Board.Groups.SelectMany(g => new IEnumerable[] { g.Shown, g.Chips }),
                    a.Complexity.Languages,
                    .. a.Complexity.Languages.Select(l => l.Top),
                    a.Sections,
                ];
            var before = Snapshot(Lists());

            await a.Structure.RefreshAsync(force: true);
            await a.Complexity.RefreshAsync(force: true);
            Ui.Settle();

            SameInstances(before, Snapshot(Lists()));
            window.Close();
        });

    [Fact]
    public Task AWorkReloadKeepsEveryListsItems() =>
        Ui.RunAsync(async () =>
        {
            var (window, model) = await OpenWorkAsync("blueprints", new FixtureApi());
            var work = Work(model);
            var plan = work.Plan;
            IEnumerable[] Lists() =>
                [
                    plan.Cards,
                    plan.Groups,
                    .. plan.Groups.Select(g => g.Rows),
                    plan.Targets,
                    plan.Parts,
                    plan.Stuck,
                    plan.BlueprintChoices,
                    work.Sections,
                    ((ProjectPage)model.Page!).Tabs,
                ];
            var before = Snapshot(Lists());

            await plan.RefreshAsync(force: true);
            model.Services.Live.RefreshAll();
            await plan.RefreshAsync(force: true);
            Ui.Settle();

            SameInstances(before, Snapshot(Lists()));
            window.Close();
        });

    [Fact]
    public Task AKnowledgeReloadKeepsEveryListsItems() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories?shared=removed"] = """{"memories":[]}""";
            var (window, _, model) = await OpenKnowledgeAsync(api);
            var memories = Knowledge(model).Memories;
            IEnumerable[] Lists() => [memories.Groups, .. memories.Groups.Select(g => g.Cards), memories.Scopes];
            var before = Snapshot(Lists());

            await memories.RefreshAsync(force: true);
            Ui.Settle();

            SameInstances(before, Snapshot(Lists()));
            window.Close();
        });

    [Fact]
    public Task AMachineReloadKeepsItsToolAndConnectionRows() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine");
            var page = model.Page.Should().BeOfType<MachinePage>().Subject;
            await Ui.UntilAsync(() => page.Tools.HasContent && page.Scm.HasContent);
            Ui.Settle();
            var before = Snapshot([page.Tools.Rows, page.Scm.Rows]);
            before.Should().NotBeEmpty();

            await page.Tools.RefreshAsync(force: true);
            await page.Scm.RefreshAsync(force: true);
            Ui.Settle();

            SameInstances(before, Snapshot([page.Tools.Rows, page.Scm.Rows]));
            window.Close();
        });

    [Fact]
    public void AnOwnWriteReloadsOnlyTheSectionsShowingWhatItChangedAndForcesOnlyTheWriter()
    {
        using var live = new LiveUpdates();
        var tasks = new FakeSection("p1", "tasks") { FormOpen = true };
        var knowledge = new FakeSection("p1", "knowledge") { FormOpen = true };
        var other = new FakeSection("p2", "tasks") { FormOpen = true };
        var writer = new FakeSection("p1") { FormOpen = true };
        var changes = new List<LiveChange>();
        live.Applied += (_, e) => changes.Add(e.Change);
        foreach (var section in new[] { tasks, knowledge, other, writer })
        {
            live.Register(section);
        }

        live.Refresh("p1", LiveKinds.Tasks, writer);

        tasks.Loads.Should().Equal([false], "it shows p1's tasks: reloaded, not forced");
        tasks.FormOpen.Should().BeTrue("a form open in another section stays open");
        knowledge.Loads.Should().BeEmpty("p1's knowledge did not change");
        knowledge.FormOpen.Should().BeTrue();
        other.Loads.Should().BeEmpty("p2 did not change");
        writer.Loads.Should().Equal([true], "the section that wrote reloads, forced, whatever its kinds");
        writer.FormOpen.Should().BeFalse();
        live.Refreshed.Should().Be(2);
        live.Applies.Should().Be(0, "nothing came from the server");
        var change = changes.Should().ContainSingle().Subject;
        change.All.Should().BeFalse("the shell's lists hear what changed, not everything");
        change.Kinds["p1"].Should().Equal("tasks");
    }

    [Fact]
    public Task MakingATaskFromAFindingLeavesTheSectionsShowingNeitherAlone() =>
        Ui.RunAsync(async () =>
        {
            var api = ArchitectureApi();
            var (window, model) = await OpenArchitectureAsync(api);
            var architecture = Architecture(model);
            var board = architecture.Structure.Board;
            var rows = board.Groups.Single(g => g.Kind == "complexity").Shown.ToArray();
            int Reads(string what) => api.Gets.Count(g => g == Root + "/" + what);
            var structure = Reads("structure");
            var complexity = Reads("complexity");
            var refreshed = model.Services.Live.Refreshed;

            api.Answers[Root + "/structure"] = ArchitectureStructure.Replace(
                "\"key\":\"cx:2\",\"status\":\"same\"",
                "\"key\":\"cx:2\",\"status\":\"same\",\"mark\":{\"state\":\"task\",\"task_id\":\"ARCH-0002\"}",
                StringComparison.Ordinal
            );
            _ = board.TaskCommand.ExecuteAsync(rows[1]);
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog);
            await ((ConfirmDialog)model.Services.Dialogs.Current!).AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => board.Groups.Single(g => g.Kind == "complexity").Shown[1].HasMark);
            Ui.Settle();

            await Ui.UntilAsync(() => !architecture.Complexity.Refreshing);
            Reads("structure").Should().Be(structure + 1, "the findings' section reloads once");
            Reads("complexity")
                .Should()
                .Be(complexity + 1, "the complexity's functions show their findings' tasks: it reloads once");
            (model.Services.Live.Refreshed - refreshed).Should().Be(2, "only the sections showing findings were due");
            window.Close();
        });

    [Fact]
    public Task TheServersChangeAfterAnOwnWriteKeepsEveryRowAndChangesNoList() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var (window, model) = await OpenWorkAsync("tasks", api, fastLive: true);
            await Ui.UntilAsync(() => model.Services.Live.IsConnected);
            var plan = Work(model).Plan;
            var tasks = JsonNode.Parse(Fixtures.Tasks())!;
            tasks["tasks"]!.AsArray().Single(t => (string?)t!["id"] == "TASK-0003")!["blueprint"] = null;
            api.Answers[Root + "/tasks"] = tasks.ToJsonString();

            // the page's own write: TASK-0003 leaves its blueprint, and the plan reloads
            await plan.MoveTaskAsync("TASK-0003", "—");
            await Ui.UntilAsync(() => plan.Groups.Any(g => g.Id == "—" && g.Rows.Any(r => r.Id == "TASK-0003")));
            Ui.Settle();
            IEnumerable[] Lists() => [plan.Groups, .. plan.Groups.Select(g => g.Rows), plan.Cards];
            var before = Snapshot(Lists());
            var changed = 0;
            foreach (var list in Lists().OfType<INotifyCollectionChanged>())
            {
                list.CollectionChanged += (_, _) => changed++;
            }
            var reads = api.Gets.Count(g => g == Root + "/tasks");

            // then the server reports the same write
            api.Change("""{"projects":["prj_fixture"],"kinds":{"prj_fixture":["tasks"]}}""");
            await Ui.UntilAsync(() => model.Services.Live.Applies is 1);
            await Ui.UntilAsync(() => api.Gets.Count(g => g == Root + "/tasks") > reads && !plan.Refreshing);
            Ui.Settle();

            SameInstances(before, Snapshot(Lists()));
            changed.Should().Be(0, "the data is the same, so no list adds, removes or replaces anything");
            plan.Dimmed.Should().BeFalse();
            window.Close();
        });

    private static List<(NotifyCollectionChangedAction, int)> Record<T>(ObservableCollection<T> list)
    {
        var changes = new List<(NotifyCollectionChangedAction, int)>();
        list.CollectionChanged += (_, e) =>
            changes.Add(
                (e.Action, e.Action is NotifyCollectionChangedAction.Remove ? e.OldStartingIndex : e.NewStartingIndex)
            );
        return changes;
    }

    private static object[] Snapshot(IEnumerable<IEnumerable> lists) => [.. lists.SelectMany(l => l.Cast<object>())];

    private static void SameInstances(IReadOnlyList<object> before, IEnumerable after)
    {
        var now = after.Cast<object>().ToArray();
        now.Should().HaveSameCount(before);
        for (var i = 0; i < before.Count; i++)
        {
            now[i].Should().BeSameAs(before[i], $"item {i} ({before[i]}) did not change, so the reload keeps it");
        }
    }

    private static Border RowControl(Window window, TaskRow row) =>
        window
            .GetVisualDescendants()
            .OfType<Border>()
            .First(b => b.Classes.Contains("drag-task") && ReferenceEquals(b.DataContext, row));

    private static string Memories(string? sharedId) => Memories(sharedId is null ? [] : [sharedId]);

    private static string Memories(IEnumerable<string> shared)
    {
        var sharedIds = shared.ToHashSet(StringComparer.Ordinal);
        var decisions = Enumerable
            .Range(1, 40)
            .Select(i =>
                $$"""{"id":"mem_{{i:D4}}","type":"decision","content":"Decision number {{i}}","scope":"project","source_type":"agent","source_ref":"TASK-0272","recorded_by":"test","created_at":"2026-11-13T09:00:00Z","shared":"{{(sharedIds.Contains($"mem_{i:D4}") ? "project" : "")}}"}"""
            );
        var conventions = Enumerable
            .Range(41, 5)
            .Select(i =>
                $$"""{"id":"mem_{{i:D4}}","type":"convention","content":"Convention number {{i}}","scope":"project","source_type":"agent","source_ref":"TASK-0272","recorded_by":"test","created_at":"2026-11-13T09:00:00Z","shared":""}"""
            );
        return $$"""{"memories":[{{string.Join(",", decisions.Concat(conventions))}}]}""";
    }

    private const string ArchitectureStructure = """
        {"known":true,"language":"dotnet","input":"solution at the repository root","workspaces":1,
         "architecture":{"language":"dotnet","noun":"project","solutions":[{"path":"Fixture.slnx","projects":[]}],"layers":1,
           "projects":[{"name":"Fixture.Core","path":"src/Fixture.Core/Fixture.Core.csproj","layer":0,"kind":"library","solutions":["Fixture.slnx"]}],
           "smells":[]},
         "findings":[
           {"kind":"complexity","level":"problem","title":"Rules.Grade has complexity 60","why":"Many paths.","fix":"Split it.","key":"cx:1","status":"new","evidence":["src/Fixture.Core/Rules.cs:5"],"basis":"fact"},
           {"kind":"complexity","level":"warn","title":"Rules.Score has complexity 25","why":"Many paths.","fix":"Split it.","key":"cx:2","status":"same"},
           {"kind":"complexity","level":"warn","title":"Program.Main has complexity 22","why":"Many paths.","fix":"Split it.","key":"cx:3","status":"same"},
           {"kind":"boundary","level":"warn","title":"Fixture.Core references Fixture.App","why":"A rule forbids it.","key":"b:1","status":"same"}],
         "snapshot":{"taken_at":"2026-11-13T09:00:00Z","added":1,"changed":0,"gone":0}}
        """;

    private const string Complexity = """
        {"languages":[{"language":"csharp","thresholds":{"note":11,"warn":21,"problem":51},"functions":3,"max":60,
           "bins":[{"from":1,"to":5,"count":2},{"from":6,"to":10,"count":0}],
           "top":[{"name":"Rules.Grade","path":"src/Fixture.Core/Rules.cs","line":5,"complexity":60},
                  {"name":"Rules.Score","path":"src/Fixture.Core/Rules.cs","line":40,"complexity":25}],
           "files":{"src/Fixture.Core/Rules.cs":60}}],"bin_width":5}
        """;

    internal static FixtureApi ArchitectureApi()
    {
        var api = new FixtureApi();
        api.Answers[Root + "/structure"] = ArchitectureStructure;
        api.Answers[Root + "/complexity"] = Complexity;
        api.Answers[Root + "/packages"] = """{"packages":{},"notes":[]}""";
        return api;
    }

    private static async Task<(Window Window, MainViewModel Model)> OpenArchitectureAsync(FixtureApi api)
    {
        var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/p/prj_fixture/architecture");
        await Ui.UntilAsync(() =>
            model.Page
                is ProjectPage
                {
                    Body: ArchitectureViewModel { Structure.HasContent: true, Complexity.HasContent: true }
                }
        );
        Ui.Settle();
        return (window, model);
    }

    private static async Task<(Window Window, MainViewModel Model)> OpenWorkAsync(
        string section,
        FixtureApi api,
        bool fastLive = false
    )
    {
        var (window, _, model) = await Ui.OpenMainAsync(
            1280,
            800,
            api: api,
            fastLive: fastLive,
            address: $"#/p/prj_fixture/work/{section}"
        );
        await Ui.UntilAsync(() =>
            model.Page is ProjectPage { Body: WorkViewModel { Plan.HasContent: true, Inbox.HasContent: true } }
        );
        Ui.Settle();
        return (window, model);
    }

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenKnowledgeAsync(FixtureApi api)
    {
        var opened = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/p/prj_fixture/knowledge");
        await Ui.UntilAsync(() =>
            opened.Model.Page
                is ProjectPage { Body: KnowledgeViewModel { Memories.HasContent: true, Inbox.HasContent: true } }
        );
        Ui.Settle();
        return opened;
    }

    private static ArchitectureViewModel Architecture(MainViewModel model) =>
        (ArchitectureViewModel)((ProjectPage)model.Page!).Body!;

    private static WorkViewModel Work(MainViewModel model) => (WorkViewModel)((ProjectPage)model.Page!).Body!;

    private static KnowledgeViewModel Knowledge(MainViewModel model) =>
        (KnowledgeViewModel)((ProjectPage)model.Page!).Body!;

    /// <summary>A section that counts its reloads and closes its form when forced, as app.js's forms went.</summary>
    private sealed class FakeSection(string? project, params string[] kinds) : ILiveSection
    {
        public string? ProjectId => project;
        public IReadOnlyList<string> Kinds => kinds;
        public bool FormOpen { get; set; }
        public List<bool> Loads { get; } = [];

        public Task RefreshAsync(bool force)
        {
            Loads.Add(force);
            FormOpen &= !force;
            return Task.CompletedTask;
        }
    }

    private sealed class Item(string key, int value)
    {
        public string Key { get; } = key;
        public int Value { get; set; } = value;
    }
}
