using System.Net;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The Avalonia Architecture against the fixture API: Structure (built on, summary, findings grouped by kind with
/// their levels, marks and triage), Layers (the graph, selection, the side panel with package marks and users),
/// Complexity (chart, most complex functions by level) and Change coupling (missing partners, hotspots), with each
/// write's request and the UI checks.
/// </summary>
public sealed class ArchitectureViewTests
{
    private const string Root = "/api/projects/prj_fixture";
    private const string Core = "src/Fixture.Core/Fixture.Core.csproj";
    private const string App = "src/Fixture.App/Fixture.App.csproj";

    private const string Structure = """
        {"known":true,"language":"dotnet","has_csharp":true,"input":"solution at the repository root","workspaces":1,
         "architecture":{"language":"dotnet","noun":"project","solutions":[{"path":"Fixture.slnx","projects":[]}],"layers":2,
           "projects":[
             {"name":"Fixture.App","path":"src/Fixture.App/Fixture.App.csproj","layer":1,"kind":"entry","references":["src/Fixture.Core/Fixture.Core.csproj"],"referenced_by":["test/Fixture.Tests/Fixture.Tests.csproj"],"solutions":["Fixture.slnx"]},
             {"name":"Fixture.Core","path":"src/Fixture.Core/Fixture.Core.csproj","layer":0,"kind":"library","package":"Fixture.Core","referenced_by":["src/Fixture.App/Fixture.App.csproj"],
              "packages":[{"name":"Newtonsoft.Json","version":"13.0.1"}],"solutions":["Fixture.slnx"]},
             {"name":"Fixture.Tests","path":"test/Fixture.Tests/Fixture.Tests.csproj","layer":2,"kind":"test","role":"test","references":["src/Fixture.App/Fixture.App.csproj"],"solutions":["Fixture.slnx"]}],
           "smells":[]},
         "package_users":{"Fixture.Core":[{"member_id":"prj_other","member":"other","project":"src/Other/Other.csproj"}]},
         "findings":[
           {"kind":"complexity","level":"problem","title":"Rules.Grade has complexity 60","why":"Many paths.","fix":"Split it.","key":"cx:1","status":"new","evidence":["src/Fixture.Core/Rules.cs:5"],"source":{"provider":"harness","tool":"internal/dotnet"},"basis":"fact"},
           {"kind":"complexity","level":"warn","title":"Rules.Score has complexity 25","why":"Many paths.","fix":"Split it.","key":"cx:2","status":"same"},
           {"kind":"complexity","level":"warn","title":"Program.Main has complexity 22","why":"Many paths.","fix":"Split it.","key":"cx:3","status":"same"},
           {"kind":"boundary","level":"warn","title":"Fixture.Core references Fixture.App","why":"A rule forbids it.","key":"b:1","status":"same",
            "rule":{"line":"Core must not reference App","type":"constraint","memory":"mem_1"}},
           {"kind":"unused","level":"info","title":"Fixture.App is used by nothing here","key":"u:1","status":"same","mark":{"state":"by_design","reason":"an entry point"}},
           {"kind":"cycle","level":"problem","title":"A circle that is gone","key":"c:1","status":"gone","mark":{"state":"task","task_id":"ARCH-0001"}}],
         "snapshot":{"taken_at":"2026-11-13T09:00:00Z","added":1,"changed":0,"gone":1}}
        """;

    private const string Marks = """
        {"packages":{"newtonsoft.json@13.0.1":{"version":"13.0.1","latest":"13.0.3",
          "vulnerabilities":[{"severity":"high","url":"https://github.com/advisories/x","versions":"< 13.0.2","fixed":"13.0.2"}]}},"notes":[]}
        """;

    private const string Coupling = """
        {"hotspots":[
           {"path":"src/Fixture.Core/Rules.cs","commits":8,"partners":[{"path":"src/Fixture.App/Program.cs","together":6,"share":0.75}]},
           {"path":"src/Fixture.App/Program.cs","commits":6},
           {"path":"src/Fixture.Core/Text.cs","commits":2}],
         "commits":10,"window_days":180,"errors":[],
         "changed":["src/Fixture.Core/Rules.cs"],
         "missing":[{"changed":"src/Fixture.Core/Rules.cs","partner":{"path":"src/Fixture.App/Program.cs","together":6,"share":0.75}}]}
        """;

    // the five most complex: one linked to a task, one with a finding and no task, the rest below the thresholds
    private const string Complexity = """
        {"languages":[{"language":"csharp","thresholds":{"note":11,"warn":21,"problem":51},"functions":8,"max":60,"more":true,
           "bins":[{"from":1,"to":5,"count":6},{"from":6,"to":10,"count":0}],
           "top":[{"name":"Rules.Grade","path":"src/Fixture.Core/Rules.cs","line":5,"complexity":60,
                   "finding":{"kind":"complexity","level":"problem","title":"Rules.Grade has cyclomatic complexity 60","key":"cx:1","status":"same","evidence":["src/Fixture.Core/Rules.cs:5 (Rules.Grade)"],
                              "mark":{"state":"task","task_id":"ARCH-0007","task_project":"prj_fixture"}}},
                  {"name":"Rules.Score","path":"src/Fixture.Core/Rules.cs","line":40,"complexity":25,
                   "finding":{"kind":"complexity","level":"warn","title":"Rules.Score has cyclomatic complexity 25","key":"cx:2","status":"same","evidence":["src/Fixture.Core/Rules.cs:40 (Rules.Score)"]}},
                  {"name":"Program.Main","path":"src/Fixture.App/Program.cs","line":5,"complexity":3},
                  {"name":"Text.Wrap","path":"src/Fixture.Core/Text.cs","line":9,"complexity":3},
                  {"name":"Text.Trim","path":"src/Fixture.Core/Text.cs","line":30,"complexity":2}],
           "files":{"src/Fixture.Core/Rules.cs":60,"src/Fixture.App/Program.cs":3,"src/Fixture.Core/Text.cs":12}}],"bin_width":5}
        """;

    // the next page: the last three functions
    private const string ComplexityMore = """
        {"languages":[{"language":"csharp","thresholds":{"note":11,"warn":21,"problem":51},"functions":8,"max":60,"more":false,
           "bins":[{"from":1,"to":5,"count":6},{"from":6,"to":10,"count":0}],
           "top":[{"name":"Text.Pad","path":"src/Fixture.Core/Text.cs","line":50,"complexity":2},
                  {"name":"Text.Join","path":"src/Fixture.Core/Text.cs","line":70,"complexity":1},
                  {"name":"Program.Run","path":"src/Fixture.App/Program.cs","line":12,"complexity":1}],
           "files":{}}],"bin_width":5}
        """;

    // side effects: a page of two members (more follow), the scopes with their counts and levels
    private const string SideEffects = """
        {"state":"partial","reason":"asked for 2 of 3 C# files; the rest wait for the next sync: the measuring was stopped",
         "askable":true,"source":"roslyn-backed-mcp find_type_mutations 5.5.0","measured_at":"2026-12-22T10:00:00Z","commit":"abc1234",
         "files":2,"total":3,"types":2,"cut":0,
         "scopes":[{"scope":"FieldWrite","members":2,"level":"off"},{"scope":"CollectionWrite","members":0,"level":"off"},{"scope":"IO","members":1,"level":"info"},
                   {"scope":"Network","members":1,"level":"warn"},{"scope":"Process","members":0,"level":"info"},{"scope":"Database","members":0,"level":"info"}],
         "members":3,
         "rows":[{"type":"Fixture.Core.Uploader","name":"Send","kind":"Method","path":"src/Fixture.Core/Uploader.cs","line":12,"scopes":["Network","FieldWrite"],"callers":3,"later":3,"level":"warn"},
                 {"type":"Fixture.Core.Store","name":"Save","kind":"Method","path":"src/Fixture.Core/Store.cs","line":43,"scopes":["IO"],"callers":1,"later":1,"level":"info"}],
         "more":true}
        """;

    private const string SideEffectsMore = """
        {"state":"partial","files":2,"total":3,"types":2,"scopes":[{"scope":"FieldWrite","members":2,"level":"off"},{"scope":"IO","members":1,"level":"info"},{"scope":"Network","members":1,"level":"warn"}],
         "members":3,
         "rows":[{"type":"Fixture.Core.Store","name":"Name","kind":"Property","path":"src/Fixture.Core/Store.cs","line":20,"scopes":["FieldWrite"],"callers":0,"later":0}],
         "more":false}
        """;

    private const string SideEffectsIo = """
        {"state":"partial","files":2,"total":3,"types":2,"scopes":[{"scope":"FieldWrite","members":2,"level":"off"},{"scope":"IO","members":1,"level":"info"},{"scope":"Network","members":1,"level":"warn"}],
         "members":1,
         "rows":[{"type":"Fixture.Core.Store","name":"Save","kind":"Method","path":"src/Fixture.Core/Store.cs","line":43,"scopes":["IO"],"callers":1,"later":1,"level":"info"}],
         "more":false}
        """;

    [Fact]
    public Task EvidenceOpensSnippetsAndComparisonsWithPartialFailures() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/snippet"] = """{"snippet":{"path":"src/A.cs","start":4,"lines":["one","two"]}}""";
            api.Answers[Root + "/snippet?B.cs"] = """{"snippet":null}""";
            var (window, _, model) = await OpenAsync("architecture", api);
            var finding = new FindingRow(
                new Harness.Ui.Api.Finding
                {
                    Kind = "duplicate",
                    Level = "warn",
                    Title = "Copies",
                    Evidence = ["src/A.cs:5", "src/B.cs:8", "src/C.cs:9"],
                },
                false
            );
            finding.CanCompare.Should().BeTrue();
            finding.CanCompareThree.Should().BeTrue();
            _ = model.CompareThreeEvidenceCommand.ExecuteAsync(finding);
            var dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() => dialog.Panes.Count == 3 && dialog.Panes.All(p => p.Text != "Loading…"));
            dialog.Panes.Select(p => p.Location).Should().Equal(finding.Finding.Evidence);
            dialog.Panes[0].Text.Should().Contain("    4  one");
            dialog.Panes[1].Text.Should().StartWith("Source unavailable:");
            dialog.Panes[2].Text.Should().Contain("one");
            api.GetsWithQuery.Count(x => x.StartsWith(Root + "/snippet?", StringComparison.Ordinal)).Should().Be(3);
            dialog.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            _ = model.CompareEvidenceCommand.ExecuteAsync(finding);
            dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() => dialog.Panes.Count == 2 && dialog.Panes.All(p => p.Text != "Loading…"));
            dialog.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            api.Answers[Root + "/snippet"] = """{"snippet":{}}""";
            _ = model.ShowEvidenceCommand.ExecuteAsync("missing.cs:3");
            dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() => dialog.Panes.Count == 1 && dialog.Panes[0].Text != "Loading…");
            dialog.Panes[0].Text.Should().Contain("No source lines available");
            dialog.Cancel();
            window.Close();
        });

    [Theory]
    [InlineData(390, false, 1)]
    [InlineData(390, true, 1)]
    [InlineData(390, false, 2)]
    [InlineData(390, true, 2)]
    [InlineData(390, false, 3)]
    [InlineData(390, true, 3)]
    [InlineData(1280, false, 1)]
    [InlineData(1280, true, 1)]
    [InlineData(1280, false, 2)]
    [InlineData(1280, true, 2)]
    [InlineData(1280, false, 3)]
    [InlineData(1280, true, 3)]
    public Task EvidenceComparisonUsesWideScrollableDialog(int width, bool dark, int count) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var line = new string('x', 500);
            var lines = new JsonArray(Enumerable.Range(0, 80).Select(_ => (JsonNode?)JsonValue.Create(line)).ToArray());
            api.Answers[Root + "/snippet"] = new JsonObject
            {
                ["snippet"] = new JsonObject
                {
                    ["path"] = "src/A.cs",
                    ["start"] = 1,
                    ["lines"] = lines,
                },
            }.ToJsonString();
            var (window, _, model) = await OpenAsync("architecture", api, width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var finding = new FindingRow(
                new Harness.Ui.Api.Finding
                {
                    Kind = "duplicate",
                    Level = "warn",
                    Title = "Copies",
                    Evidence = ["src/A.cs:1", "src/B.cs:1", "src/C.cs:1"],
                },
                false
            );
            if (count == 1)
            {
                _ = model.ShowEvidenceCommand.ExecuteAsync("src/A.cs:1");
            }
            else if (count == 2)
            {
                _ = model.CompareEvidenceCommand.ExecuteAsync(finding);
            }
            else
            {
                _ = model.CompareThreeEvidenceCommand.ExecuteAsync(finding);
            }
            var dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() => dialog.Panes.Count == count && dialog.Panes.All(p => p.Text != "Loading…"));
            Ui.Settle();
            var layer = window.GetVisualDescendants().OfType<DialogLayer>().Single();
            var frame = layer.FindControl<Border>("Dialog")!;
            frame.Bounds.Width.Should().BeApproximately(width - 32, 2);
            var panes = layer
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("inset") && b.DataContext is EvidencePane)
                .ToArray();
            panes.Should().HaveCount(count);
            var paneList = layer.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "EvidencePanes");
            foreach (var pane in panes)
            {
                pane.Bounds.Width.Should().BeApproximately(paneList.Bounds.Width / count - 12, 2);
                var source = pane.GetVisualDescendants()
                    .OfType<ScrollViewer>()
                    .Single(s => s.Classes.Contains("evidence-source"));
                source.Extent.Width.Should().BeGreaterThan(source.Viewport.Width);
                source.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text.Should().Contain(line);
            }
            var close = layer.FindControl<Button>("Accept")!;
            close.IsEffectivelyVisible.Should().BeTrue();
            close.IsFocused.Should().BeTrue();
            close.Classes.Should().Contain("evidence-close");
            close.CornerRadius.TopLeft.Should().BeGreaterThan(0);
            close.TryFindResource("Surface", close.ActualThemeVariant, out var surface).Should().BeTrue();
            close.Background.Should().Be(surface);
            var dialogScroll = layer.FindControl<ScrollViewer>("DialogScroll")!;
            dialogScroll.Extent.Height.Should().BeGreaterThan(dialogScroll.Viewport.Height);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            window.Close();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task ComplexityLocationOpensSourceFromTheView(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/snippet"] =
                """{"snippet":{"path":"src/Fixture.Core/Rules.cs","start":5,"lines":["return 1;"]}}""";
            var (window, _, model) = await OpenAsync("architecture/complexity", api, width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var button = window
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "src/Fixture.Core/Rules.cs:5");
            button.Command.Should().NotBeNull();
            button.Command.Execute(button.CommandParameter);
            var dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() =>
                dialog.Panes.Count == 1 && dialog.Panes[0].Text.Contains("return 1", StringComparison.Ordinal)
            );
            window
                .GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Should()
                .Contain(x => x.Text != null && x.Text.Contains("return 1", StringComparison.Ordinal));
            dialog.Cancel();
            window.Close();
        });

    [Fact]
    public Task FindingEvidenceOpensFromTheView() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/snippet"] =
                """{"snippet":{"path":"src/Fixture.Core/Rules.cs","start":5,"lines":["rule"]}}""";
            var (window, _, model) = await OpenAsync("architecture", api);
            window
                .GetVisualDescendants()
                .OfType<Expander>()
                .First(e => AutomationProperties.GetName(e) == "3 × functions with many paths through them")
                .IsExpanded = true;
            Ui.Settle();
            var evidence = window
                .GetVisualDescendants()
                .OfType<Expander>()
                .First(e => e.Header is string label && label == "Evidence (1)");
            evidence.IsExpanded = true;
            Ui.Settle();
            var button = evidence
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(b => AutomationProperties.GetName(b) == "src/Fixture.Core/Rules.cs:5");
            button.Command.Should().NotBeNull();
            button.Command.Execute(button.CommandParameter);
            var dialog = await DialogAsync<EvidenceDialog>(model);
            await Ui.UntilAsync(() =>
                dialog.Panes.Count == 1 && dialog.Panes[0].Text.Contains("rule", StringComparison.Ordinal)
            );
            dialog.Cancel();
            window.Close();
        });

    [Fact]
    public Task StructureShowsWhatItIsBuiltOnAndItsFindingsByKind() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (window, _, model) = await OpenAsync("architecture", api);
            var s = Architecture(model).Structure;
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var card = view.FindControl<Border>("BuiltOn")!;
            card.GetVisualDescendants().OfType<TextBlock>().Should().Contain(text => text.Name == "Summary");
            card.GetVisualDescendants()
                .OfType<Border>()
                .Should()
                .Contain(mark => mark.Classes.Contains("language-mark"));
            view.GetVisualDescendants().OfType<TextBlock>().Should().Contain(text => text.Text == "Smells");
            view.GetVisualDescendants().OfType<Border>().Should().Contain(border => border.Classes.Contains("smell"));

            Architecture(model).ShowsStructure.Should().BeTrue();
            s.Language.Should().Be("C#");
            s.Parts.Select(p => p.Name).Should().Equal(".NET");
            s.Summary.Should().Be("2 projects in 2 layers · 1 test projects");
            s.Detail.Should().Be("solution: Fixture.slnx · C# tools load: solution at the repository root");
            s.Board.SnapshotLine.Should()
                .StartWith("Since the last change (")
                .And.EndWith("): 1 new, 0 changed, 1 gone");
            s.Board.Groups.Select(g => (g.Kind, g.IsGroup)).Should().Equal(("complexity", true), ("boundary", false));
            var cx = s.Board.Groups[0];
            cx.Title.Should().Be("3 × functions with many paths through them");
            cx.FreshTag.Should().Be("1 new or changed");
            cx.HasSameFix.Should().BeTrue();
            cx.Summary.Should()
                .Be(
                    "hard to understand and test: bugs hide in the paths · worst: Rules.Grade, Rules.Score, Program.Main"
                );
            cx.Chips.Select(c => c.Label).Should().Equal("1 problems", "2 warnings");
            cx.Shown.Should().HaveCount(3);
            cx.Shown[0].HasFix.Should().BeFalse("the group says what could help once");
            cx.Shown[0].FoundBy.Should().Be("Found by harness, reading the files (internal/dotnet)");

            cx.Chips[1].On = false;
            cx.Shown.Select(r => r.Finding.Key).Should().Equal("cx:1");

            var boundary = s.Board.Groups[1].Shown.Single();
            boundary.RuleLine.Should().Be("Rule: Core must not reference App — constraint (mem_1)");
            (boundary.CanMark, boundary.CanTask, boundary.CanChangeKnowledge, boundary.CanUnmark)
                .Should()
                .Be((true, true, true, false));
            boundary.TaskLabel.Should().Be("Fix the code (task)…");

            s.Board.MarkedCount.Should().Be(1);
            s.Board.ShowMarked = true;
            s.Board.Groups.Select(g => g.Kind).Should().Equal("complexity", "boundary", "unused");
            var marked = s.Board.Groups[2].Shown.Single();
            (marked.MarkTag, marked.Quiet, marked.CanMark, marked.UnmarkLabel)
                .Should()
                .Be(("by design", true, false, "Take the mark back"));
            s.Board.Gone.Select(g => g.Key).Should().Equal("c:1");
        });

    [Fact]
    public Task FindingsAreMarkedByDesignMadeTasksAndUnmarked() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (_, _, model) = await OpenAsync("architecture", api);
            var s = Architecture(model).Structure;
            var boundary = s.Board.Groups[1].Shown.Single();

            _ = s.Board.MarkCommand.ExecuteAsync(boundary);
            var mark = await DialogAsync<FindingMarkDialog>(model);
            await mark.AcceptCommand.ExecuteAsync(null);
            model.Services.Dialogs.Current.Should().BeSameAs(mark, "the reason is required");
            mark.Reason = "kept on purpose";
            await mark.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    (Root + "/findings/mark", """{"key":"b:1","reason":"kept on purpose"}""", api.Posts[^1].Origin, "1")
                );

            _ = s.Board.TaskCommand.ExecuteAsync(boundary);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            await confirm.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => api.Posts.Count == 2);
            api.Posts[^1]
                .Should()
                .Be((Root + "/findings/task", """{"key":"b:1","project":""}""", api.Posts[^1].Origin, "1"));

            s.Board.ShowMarked = true;
            await s.Board.UnmarkCommand.ExecuteAsync(s.Board.Groups[2].Shown.Single());
            api.Posts[^1].Should().Be((Root + "/findings/unmark", """{"key":"u:1"}""", api.Posts[^1].Origin, "1"));
            await Ui.UntilAsync(() => model.Services.Toasts.Items.Any(t => t.Text == "Mark taken back"));
        });

    [Fact]
    public Task CycleFindingEvidenceIsOneLinkPerEntry() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var data = JsonNode.Parse(Structure)!.AsObject();
            data["findings"] = new JsonArray(
                new JsonObject
                {
                    ["kind"] = "cycle",
                    ["level"] = "problem",
                    ["title"] = "2 folders depend on each other in a circle: one, two",
                    ["key"] = "cycle:one|two",
                    ["status"] = "new",
                    ["evidence"] = new JsonArray("src/one/a.ts:1 (one → two)", "src/two/b.ts:1 (two → one)"),
                }
            );
            api.Answers[Root + "/structure"] = data.ToJsonString();
            var (window, _, model) = await OpenAsync("architecture", api);
            var row = Architecture(model).Structure.Board.Groups.Should().ContainSingle().Subject.Shown[0];
            row.EvidencePlaces.Should().Equal("src/one/a.ts:1 (one → two)", "src/two/b.ts:1 (two → one)");
            var evidence = window
                .GetVisualDescendants()
                .OfType<Expander>()
                .First(e => e.Header is string label && label == "Evidence (2)");
            evidence.IsExpanded = true;
            Ui.Settle();
            evidence
                .GetVisualDescendants()
                .OfType<Button>()
                .Select(b => AutomationProperties.GetName(b))
                .Where(name => name is not null && name.Contains(" → ", StringComparison.Ordinal))
                .Should()
                .Equal("src/one/a.ts:1 (one → two)", "src/two/b.ts:1 (two → one)");
            window.Close();
        });

    [Theory]
    [InlineData("src/a/x.ts:12 (src/a → src/b)", new[] { "src/a/x.ts:12 (src/a → src/b)" })]
    [InlineData("a.cs:1 → b.cs:2 (name)", new[] { "a.cs:1", "b.cs:2 (name)" })]
    [InlineData("@s/p/x.ts:3 (@s/p → @s/q) → y.ts:1", new[] { "@s/p/x.ts:3 (@s/p → @s/q)", "y.ts:1" })]
    [InlineData("a → b", new[] { "a", "b" })]
    public void EvidenceSplitsIntoPlacesOnlyOutsideParentheses(string entry, string[] places) =>
        EvidenceText.Split(entry).Should().Equal(places);

    [Fact]
    public Task DeadCodeFromTheProviderIsAGroupOfSmellsToMarkOrMakeATask() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var data = JsonNode.Parse(Structure)!.AsObject();
            static JsonObject Dead(string type, string member, int line) =>
                new()
                {
                    ["kind"] = "dead-code",
                    ["level"] = "info",
                    ["title"] = $"{type}.{member} is not used",
                    ["why"] = "Nothing in the solution references this method.",
                    ["fix"] = "Delete it, or use it where it was meant to be used.",
                    ["key"] = $"dead-code:src/Fixture.Core/{type}.cs#{type}.{member}",
                    ["status"] = "new",
                    ["project"] = Core,
                    ["evidence"] = new JsonArray($"src/Fixture.Core/{type}.cs:{line} ({type}.{member})"),
                    ["source"] = new JsonObject
                    {
                        ["provider"] = "roslyn-backed-mcp",
                        ["tool"] = "find_unused_symbols",
                    },
                    ["basis"] = "fact",
                };
            data["findings"] = new JsonArray(Dead("Rules", "Old", 9), Dead("Text", "Pad", 4), Dead("Text", "Trim", 12));
            api.Answers[Root + "/structure"] = data.ToJsonString();
            var (_, _, model) = await OpenAsync("architecture", api);
            var board = Architecture(model).Structure.Board;

            var group = board.Groups.Should().ContainSingle().Subject;
            group.Kind.Should().Be("dead-code");
            group.Title.Should().Be("3 × symbols nothing uses");
            group.Summary.Should().Be("code to read and keep that nothing calls · e.g. Rules.Old, Text.Pad, Text.Trim");
            var row = group.Shown[0];
            row.FoundBy.Should().Be("Found by roslyn-backed-mcp (find_unused_symbols)");
            row.EvidencePlaces.Should().Equal("src/Fixture.Core/Rules.cs:9 (Rules.Old)");
            (row.CanMark, row.CanTask, row.TaskLabel).Should().Be((true, true, "Make a task…"));

            _ = board.TaskCommand.ExecuteAsync(row);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            await confirm.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => api.Posts.Count == 1);
            api.Posts[^1].Path.Should().Be(Root + "/findings/task");
            api.Posts[^1].Body.Should().Be("""{"key":"dead-code:src/Fixture.Core/Rules.cs#Rules.Old","project":""}""");
        });

    [Fact]
    public Task WithoutAProjectStructureItSaysSo() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/structure"] = """{"known":false}""";
            var (_, _, model) = await OpenAsync("architecture", api);

            Architecture(model).Structure.Known.Should().BeFalse();
            Architecture(model).Structure.Board.Groups.Should().BeEmpty();
        });

    [Fact]
    public Task LayersDrawTheGraphAndTheSelectedUnitWithItsPackagesAndUsers() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (window, _, model) = await OpenAsync("architecture/layers", api);
            var s = Architecture(model).Structure;

            Architecture(model).ShowsLayers.Should().BeTrue();
            s.Rows.Select(r => (r.Label, string.Join(",", r.Nodes.Select(n => n.Label))))
                .Should()
                .Equal(("tests", "Tests"), ("layer 1", "App"), ("layer 0", "Core"));
            s.Rows.Select(row => row.Highlight).Should().Equal(true, false, true);
            s.Rows[2].Nodes[0].Badge.Should().Be("↗ 1");
            s.Edges.Should().Contain(new GraphEdge(App, Core));
            s.Big.Should().BeFalse();
            await Ui.UntilAsync(() =>
                api.GetsWithQuery.Any(g => g.StartsWith(Root + "/packages?packages=", StringComparison.Ordinal))
            );

            var graph = window.GetVisualDescendants().OfType<LayerGraph>().Single();
            graph.NodeFor(Core)!.Command.Should().BeNull();
            graph.Selected = Core;
            s.Selected.Should().Be(Core);
            s.Unit!.Name.Should().Be("Fixture.Core");
            s.UnitLine.Should().Be("library · layer 0");
            s.Publishes.Should().Be("publishes Fixture.Core");
            s.ReferencedBy.Select(r => r.Name).Should().Equal("App");
            s.Users.Should().Equal(new UserRow("other", "Other"));
            await Ui.UntilAsync(() => s.Packages.Single().HasVulnerable);
            var package = s.Packages.Single();
            package.Newer.Should().Be("Newer stable version 13.0.3 available (you use 13.0.1)");
            package
                .Vulnerable.Should()
                .Be(
                    "Known high vulnerability in 13.0.1: https://github.com/advisories/x (affects < 13.0.2); fixed in 13.0.2"
                );
            package.Severe.Should().BeTrue();
            Ui.Settle();
            graph.NodeFor(Core)!.Classes.Should().Contain("sel");
            graph.NodeFor(App)!.Classes.Should().Contain("rel-in");
            graph.NodeFor("test/Fixture.Tests/Fixture.Tests.csproj")!.Classes.Should().Contain("dim");

            s.PickCommand.Execute(s.ReferencedBy[0]);
            s.Unit.Name.Should().Be("Fixture.App");
            graph.Selected.Should().Be(App);
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task LayersUseAlternatingBandsAndRoleOutlinesInBothThemes(int width) =>
        Ui.RunAsync(() =>
        {
            var roles = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["model"] = "CFact",
                ["base"] = "CFact",
                ["data"] = "CConstraint",
                ["logic"] = "CDecision",
                ["feature"] = "CDecision",
                ["api"] = "CConvention",
                ["page"] = "CConvention",
                ["test"] = "CWarning",
                ["hooks"] = "COpenQuestion",
                ["ui"] = "CGoal",
            };
            var graph = new LayerGraph
            {
                Rows =
                [
                    new GraphRow(
                        "first",
                        [
                            .. roles.Keys.Select(role => new GraphNode(
                                role,
                                role,
                                Meta: role == "model" ? "type" : null,
                                Role: role
                            )),
                        ],
                        true
                    ),
                    new GraphRow("second", [new GraphNode("other", "other")]),
                    new GraphRow("third", [new GraphNode("last", "last")], true),
                ],
                Edges = [new GraphEdge("other", "last")],
            };
            var window = Ui.Show(graph, width, 800);
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                graph.Selected = null;
                Ui.Settle();
                var bands = graph
                    .Children.OfType<Border>()
                    .Where(band => band.Classes.Contains("layer-band"))
                    .ToArray();
                bands.Should().HaveCount(2);
                graph
                    .Children.OfType<TextBlock>()
                    .First(label => label.Text == "first")
                    .Margin.Left.Should()
                    .BeGreaterThan(0);
                var first = graph.NodeFor("model")!;
                var second = graph.NodeFor("base")!;
                first.Bounds.Height.Should().Be(second.Bounds.Height);
                var meta = ((StackPanel)Frame(first).Child!).Children.OfType<StackPanel>().Single();
                meta.Children.OfType<TextBlock>().Single().Classes.Should().Contain("muted");
                var row = roles
                    .Keys.Select(role => graph.NodeFor(role)!)
                    .Where(node => Math.Abs(node.Bounds.Y - first.Bounds.Y) < 0.1)
                    .ToArray();
                var left = row.Min(node => node.Bounds.Left);
                var right = row.Max(node => node.Bounds.Right);
                (left - LayerGraph.LabelWidth).Should().BeApproximately(graph.Bounds.Width - right, 1);
                // style.css .anode: one 1 px Border line, its role's colour as its 3 px left edge (Axis without a role);
                // the button itself draws no border of its own
                object? Token(string key) =>
                    graph.TryFindResource(key, theme, out var value) ? value : throw new InvalidOperationException(key);
                var neutral = Token("Border");
                first.BorderThickness.Should().Be(new Thickness(0));
                Frame(first).Edge.Should().Be(neutral);
                Frame(first).Ring.Should().BeNull();
                Frame(first).Background.Should().Be(Token("Surface"));
                Frame(graph.NodeFor("other")!)
                    .Stripe.Should()
                    .Be(Token("Axis"), "a node without a role has the grey edge");
                graph.TryFindResource("Surface2", theme, out var background).Should().BeTrue();
                bands.Should().OnlyContain(band => band.Background == background);
                foreach (var (role, token) in roles)
                {
                    Frame(graph.NodeFor(role)!).Stripe.Should().Be(Token(token));
                    Frame(graph.NodeFor(role)!).Edge.Should().Be(neutral);
                }
                // drawn: the left edge is the role's colour from the node's very edge, the inside its Surface
                using (var frame = window.CaptureRenderedFrame()!)
                {
                    var test = graph.NodeFor("test")!;
                    var at = test.TranslatePoint(default, window)!.Value;
                    var middle = (int)(at.Y + (test.Bounds.Height / 2));
                    Ui.Pixel(frame, (int)at.X, middle).Should().Be(((ISolidColorBrush)Token("CWarning")!).Color);
                    Ui.Pixel(frame, (int)at.X + 2, middle).Should().Be(((ISolidColorBrush)Token("CWarning")!).Color);
                    Ui.Pixel(frame, (int)at.X + 5, middle).Should().Be(((ISolidColorBrush)Token("Surface")!).Color);
                }
                // the selected node outlined all round in Ink with a 1 px ring; what it references Accent, what references it
                // Gold (style.css .sel/.rel-out/.rel-in come after the role rules); the rest faded
                graph.Selected = "other";
                Ui.Settle();
                Frame(graph.NodeFor("other")!).Edge.Should().Be(Token("Ink"));
                Frame(graph.NodeFor("other")!).Stripe.Should().Be(Token("Ink"));
                Frame(graph.NodeFor("other")!).Ring.Should().Be(Token("Ink"));
                Frame(graph.NodeFor("last")!).Edge.Should().Be(Token("Accent"));
                Frame(graph.NodeFor("last")!).Stripe.Should().Be(Token("Accent"));
                graph.NodeFor("model")!.Opacity.Should().Be(0.4);
                graph.Selected = "last";
                Ui.Settle();
                Frame(graph.NodeFor("other")!).Edge.Should().Be(Token("Gold"));
                Frame(graph.NodeFor("other")!).Stripe.Should().Be(Token("Gold"));
                Frame(graph.NodeFor("last")!).Ring.Should().Be(Token("Ink"));
                graph.Selected = null;
                Ui.Settle();
                Frame(graph.NodeFor("other")!).Ring.Should().BeNull();
                graph.NodeFor("model")!.Opacity.Should().Be(1);
                // hovering outlines it in Accent; a role keeps its edge (style.css .anode:hover comes before the roles)
                Point Centre(Button node) =>
                    node.TranslatePoint(new Point(node.Bounds.Width / 2, node.Bounds.Height / 2), window)!.Value;
                window.MouseMove(Centre(graph.NodeFor("test")!));
                Ui.Settle();
                Frame(graph.NodeFor("test")!).Edge.Should().Be(Token("Accent"));
                Frame(graph.NodeFor("test")!).Stripe.Should().Be(Token("CWarning"));
                window.MouseMove(Centre(graph.NodeFor("other")!));
                Ui.Settle();
                Frame(graph.NodeFor("other")!).Stripe.Should().Be(Token("Accent"));
                window.MouseMove(new Point(1, 1));
                Ui.Settle();
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            return Task.CompletedTask;
        });

    private static NodeFrame Frame(Button node) => (NodeFrame)node.Content!;

    [Theory]
    [InlineData(
        "folder",
        "Dart: the folders below lib, each section or feature a unit of its own; references are imports and exports (package: and relative), a part file counts as its library."
    )]
    [InlineData(
        "package",
        "Dart packages of this repository; references are their dependencies on each other and imports of them."
    )]
    public Task ADartProjectIsNamedWithItsUnitsImportsAndPackages(string noun, string detail) =>
        Ui.RunAsync(async () =>
        {
            var data = JsonNode.Parse(Structure)!;
            data["language"] = "dart";
            data["architecture"]!["language"] = "dart";
            data["architecture"]!["noun"] = noun;
            data["architecture"]!["projects"] = JsonNode.Parse(
                """
                [{"name":"lib","path":"lib","layer":1,"kind":"entry","references":["lib/widgets"],"build_order":["packages/lints/pubspec.yaml"],
                  "packages":[{"name":"dio","version":"^5.4.0"}]},
                 {"name":"widgets","path":"lib/widgets","layer":0,"kind":"library","role":"ui","referenced_by":["lib"]},
                 {"name":"lints","path":"packages/lints/pubspec.yaml","layer":0,"kind":"library","build_order_by":["lib"]}]
                """
            );
            var api = Api();
            api.Answers[Root + "/structure"] = data.ToJsonString();
            api.Answers[Root + "/stack"] = """{"stack":{"language":"Dart","frameworks":[],"badge":"Dart"},"uses":[]}""";
            var (window, _, model) = await OpenAsync("architecture/layers", api);
            var s = Architecture(model).Structure;

            (s.Language, s.LanguageMark).Should().Be(("Dart", "D"));
            s.Summary.Should().Be($"3 {noun}s in 2 layers");
            s.Detail.Should().Be(detail);
            s.LayersHint.Should().Contain("s by what they import: layer 0 imports no other " + noun);
            s.SideHint.Should().EndWith("; a dashed one to a package only its tests and tools use.");
            s.MatrixHint.Should().Contain("hollow marks are dev dependencies");
            s.Selected = "lib";
            Ui.Settle();
            (s.RefWord, s.RefByWord, s.PackagesHead).Should().Be(("Imports", "Imported by", "pub packages (1)"));
            s.InNoSolution.Should().BeFalse();
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            view.GetVisualDescendants().OfType<TextBlock>().Should().Contain(text => text.Text == "Dev dependencies");
            view.FindControl<LayerMatrix>("Matrix")!.DashedWord.Should().Be("only needs for development");
            window.Close();
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task LargeLayerGraphsSwitchToAnAccessibleDependencyMatrix(int width) =>
        Ui.RunAsync(async () =>
        {
            var data = JsonNode.Parse(Structure)!;
            var projects = data["architecture"]!["projects"]!.AsArray();
            projects.Clear();
            for (var i = 0; i < 25; i++)
            {
                var project = new JsonObject
                {
                    ["name"] = $"Project{i:00}",
                    ["path"] = $"src/Project{i:00}.csproj",
                    ["layer"] = i is 0 ? 1 : 0,
                    ["kind"] = "library",
                };
                if (i is 0)
                {
                    project["references"] = new JsonArray("src/Project01.csproj");
                    project["build_order"] = new JsonArray("src/Project02.csproj");
                }
                if (i is 1)
                {
                    project["references"] = new JsonArray("src/Project00.csproj");
                }
                projects.Add(project);
            }
            var api = Api();
            api.Answers[Root + "/structure"] = data.ToJsonString();
            var (window, _, model) = await OpenAsync("architecture/layers", api, width, 1000);
            var structure = Architecture(model).Structure;
            structure.Big.Should().BeTrue();
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var toggle = view.FindControl<Button>("MatrixSwitch")!;
            var map = view.FindControl<Button>("MapSwitch")!;
            toggle.IsVisible.Should().BeTrue();
            var graph = view.FindControl<LayerGraph>("Graph")!;
            var matrix = view.FindControl<LayerMatrix>("Matrix")!;
            toggle.Command!.Execute(null);
            Ui.Settle();
            matrix.IsEffectivelyVisible.Should().BeTrue();
            graph.IsEffectivelyVisible.Should().BeFalse();
            var marks = matrix.Children.OfType<Button>().Where(button => button.Tag is GraphEdge).ToArray();
            var guides = matrix.Guides();
            guides.Should().HaveCount(3);
            guides
                .Should()
                .ContainSingle(line => line.Dashed && line.Start.X < line.End.X && line.Start.Y < line.End.Y);
            guides.Should().ContainSingle(line => !line.Dashed && Math.Abs(line.Start.X - line.End.X) < 0.1);
            guides.Should().ContainSingle(line => !line.Dashed && Math.Abs(line.Start.Y - line.End.Y) < 0.1);
            marks.Should().HaveCount(3);
            marks
                .Select(AutomationProperties.GetName)
                .Should()
                .Contain(name => name.Contains("references", StringComparison.Ordinal));
            marks
                .Select(AutomationProperties.GetName)
                .Should()
                .Contain(name => name.Contains("builds first", StringComparison.Ordinal));
            marks.Should().ContainSingle(button => button.Classes.Contains("back"));
            ((Border)marks.Single(button => ((GraphEdge)button.Tag!).Dashed).Content!)
                .Classes.Should()
                .Contain("build");
            matrix
                .Children.OfType<TextBlock>()
                .Where(text => text.Classes.Contains("matrix-group"))
                .Select(text => text.Text)
                .Should()
                .Equal("L1", "L0");
            var row = matrix
                .Children.OfType<Button>()
                .First(button =>
                    button.Classes.Contains("matrix-row") && (string?)button.Tag == "src/Project00.csproj"
                );
            row.Focus().Should().BeTrue();
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            structure.Selected.Should().Be("src/Project00.csproj");
            structure.Unit!.Name.Should().Be("Project00");
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                UiChecks.Check(window).Should().BeEmpty($"the matrix should fit and remain readable in {theme}");
            }
            map.Command!.Execute(null);
            Ui.Settle();
            graph.Selected.Should().Be("src/Project00.csproj");
            graph.IsEffectivelyVisible.Should().BeTrue();
            if (width == 390)
            {
                toggle.Command.Execute(null);
                Ui.Settle();
                matrix
                    .GetVisualAncestors()
                    .OfType<ScrollViewer>()
                    .Should()
                    .Contain(viewer => viewer.Extent.Width > viewer.Viewport.Width);
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        });

    [Fact]
    public Task PackageIndicatorsExposeDetailsWithoutInlineStatusText() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("architecture/layers", Api());
            var structure = Architecture(model).Structure;
            structure.Selected = Core;
            await Ui.UntilAsync(() => structure.Packages.Any(package => package.HasVulnerable));
            structure.Packages.Clear();
            structure.Packages.Add(new PackageRow("Current", "1", null, null, false));
            structure.Packages.Add(new PackageRow("Older", "1", "Newer version 2", null, false));
            structure.Packages.Add(new PackageRow("Unsafe", "1", null, "Known high vulnerability", true));
            structure.Packages.Add(new PackageRow("Both", "1", "Newer version 2", "Known low vulnerability", false));
            Ui.Settle();
            var list = window
                .GetVisualDescendants()
                .OfType<ItemsControl>()
                .Single(control => control.Name is "Packages");
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                var buttons = list.GetVisualDescendants()
                    .OfType<Button>()
                    .Where(button => button.Classes.Contains("package-up") || button.Classes.Contains("package-vuln"))
                    .ToArray();
                foreach (var row in structure.Packages)
                {
                    var rowButtons = buttons.Where(button => ReferenceEquals(button.DataContext, row)).ToArray();
                    rowButtons
                        .Single(button => button.Classes.Contains("package-up"))
                        .IsVisible.Should()
                        .Be(row.HasNewer);
                    rowButtons
                        .Single(button => button.Classes.Contains("package-vuln"))
                        .IsVisible.Should()
                        .Be(row.HasVulnerable);
                    foreach (var button in rowButtons.Where(button => button.IsVisible))
                    {
                        var detail = button.Classes.Contains("package-up") ? row.NewerLabel : row.VulnerableLabel;
                        ToolTip.GetTip(button).Should().Be(detail);
                        AutomationProperties.GetName(button).Should().Be(detail);
                        button.Focusable.Should().BeTrue();
                        var token = (button.Classes.Contains("package-up"), row.Severe) switch
                        {
                            (true, _) => "Accent",
                            (false, true) => "Critical",
                            _ => "Warning",
                        };
                        button.TryFindResource(token, theme, out var color).Should().BeTrue();
                        button.Foreground.Should().Be(color);
                        var flyout = button.Flyout.Should().BeOfType<Flyout>().Subject;
                        flyout.ShowAt(button);
                        Ui.Settle();
                        ((TextBlock)flyout.Content!).Text.Should().Be(detail);
                        flyout.Hide();
                    }
                }
                list.GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Where(text => text.IsEffectivelyVisible)
                    .Should()
                    .NotContain(text =>
                        text.Text == "Newer version 2"
                        || text.Text == "Known high vulnerability"
                        || text.Text == "Known low vulnerability"
                    );
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        });

    [Fact]
    public void ComplexityChartExtendsSparseBinsPastTheProblemThreshold()
    {
        ComplexityBar[] sparse = [new(1, 5, 3)];
        var shown = ComplexityChart.DisplayBins(sparse, 5, 51);
        shown.Should().HaveCount(13);
        shown[^1].To.Should().BeGreaterThanOrEqualTo(62);
        shown.Sum(bin => bin.Count).Should().Be(3);
        shown.Skip(1).Should().OnlyContain(bin => bin.Count == 0);
        var high = Enumerable.Range(0, 15).Select(i => new ComplexityBar(i * 5 + 1, (i + 1) * 5, i)).ToArray();
        ComplexityChart.DisplayBins(high, 5, 51).Should().Equal(high);
        ComplexityChart.DisplayBins([], 10, 20)[^1].To.Should().BeGreaterThanOrEqualTo(24);
    }

    [Fact]
    public Task ComplexityShowsEachLanguageAndItsMostComplexFunctions() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("architecture/complexity", Api(complexity: false));
            var languages = Architecture(model).Complexity.Languages;

            Architecture(model).ShowsComplexity.Should().BeTrue();
            var cs = languages.Single();
            (cs.Title, cs.Line).Should().Be(("C#", "2 functions, the most complex at 15"));
            cs.Bars.Select(b => b.Count).Should().Equal(1, 0, 1);
            cs.Top.Select(t => (t.Function.Name, t.Level))
                .Should()
                .Equal(("Rules.Grade", "info"), ("Program.Main", "low"));
            cs.Chips.Select(c => c.Label).Should().Equal("1 notes", "1 below the thresholds");
            cs.Top.Select(t => (t.CanTask, t.HasTask)).Should().Equal((true, false), (false, false));
            cs.More.Should().BeFalse("both functions are shown");
            cs.Chips[1].On = false;
            cs.Top.Select(t => t.Function.Name).Should().Equal("Rules.Grade");
        });

    [Fact]
    public Task ComplexityListsDartFunctionsUnderTheirLanguage() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/complexity"] = Complexity
                .Replace("\"language\":\"csharp\"", "\"language\":\"dart\"", StringComparison.Ordinal)
                .Replace("Rules.Grade", "CartPage.build", StringComparison.Ordinal);
            var (window, _, model) = await OpenAsync("architecture/complexity", api);

            var dart = Architecture(model).Complexity.Languages.Should().ContainSingle().Subject;
            dart.Title.Should().Be("Dart");
            dart.Top[0].Function.Name.Should().Be("CartPage.build");
            window.Close();
        });

    [Fact]
    public Task ComplexityRowsShowTheirFindingsTasksAndOfferToMakeOne() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (window, _, model) = await OpenAsync("architecture/complexity", api);
            var section = Architecture(model).Complexity;
            var cs = section.Languages.Single();
            var rows = cs.Top.ToArray();
            rows.Select(r => (r.Function.Name, r.TaskId, r.CanTask, r.CanUnlink))
                .Should()
                .Equal(
                    ("Rules.Grade", "ARCH-0007", false, true),
                    ("Rules.Score", null, true, false),
                    ("Program.Main", null, false, false),
                    ("Text.Wrap", null, false, false),
                    ("Text.Trim", null, false, false)
                );
            rows[2].Finding.Should().BeNull("below the thresholds a function has no finding");
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            Button[] Visible(string name) =>
                [.. view.GetVisualDescendants().OfType<Button>().Where(b => b.Name == name && b.IsEffectivelyVisible)];
            Visible("CxTask").Select(b => AutomationProperties.GetName(b)).Should().Equal("Open task ARCH-0007");
            Visible("CxMakeTask").Should().ContainSingle().Which.DataContext.Should().BeSameAs(rows[1]);
            Visible("CxUnlink").Should().ContainSingle().Which.DataContext.Should().BeSameAs(rows[0]);

            // the task id opens the task's dialog
            var open = Visible("CxTask").Single();
            open.Command!.Execute(open.CommandParameter);
            var dialog = await DialogAsync<TaskDialog>(model);
            (dialog.Title, dialog.Sub).Should().Be(("ARCH-0007", "Rules.Grade"));
            dialog.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);

            // Make a task… on Rules.Score: the finding's task action, as Smells posts it; the row then shows the task
            api.Answers[Root + "/complexity"] = Complexity.Replace(
                "\"key\":\"cx:2\",\"status\":\"same\",",
                "\"key\":\"cx:2\",\"status\":\"same\",\"mark\":{\"state\":\"task\",\"task_id\":\"ARCH-0008\"},",
                StringComparison.Ordinal
            );
            var structureReads = api.Gets.Count(g => g == Root + "/structure");
            var make = Visible("CxMakeTask").Single();
            make.Command!.Execute(make.CommandParameter);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            await confirm.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => cs.Top[1].HasTask);
            Ui.Settle();
            var post = api.Posts.Should().ContainSingle(p => p.Path == Root + "/findings/task").Subject;
            post.Body.Should().Contain("\"key\":\"cx:2\"");
            cs.Top[1].TaskId.Should().Be("ARCH-0008");
            cs.Top[1].CanTask.Should().BeFalse();
            cs.Top[0].Should().BeSameAs(rows[0], "an unchanged row is kept");
            section.Languages.Single().Should().BeSameAs(cs);
            await Ui.UntilAsync(() => api.Gets.Count(g => g == Root + "/structure") > structureReads);
            Visible("CxTask")
                .Select(b => AutomationProperties.GetName(b))
                .Should()
                .Equal("Open task ARCH-0007", "Open task ARCH-0008");
            Visible("CxMakeTask").Should().BeEmpty();
            window.Close();
        });

    [Fact]
    public Task ComplexityLoadsFiveMoreFunctionsAndKeepsThemAcrossAReload() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/complexity?offset=5&limit=5"] = ComplexityMore;
            var (window, _, model) = await OpenAsync("architecture/complexity", api);
            var section = Architecture(model).Complexity;
            var cs = section.Languages.Single();
            cs.Top.Should().HaveCount(5, "the first view shows five");
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var more = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CxLoadMore");
            more.IsEffectivelyVisible.Should().BeTrue();
            AutomationProperties.GetName(more).Should().Be("Load 5 more C# functions");
            cs.Chips[1].On = false; // hide the warnings
            var shown = cs.Top.ToArray();

            more.Command!.Execute(more.CommandParameter);
            await Ui.UntilAsync(() => cs.Loaded == 8);
            Ui.Settle();
            api.GetsWithQuery.Should().Contain(Root + "/complexity?language=csharp&offset=5&limit=5");
            cs.Top.Select(t => t.Function.Name)
                .Should()
                .Equal("Rules.Grade", "Program.Main", "Text.Wrap", "Text.Trim", "Text.Pad", "Text.Join", "Program.Run");
            cs.Top.Take(4).Should().Equal(shown, "the loaded rows stay");
            cs.Chips.Select(c => (c.Label, c.On))
                .Should()
                .Equal(("1 problems", true), ("1 warnings", false), ("6 below the thresholds", true));
            cs.More.Should().BeFalse();
            more.IsEffectivelyVisible.Should().BeFalse("every function is shown");

            // a live reload asks as many functions again: the rows, chips and tasks stay
            var all = JsonNode.Parse(Complexity)!;
            var language = all["languages"]![0]!;
            language["more"] = false;
            foreach (var next in JsonNode.Parse(ComplexityMore)!["languages"]![0]!["top"]!.AsArray())
            {
                language["top"]!.AsArray().Add(next!.DeepClone());
            }
            api.Answers[Root + "/complexity?offset=0&limit=8"] = all.ToJsonString();
            var rows = cs.Top.ToArray();
            var chips = cs.Chips.ToArray();
            await section.RefreshAsync(force: true);
            Ui.Settle();
            api.GetsWithQuery.Should().Contain(Root + "/complexity?language=csharp&offset=0&limit=8");
            section.Languages.Single().Should().BeSameAs(cs);
            cs.Loaded.Should().Be(8);
            cs.Top.Should().Equal(rows);
            for (var i = 0; i < rows.Length; i++)
            {
                cs.Top[i].Should().BeSameAs(rows[i], "an unchanged row keeps its instance");
            }
            cs.Chips.Should().Equal(chips);
            cs.Chips[1].On.Should().BeFalse("a hidden level stays hidden");
            cs.Top[0].TaskId.Should().Be("ARCH-0007");
            window.Close();
        });

    [Fact]
    public Task ChangeCouplingLoadsOnlyOnceShownWithMissingPartnersAndHotspots() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (_, _, model) = await OpenAsync("architecture", api);
            api.UiGets.Should().NotContain(Root + "/coupling");

            model.Navigate("#/p/prj_fixture/architecture/coupling");
            await Ui.UntilAsync(() => Architecture(model).ShowsCoupling);
            var c = Architecture(model).Coupling;
            await Ui.UntilAsync(() => c.HasContent);

            api.UiGets.Should().Contain(Root + "/coupling");
            c.MissingHead.Should()
                .Be("Your uncommitted change leaves out 1 file that usually change with it (a reminder, not a rule)");
            c.Missing.Should()
                .Equal(
                    "src/Fixture.App/Program.cs usually changes with src/Fixture.Core/Rules.cs (6 commits together, 75% of its commits)"
                );
            c.Rows.Select(r => (r.Name, r.ComplexityText, r.Level))
                .Should()
                .Equal(("Rules.cs", "60", "problem"), ("Program.cs", "3", "low"), ("Text.cs", "12", "info"));
            c.Rows[0].Partners.Select(partner => partner.Label).Should().Equal("Program.cs 75%");
            c.Rows[0].Partners[0].Detail.Should().Contain("src/Fixture.App/Program.cs: 6 commits together");
            c.HasChart.Should().BeTrue();
            c.Points.Where(p => p.Named).Select(p => p.Name).Should().Contain("Rules.cs");
        });

    [Fact]
    public Task SideEffectsLoadOnlyOnceShownAndFollowLiveUpdates() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (window, _, model) = await OpenAsync("architecture", api);
            api.GetsWithQuery.Should().NotContain(g => g.StartsWith(Root + "/side-effects", StringComparison.Ordinal));
            Architecture(model).Sections.Select(s => s.Label).Should().Contain("Side effects");

            model.Navigate("#/p/prj_fixture/architecture/side-effects");
            await Ui.UntilAsync(() =>
                Architecture(model).ShowsSideEffects && Architecture(model).SideEffects.HasContent
            );
            Ui.Settle();
            var s = Architecture(model).SideEffects;
            api.GetsWithQuery.Should().Contain(Root + "/side-effects?offset=0&limit=20");
            s.State.Should().Be("partial");
            s.Reason.Should().Contain("the measuring was stopped");
            s.Askable.Should().BeTrue();
            s.Summary.Should().Be("2 types asked in 2 of 3 C# files");
            s.Chips.Select(c => c.Label).Should().Equal("fields 2", "files 1", "network 1");
            s.Rows.Select(r => (r.Name, r.Level, r.Callers))
                .Should()
                .Equal(
                    ("Uploader.Send", "warning", "3 callers, 3 after construction"),
                    ("Store.Save", "note", "1 caller, after construction")
                );
            s.Rows[0].Scopes.Select(p => p.Label).Should().Equal("network", "fields");
            s.Rows[0].Detail.Should().Be("method of Fixture.Core.Uploader");
            s.Rows[1].Place.Should().Be("src/Fixture.Core/Store.cs:43");
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            view.FindControl<Border>("SideEffectsReason")!.IsEffectivelyVisible.Should().BeTrue();

            // a live change to the findings reloads it: the rows stay the same instances
            var rows = s.Rows.ToArray();
            var reads = api.GetsWithQuery.Count(g => g.StartsWith(Root + "/side-effects", StringComparison.Ordinal));
            api.Change("""{"projects":["prj_fixture"],"kinds":{"prj_fixture":["findings"]}}""");
            await Ui.UntilAsync(() =>
                api.GetsWithQuery.Count(g => g.StartsWith(Root + "/side-effects", StringComparison.Ordinal)) > reads
            );
            Ui.Settle();
            s.Rows.Should().Equal(rows);
            s.Rows[0].Should().BeSameAs(rows[0]);

            // Load more adds the next page below
            api.Answers[Root + "/side-effects?offset=2&limit=20"] = SideEffectsMore;
            var more = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideEffectsMore");
            more.IsEffectivelyVisible.Should().BeTrue();
            more.Command!.Execute(more.CommandParameter);
            await Ui.UntilAsync(() => s.Rows.Count == 3);
            s.Rows[2].Name.Should().Be("Store.Name");
            s.Rows[2].HasLevel.Should().BeFalse("fields are not reported by default");
            s.More.Should().BeFalse();

            // a scope's chip shows only its members, and off again all of them
            api.Answers[Root + "/side-effects?offset=0&limit=20&scope=IO"] = SideEffectsIo;
            s.Chips.Single(c => c.Key == "IO").On = true;
            await Ui.UntilAsync(() => s.Rows.Count == 1);
            api.GetsWithQuery.Should().Contain(Root + "/side-effects?offset=0&limit=20&scope=IO");
            s.Chips.Select(c => c.On).Should().Equal(false, true, false);
            s.Rows.Single().Name.Should().Be("Store.Save");
            window.Close();
        });

    [Theory]
    [InlineData("dotnet", true, true)] // C#
    [InlineData("typescript", false, false)] // none
    [InlineData("typescript", true, true)] // mixed: C# is not the main language
    [InlineData("dotnet", null, true)] // an older server does not say
    public Task SideEffectsAreListedOnlyForAProjectWithCsharpCode(string language, bool? csharp, bool listed) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/structure"] = WithCsharp(csharp, language);
            var (window, _, model) = await OpenAsync("architecture", api);

            string[] others = ["Structure", "Layers", "Packages", "Complexity", "Change coupling"];
            string[] expected = listed ? [.. others, "Side effects"] : others;
            Architecture(model).Sections.Select(s => s.Label).Should().Equal(expected);
            SideEffectsRequests(api).Should().Be(0);
            window.Close();
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheSideEffectsAddressWaitsToLearnOfCsharpCode(bool csharp) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/structure"] = WithCsharp(csharp);
            var held = new TaskCompletionSource();
            api.Hold = path => path is Root + "/structure" ? held.Task : Task.CompletedTask;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture/side-effects"
            );
            await Ui.UntilAsync(() =>
                model.Page is ProjectPage { Body: ArchitectureViewModel { Complexity.HasContent: true } }
            );
            Ui.Settle();
            var architecture = Architecture(model);

            // not known yet: the section stays as the address names it, loading, and nothing is asked of it
            architecture.ShowsSideEffects.Should().BeTrue();
            architecture.Sections.Single(s => s.Selected).Label.Should().Be("Side effects");
            architecture.SideEffects.Loading.Should().BeTrue();
            SideEffectsRequests(api).Should().Be(0);

            held.SetResult();
            await Ui.UntilAsync(() =>
                architecture.Structure.HasContent && (!csharp || architecture.SideEffects.HasContent)
            );
            Ui.Settle();

            architecture.ShowsSideEffects.Should().Be(csharp);
            architecture.ShowsStructure.Should().Be(!csharp);
            architecture.Sections.Single(s => s.Selected).Label.Should().Be(csharp ? "Side effects" : "Structure");
            architecture.Sections.Any(s => s.Label is "Side effects").Should().Be(csharp);
            SideEffectsRequests(api).Should().Be(csharp ? 1 : 0);
            model
                .Services.Host.Navigation.Current.Href.Should()
                .Be("#/p/prj_fixture/architecture" + (csharp ? "/side-effects" : ""));
            window.Close();
        });

    [Fact]
    public Task TheSideEffectsTabComesOnceCsharpCodeIsKnownOf() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var held = new TaskCompletionSource();
            api.Hold = path => path is Root + "/structure" ? held.Task : Task.CompletedTask;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture"
            );
            await Ui.UntilAsync(() =>
                model.Page is ProjectPage { Body: ArchitectureViewModel { Complexity.HasContent: true } }
            );
            var architecture = Architecture(model);
            architecture.Sections.Select(s => s.Label).Should().NotContain("Side effects");
            var before = architecture.Sections.ToArray();

            held.SetResult();
            await Ui.UntilAsync(() => architecture.Structure.HasContent);

            // added last: no other tab moves or is built again
            string[] after = [.. before.Select(s => s.Label), "Side effects"];
            architecture.Sections.Select(s => s.Label).Should().Equal(after);
            architecture.Sections.Take(before.Length).Should().Equal(before, ReferenceEquals);
            window.Close();
        });

    [Fact]
    public Task AFailedStructureReadLeavesTheSideEffectsAddressReachable() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Failures[Root + "/structure"] = HttpStatusCode.InternalServerError;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture/side-effects"
            );
            await Ui.UntilAsync(() =>
                model.Page
                    is ProjectPage
                    {
                        Body: ArchitectureViewModel { SideEffects.HasContent: true, Structure.HasError: true }
                    }
            );
            var architecture = Architecture(model);

            architecture.ShowsSideEffects.Should().BeTrue();
            architecture.Sections.Single(s => s.Selected).Label.Should().Be("Side effects");
            architecture.Structure.Error.Should().Contain("fixture failure 500");
            window.Close();
        });

    [Fact]
    public Task SideEffectsGoAndComeAsASyncRemovesAndAddsTheCsharpCode() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                fastLive: true,
                address: "#/p/prj_fixture/architecture/side-effects"
            );
            await Ui.UntilAsync(() =>
                model.Page
                    is ProjectPage
                    {
                        Body: ArchitectureViewModel
                        {
                            Structure.HasContent: true,
                            Complexity.HasContent: true,
                            SideEffects.HasContent: true
                        }
                    }
            );
            Ui.Settle();
            var architecture = Architecture(model);
            var others = architecture
                .Sections.Where(s => s.Label is "Layers" or "Packages" or "Complexity" or "Change coupling")
                .ToArray();
            var groups = architecture.Structure.Board.Groups.ToArray();
            var languages = architecture.Complexity.Languages.ToArray();
            const string Synced = """{"projects":["prj_fixture"],"kinds":{"prj_fixture":["sync","findings"]}}""";

            api.Answers[Root + "/structure"] = WithCsharp(false);
            api.Change(Synced);
            await Ui.UntilAsync(() => architecture.ShowsStructure);
            Ui.Settle();
            architecture.Sections.Select(s => s.Label).Should().NotContain("Side effects");
            architecture.Sections.Single(s => s.Selected).Label.Should().Be("Structure");
            architecture.Sections.Where(s => others.Contains(s)).Should().Equal(others, ReferenceEquals);
            architecture.Structure.Board.Groups.Should().Equal(groups, ReferenceEquals);
            architecture.Complexity.Languages.Should().Equal(languages, ReferenceEquals);

            // gone, it follows no more changes
            var asked = SideEffectsRequests(api);
            var reads = api.Gets.Count(g => g == Root + "/structure");
            api.Change(Synced);
            await Ui.UntilAsync(() => api.Gets.Count(g => g == Root + "/structure") > reads);
            Ui.Settle();
            SideEffectsRequests(api).Should().Be(asked);

            // its address, opened again, shows Structure
            model.Navigate("#/p/prj_fixture/architecture/side-effects");
            await Ui.UntilAsync(() => model.Services.Host.Navigation.Current.Href is "#/p/prj_fixture/architecture");
            architecture.ShowsStructure.Should().BeTrue();
            SideEffectsRequests(api).Should().Be(asked);

            // and back: listed again, the shown section left alone until chosen
            api.Answers[Root + "/structure"] = WithCsharp(true);
            api.Change(Synced);
            await Ui.UntilAsync(() => architecture.Sections.Any(s => s.Label is "Side effects"));
            architecture.ShowsStructure.Should().BeTrue();
            model.Navigate("#/p/prj_fixture/architecture/side-effects");
            await Ui.UntilAsync(() => architecture.ShowsSideEffects && SideEffectsRequests(api) > asked);
            window.Close();
        });

    private static int SideEffectsRequests(FixtureApi api) => api.Gets.Count(g => g == Root + "/side-effects");

    private static string WithCsharp(bool? csharp, string language = "dotnet")
    {
        var data = JsonNode.Parse(Structure)!.AsObject();
        data["language"] = language;
        data["architecture"]!["language"] = language;
        data.Remove("has_csharp");
        if (csharp is { } known)
        {
            data["has_csharp"] = known;
        }
        return data.ToJsonString();
    }

    [Theory]
    [InlineData(
        "unavailable",
        "they come from roslyn-backed-mcp's find_type_mutations, and no enabled provider here answers it",
        false
    )]
    [InlineData("off", "turned off in the configuration ([architecture.mutations] enabled = false)", false)]
    [InlineData(
        "failed",
        "asked for 0 of 3 C# files; then it failed: the server does not offer find_type_mutations",
        true
    )]
    public Task SideEffectsSayWhyTheyAreUnavailable(string state, string reason, bool asked) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/side-effects"] = new JsonObject
            {
                ["state"] = state,
                ["reason"] = reason,
                ["files"] = 0,
                ["total"] = asked ? 3 : 0,
                ["rows"] = new JsonArray(),
                ["scopes"] = new JsonArray(),
            }.ToJsonString();
            var (window, _, model) = await OpenAsync("architecture/side-effects", api);
            var s = Architecture(model).SideEffects;
            s.HasError.Should().BeFalse();
            (s.State, s.Reason, s.HasRows, s.HasChips).Should().Be((state, reason, false, false));
            s.IsEmpty.Should().Be(asked, "only an answer that asked says nothing changes state");
            s.HasSummary.Should().Be(asked);
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            view.FindControl<Border>("SideEffectsReason")!.IsEffectivelyVisible.Should().BeTrue();
            window.Close();
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task SideEffectsShowAFailureAskAgainFollowTheProgressAndStop(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/side-effects"] = """
                {"state":"failed","reason":"asked for 1 of 40 C# files; then it failed: MSBuild was not found","askable":true,
                 "fix":"Ask again starts the server, loads the workspace and asks for the rest","files":1,"total":40,"rows":[],"scopes":[]}
                """;
            var (window, _, model) = await OpenAsync("architecture/side-effects", api, width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var s = Architecture(model).SideEffects;
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var ask = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideEffectsAsk");
            var stop = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideEffectsStop");
            var progress = view.GetVisualDescendants()
                .OfType<ProgressBar>()
                .Single(b => b.Name == "SideEffectsProgress");
            s.Reason.Should().Contain("MSBuild was not found");
            s.Fix.Should().StartWith("Ask again");
            ask.Content.Should().Be("Ask again");
            (ask.IsEffectivelyVisible, stop.IsEffectivelyVisible, progress.IsEffectivelyVisible)
                .Should()
                .Be((true, false, false));
            UiChecks.Check(window).Should().BeEmpty();

            // a refused start is shown in place
            api.Failures[Root + "/measuring"] = System.Net.HttpStatusCode.InternalServerError;
            ask.Command!.Execute(null);
            await Ui.UntilAsync(() => s.HasAskError);
            Ui.Settle();
            view.GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Single(t => t.Name == "SideEffectsAskError")
                .IsEffectivelyVisible.Should()
                .BeTrue();
            UiChecks.Check(window).Should().BeEmpty();
            api.Failures.Remove(Root + "/measuring");

            // started: how many files are done, and that it goes on by itself
            api.Reply = (_, _) =>
            {
                api.Answers[Root + "/side-effects"] = Measuring(10);
                return """{"state":"asking"}""";
            };
            ask.Command.Execute(null);
            await Ui.UntilAsync(() => s.IsMeasuring);
            Ui.Settle();
            (api.Posts[^1].Path, api.Posts[^1].Body).Should().Be((Root + "/measuring", """{"action":"start"}"""));
            s.HasAskError.Should().BeFalse();
            s.Reason.Should().Contain("10 of 40").And.Contain("by itself");
            (ask.IsEffectivelyVisible, stop.IsEffectivelyVisible, progress.IsEffectivelyVisible)
                .Should()
                .Be((false, true, true));
            (progress.Value, progress.Maximum).Should().Be((10, 40));
            UiChecks.Check(window).Should().BeEmpty();

            // it follows the measurer without a sync
            api.Answers[Root + "/side-effects"] = Measuring(30);
            api.Change("""{"projects":["prj_fixture"],"kinds":{"prj_fixture":["measuring"]}}""");
            await Ui.UntilAsync(() => s.Files is 30);
            Ui.Settle();
            progress.Value.Should().Be(30);

            api.Reply = (_, _) =>
            {
                api.Answers[Root + "/side-effects"] = SideEffects;
                return """{"state":"none"}""";
            };
            stop.Command!.Execute(null);
            await Ui.UntilAsync(() => s.State == "partial");
            Ui.Settle();
            (api.Posts[^1].Path, api.Posts[^1].Body).Should().Be((Root + "/measuring", """{"action":"stop"}"""));
            ask.Content.Should().Be("Ask now");
            (ask.IsEffectivelyVisible, stop.IsEffectivelyVisible, progress.IsEffectivelyVisible)
                .Should()
                .Be((true, false, false));
            window.Close();

            static string Measuring(int files) => $$"""
                {"state":"measuring","reason":"asked for {{files}} of 40 C# files; it goes on by itself in the background","files":{{files}},"total":40,"rows":[],"scopes":[]}
                """;
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task SideEffectsKeepTheirLastCountsAndSaySoWhileCallersAreCountedAgain(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/side-effects"] = Answer("ready", null, 3, false);
            var (window, _, model) = await OpenAsync("architecture/side-effects", api, width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var s = Architecture(model).SideEffects;
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var seen = new List<int>();
            s.Rows.CollectionChanged += (_, _) => seen.Add(s.Rows.Count);
            var store = s.Rows[1];
            (s.HasReason, store.IsLast, store.AccessibleName.EndsWith("construction", StringComparison.Ordinal))
                .Should()
                .Be((false, false, true));

            // a sync found a possible caller of the first member changed
            await ChangeAsync(
                "sync",
                Answer(
                    "measuring",
                    "code that may call one member changed since its callers were counted; its last count is shown"
                        + " while they are being updated in the background",
                    3,
                    true
                )
            );
            await Ui.UntilAsync(() => s.IsMeasuring);
            Ui.Settle();
            s.Rows.Select(row => (row.Name, row.Callers, row.Freshness))
                .Should()
                .Equal(
                    ("Uploader.Send", "3 callers, 3 after construction", "updating"),
                    ("Store.Save", "1 caller, after construction", "")
                );
            s.Rows[0].AccessibleName.Should().EndWith("(updating)");
            s.Rows[1].Should().BeSameAs(store, "what is current is not drawn again");
            view.GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text.Name == "SideEffectFreshness" && text.IsEffectivelyVisible)
                .Should()
                .ContainSingle()
                .Which.Text.Should()
                .Be("updating");
            view.FindControl<Border>("SideEffectsReason")!.IsEffectivelyVisible.Should().BeTrue();
            s.HasProgress.Should().BeFalse("every file is asked: a full bar would say it is done");
            s.IsEmpty.Should().BeFalse();
            UiChecks.Check(window).Should().BeEmpty();

            // stopped, the count may be of an earlier state
            await ChangeAsync("measuring", Answer("partial", "until the next sync", 3, true));
            await Ui.UntilAsync(() => s.State == "partial");
            Ui.Settle();
            s.Rows[0].Freshness.Should().Be("may be outdated");
            s.Askable.Should().BeTrue();
            UiChecks.Check(window).Should().BeEmpty();

            // counted
            await ChangeAsync("measuring", Answer("ready", null, 4, false));
            await Ui.UntilAsync(() => s.State == "ready");
            Ui.Settle();
            (s.Rows[0].Callers, s.Rows[0].IsLast, s.HasReason)
                .Should()
                .Be(("4 callers, 4 after construction", false, false));
            seen.Should().NotContain(0, "the rows never go away").And.NotContain(1);
            window.Close();

            Task ChangeAsync(string kind, string answer)
            {
                api.Answers[Root + "/side-effects"] = answer;
                api.Change($$$"""{"projects":["prj_fixture"],"kinds":{"prj_fixture":["{{{kind}}}"]}}""");
                return Task.CompletedTask;
            }

            static string Answer(string state, string? reason, int callers, bool updating)
            {
                var answer = JsonNode.Parse(SideEffects)!.AsObject();
                (answer["state"], answer["reason"], answer["files"]) = (state, reason, 3);
                (answer["askable"], answer["updating"]) = (state is "partial", updating ? 1 : 0);
                var row = answer["rows"]![0]!;
                (row["callers"], row["later"], row["updating"]) = (callers, callers, updating);
                return answer.ToJsonString();
            }
        });

    [Theory]
    [InlineData(390, false)]
    [InlineData(390, true)]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    public Task SideEffectsEnableRoslynOnceConfirmed(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            const string Endpoint = "/api/tools/roslyn-backed-mcp/enabled";
            var api = Api();
            api.Answers[Root + "/side-effects"] = """
                {"state":"unavailable","reason":"no enabled provider here answers it","files":0,"total":0,"rows":[],"scopes":[],
                 "enable":{"tool":"roslyn-backed-mcp","config":"/home/me/.config/harness/config.toml"}}
                """;
            var (window, _, model) = await OpenAsync("architecture/side-effects", api, width);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Ui.Settle();
            var s = Architecture(model).SideEffects;
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SideEffectsEnable");
            button.IsEffectivelyVisible.Should().BeTrue();
            button.IsEffectivelyEnabled.Should().BeTrue();
            UiChecks.Check(window).Should().BeEmpty();

            // cancelled: nothing is written
            button.Command!.Execute(button.CommandParameter);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.Message.Should().Contain("/home/me/.config/harness/config.toml").And.Contain("every C# project");
            confirm.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            api.Posts.Should().BeEmpty();

            // a refused write is shown on the page with its reason
            api.Failures[Endpoint] = System.Net.HttpStatusCode.InternalServerError;
            button.Command.Execute(button.CommandParameter);
            await (await DialogAsync<ConfirmDialog>(model)).AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => s.HasEnableError && !s.Enabling);
            Ui.Settle();
            var error = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SideEffectsEnableError");
            error.IsEffectivelyVisible.Should().BeTrue();
            error.Text.Should().Contain("fixture failure 500");
            UiChecks.Check(window).Should().BeEmpty();

            // switched on: the section reads again and waits for a sync
            api.Failures.Remove(Endpoint);
            api.Reply = (_, _) =>
            {
                api.Answers[Root + "/side-effects"] = """
                    {"state":"waiting","reason":"no sync has asked yet","askable":true,"rows":[],"scopes":[]}
                    """;
                return """{"result":{"name":"roslyn-backed-mcp","changed":true,"path":"config.toml","message":"set it"},"tools":[]}""";
            };
            button.Command.Execute(button.CommandParameter);
            await (await DialogAsync<ConfirmDialog>(model)).AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => s.State == "waiting");
            Ui.Settle();
            api.Posts[^1].Path.Should().Be(Endpoint);
            api.Posts[^1].Body.Should().Be("""{"enabled":true}""");
            button.IsEffectivelyVisible.Should().BeFalse();
            s.HasEnableError.Should().BeFalse();
            s.Askable.Should().BeTrue();
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "set it");
            window.Close();
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task ChangeCouplingUsesSeparateAlignedColumns(int width) =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("architecture/coupling", Api(), width, 800);
            await Ui.UntilAsync(() => Architecture(model).Coupling.HasContent);
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var header = view.FindControl<Grid>("CouplingHeader")!;
            header
                .Children.OfType<TextBlock>()
                .Select(text => text.Text)
                .Should()
                .Equal("file", "commits", "complexity", "changes together with");
            header
                .Children.OfType<TextBlock>()
                .Where(text => Grid.GetColumn(text) is 1 or 2)
                .Should()
                .OnlyContain(text => text.TextAlignment == Avalonia.Media.TextAlignment.Center);
            var rows = view.FindControl<ItemsControl>("CouplingRows")!;
            var row = rows.GetVisualDescendants().OfType<Grid>().First(grid => grid.ColumnDefinitions.Count == 4);
            row.Children.OfType<StackPanel>()
                .Single(panel => Grid.GetColumn(panel) == 1)
                .HorizontalAlignment.Should()
                .Be(Avalonia.Layout.HorizontalAlignment.Center);
            row.Children.OfType<TextBlock>()
                .Single(text => Grid.GetColumn(text) == 2)
                .TextAlignment.Should()
                .Be(Avalonia.Media.TextAlignment.Center);
            var partnerColumn = rows.GetVisualDescendants()
                .OfType<ItemsControl>()
                .First(control => control.Classes.Contains("coupling-partners") && control.IsVisible);
            Grid.GetColumn(partnerColumn).Should().Be(3);
            var badge = partnerColumn
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(border => border.Classes.Contains("coupling-badge"));
            ToolTip.GetTip(badge).Should().Be("src/Fixture.App/Program.cs: 6 commits together, 75% of its commits");
            if (width == 390)
            {
                var scroll = rows.GetVisualAncestors()
                    .OfType<ScrollViewer>()
                    .First(viewer => viewer.Extent.Width > viewer.Viewport.Width);
                scroll.HorizontalScrollBarVisibility.Should().Be(Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);
            }
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task ChangeCouplingWrapsLongFilesAndPartnersWithoutLosingAlignment(int width) =>
        Ui.RunAsync(async () =>
        {
            var data = JsonNode.Parse(Coupling)!;
            var first = data["hotspots"]![0]!;
            first["path"] =
                "src/very-long-directory-name-that-should-wrap/another-long-directory/ExtremelyLongSourceFileNameThatMustWrapWithoutBeingCutOff.cs";
            first["partners"] = new JsonArray(
                new JsonObject
                {
                    ["path"] = "src/FirstPartnerWithAnEspeciallyLongNameThatMustWrap.cs",
                    ["together"] = 5,
                    ["share"] = 0.7,
                },
                new JsonObject
                {
                    ["path"] = "src/SecondPartnerWithAnEspeciallyLongNameThatMustWrap.cs",
                    ["together"] = 4,
                    ["share"] = 0.6,
                },
                new JsonObject
                {
                    ["path"] = "src/ThirdPartner.cs",
                    ["together"] = 3,
                    ["share"] = 0.4,
                }
            );
            var api = Api();
            api.Answers[Root + "/coupling"] = data.ToJsonString();
            var (window, _, model) = await OpenAsync("architecture/coupling", api, width, 800);
            await Ui.UntilAsync(() => Architecture(model).Coupling.HasContent);
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var header = view.FindControl<Grid>("CouplingHeader")!;
            var rows = view.FindControl<ItemsControl>("CouplingRows")!;
            var grids = rows.GetVisualDescendants()
                .OfType<Grid>()
                .Where(grid => grid.ColumnDefinitions.Count == 4)
                .ToArray();
            grids.Should().HaveCount(3);
            grids[0].Bounds.Height.Should().BeGreaterThan(grids[1].Bounds.Height);
            foreach (var grid in grids)
            {
                for (var column = 0; column < 4; column++)
                {
                    grid.ColumnDefinitions[column]
                        .ActualWidth.Should()
                        .BeApproximately(header.ColumnDefinitions[column].ActualWidth, 1);
                }
            }
            HotspotChart.WarningBandBrush.Should().Be("Warning");
            HotspotChart.WarningBandOpacity.Should().BeApproximately(0.08, 0.001);
            var file = grids[0]
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .First(text => text.Classes.Contains("coupling-file-name"));
            file.TextWrapping.Should().Be(Avalonia.Media.TextWrapping.Wrap);
            file.Text.Should().EndWith("WithoutBeingCutOff.cs");
            var badges = grids[0]
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(border => border.Classes.Contains("coupling-badge"))
                .ToArray();
            badges.Should().HaveCount(3);
            var partnerColumn = grids[0]
                .Children.OfType<ItemsControl>()
                .Single(control => control.Classes.Contains("coupling-partners"));
            var positions = badges.Select(badge => badge.TranslatePoint(default, partnerColumn)!.Value).ToArray();
            positions
                .Select(point => point.Y)
                .Distinct()
                .Count()
                .Should()
                .BeGreaterThan(
                    1,
                    $"column {partnerColumn.Bounds}, badges {string.Join(", ", badges.Select((b, i) => $"{positions[i]} {b.Bounds}"))}"
                );
            for (var i = 0; i < badges.Length; i++)
            {
                var badge = badges[i];
                var partner = Architecture(model).Coupling.Rows[0].Partners[i];
                var name = badge
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Classes.Contains("coupling-partner-name"));
                var percent = badge
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single(text => text.Classes.Contains("coupling-partner-percent"));
                name.Text.Should().Be(partner.Name);
                name.TextTrimming.Should().Be(Avalonia.Media.TextTrimming.CharacterEllipsis);
                name.TextWrapping.Should().Be(Avalonia.Media.TextWrapping.NoWrap);
                percent.Text.Should().Be(partner.Percentage);
                percent.Bounds.Width.Should().BeGreaterThan(0);
                name.Bounds.Height.Should().BeApproximately(percent.Bounds.Height, 1);
                (positions[i].X + badge.Bounds.Width).Should().BeLessThanOrEqualTo(partnerColumn.Bounds.Width + 1);
                ToolTip.GetTip(badge).Should().Be(partner.Detail);
                Avalonia.Automation.AutomationProperties.GetName(badge).Should().Be(partner.Detail);
            }
            grids[0].GetVisualDescendants().OfType<Meter>().Single().BrushKey.Should().Be("Accent");
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                UiChecks.Check(window).Should().BeEmpty();
            }
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        });

    // Packages: the App also references Newtonsoft.Json, at the newest version, and Serilog; a private feed unreadable
    private static string PackagesStructure(string? links = null)
    {
        var data = JsonNode.Parse(Structure)!;
        data["architecture"]!["projects"]![0]!["packages"] = new JsonArray(
            new JsonObject { ["name"] = "Newtonsoft.Json", ["version"] = "13.0.3" },
            new JsonObject { ["name"] = "Serilog", ["version"] = "4.0.0" }
        );
        if (links is not null)
        {
            data["package_tasks"] = JsonNode.Parse(links);
        }
        return data.ToJsonString();
    }

    private const string PackagesMarks = """
        {"packages":{"newtonsoft.json@13.0.1":{"version":"13.0.1","latest":"13.0.3",
            "vulnerabilities":[{"severity":"low","url":"https://github.com/advisories/GHSA-low1-json","versions":"< 13.0.2"},
                               {"severity":"high","url":"https://github.com/advisories/GHSA-5crp-9r3c-p9vr","versions":"< 13.0.2","fixed":"13.0.2"}]},
          "newtonsoft.json@13.0.3":{"version":"13.0.3","vulnerabilities":[]},
          "serilog@4.0.0":{"version":"4.0.0","vulnerabilities":[]}},
         "problems":[{"source":"feed (https://private.test/v3/index.json)","kind":"unauthorized","reason":"unauthorized, 401 Unauthorized","fix":"give 'feed' credentials"}],
         "notes":["HARNESS_NPM_OFFLINE is set"]}
        """;

    [Fact]
    public Task PackagesListEachDirectPackageOnceAndFillTheirMarksWhenTheSourcesAnswer() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/structure"] = PackagesStructure();
            api.Answers[Root + "/packages"] = PackagesMarks;
            var sources = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates[Root + "/packages"] = sources.Task;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var architecture = Architecture(model);
            architecture.ShowsPackages.Should().BeTrue();
            architecture.ShowsStructure.Should().BeFalse();
            architecture
                .Sections.Select(t => (t.Label, t.Href, t.Selected))
                .Should()
                .Equal(
                    ("Structure", "#/p/prj_fixture/architecture", false),
                    ("Layers", "#/p/prj_fixture/architecture/layers", false),
                    ("Packages", "#/p/prj_fixture/architecture/packages", true),
                    ("Complexity", "#/p/prj_fixture/architecture/complexity", false),
                    ("Change coupling", "#/p/prj_fixture/architecture/coupling", false),
                    ("Side effects", "#/p/prj_fixture/architecture/side-effects", false)
                );
            var table = architecture.Structure.Dependencies;

            // drawn at once from the structure read: each package once, with every version referenced, still looking up
            table
                .Rows.Select(r => (r.Name, r.Version, r.Units, r.State))
                .Should()
                .Equal(
                    ("Newtonsoft.Json", "13.0.1, 13.0.3", "Fixture.App, Fixture.Core", "pending"),
                    ("Serilog", "4.0.0", "Fixture.App", "pending")
                );
            table.Rows.Should().OnlyContain(r => r.LatestText == "…" && !r.HasAdvisories && !r.CanTask);
            table.Summary.Should().Be("2 direct packages");
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            view.FindControl<StackPanel>("PackagesPanel")!.IsEffectivelyVisible.Should().BeTrue();
            view.FindControl<Grid>("PackagesHeader")!
                .Children.OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Equal("package", "version", "latest", "vulnerabilities", "action");

            // the sources answer: the newest stable version, the advisories (high first), the sources' notes
            sources.SetResult();
            await Ui.UntilAsync(() => table.Rows[0].IsNewer);
            Ui.Settle();
            var json = table.Rows[0];
            (json.Latest, json.LatestName)
                .Should()
                .Be(("13.0.3", "Newtonsoft.Json: newer stable version 13.0.3 (you use 13.0.1, 13.0.3)"));
            json.Advisories.Select(a => (a.Label, a.Severe))
                .Should()
                .Equal(("high GHSA-5crp-9r3c-p9vr", true), ("low GHSA-low1-json", false));
            json.Advisories[0]
                .Detail.Should()
                .Be(
                    "Known high vulnerability: https://github.com/advisories/GHSA-5crp-9r3c-p9vr (affects < 13.0.2); fixed in 13.0.2"
                );
            (json.CanTask, json.HasTask).Should().Be((true, false));
            var serilog = table.Rows[1];
            (serilog.IsCurrent, serilog.Latest, serilog.HasAdvisories, serilog.CanTask)
                .Should()
                .Be((true, null, false, false));
            serilog.LatestName.Should().Be("Serilog: 4.0.0 is the newest stable version");
            table
                .Summary.Should()
                .Be("2 direct packages · 1 with a newer stable version · 1 with known vulnerabilities");
            table.Notes.Should().Be("HARNESS_NPM_OFFLINE is set");
            table
                .Problems.Should()
                .ContainSingle()
                .Which.Title.Should()
                .Be("feed (https://private.test/v3/index.json) could not be read");
            table.CanTaskAll.Should().BeFalse("one package alone needs an update");

            // the row shows a tick or an exclamation with the version; a high advisory stands out
            Control[] Named(string name) =>
                [.. view.GetVisualDescendants().OfType<Control>().Where(c => c.Name == name && c.IsEffectivelyVisible)];
            var latest = Named("PkgLatest");
            latest.Should().HaveCount(2);
            latest[0]
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.IsEffectivelyVisible)
                .Classes.Should()
                .Contain("lv-warn");
            latest[0]
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text)
                .Should()
                .Equal("13.0.3");
            latest[1]
                .GetVisualDescendants()
                .OfType<Border>()
                .Single(b => b.IsEffectivelyVisible)
                .Classes.Should()
                .Contain("lv-ok");
            AutomationProperties.GetName(latest[1]).Should().Be(serilog.LatestName);
            var pills = view.GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("advisory"))
                .ToArray();
            pills
                .Select(p => ToolTip.GetTip(p.FindAncestorOfType<Button>()!))
                .Should()
                .Equal(json.Advisories.Select(a => $"{a.Detail}. Click to copy the link"));
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                pills[0].Classes.Should().Contain("severe");
                pills[0].TryFindResource("DangerEdge", theme, out var edge).Should().BeTrue();
                pills[0].BorderBrush.Should().Be(edge);
                pills[0]
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Single()
                    .FontWeight.Should()
                    .Be(FontWeight.SemiBold);
                pills[0].TryFindResource("Critical", theme, out var critical).Should().BeTrue();
                pills[0].GetVisualDescendants().OfType<Icon>().Single().Foreground.Should().Be(critical);
                pills[1].GetVisualDescendants().OfType<TextBlock>().Single().FontWeight.Should().Be(FontWeight.Normal);
                UiChecks
                    .Check(window)
                    .Should()
                    .BeEmpty($"the packages table should fit and remain readable in {theme}");
            }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            Named("PkgMakeTask").Should().ContainSingle().Which.DataContext.Should().BeSameAs(json);
            Named("PkgTask").Should().BeEmpty();
            window.Close();
        });

    // two sources that cannot be read, in the long words an untrusted CA of a long host name gets on Linux
    private const string UnreadableSources = """
        [{"source":"https://artifacts.platform-engineering.example-corporation.test/repository/npm-virtual-with-a-long-name/ (@example-corporation:registry)","kind":"tls",
          "reason":"TLS failed, the certificate's issuer is not trusted: artifacts.platform-engineering.example-corporation.test presents a certificate issued by \"Example Corporation Issuing Certificate Authority G2\", which is not in this computer's trust store",
          "fix":"if that is your organization's CA, or one you trust, add its root certificate to the system trust store: on Debian or Ubuntu copy it as a .crt file in PEM form to /usr/local/share/ca-certificates and run sudo update-ca-certificates; on Fedora or RHEL copy it to /etc/pki/ca-trust/source/anchors and run sudo update-ca-trust"},
         {"source":"feed (https://private.test/v3/index.json)","kind":"unauthorized","reason":"unauthorized, 401 Unauthorized",
          "fix":"give 'feed' credentials in packageSourceCredentials of nuget.config or the user-level NuGet.Config (Username and ClearTextPassword, which may name an environment variable such as %FEED_TOKEN%): dotnet nuget update source feed --username <user> --password <token> --store-password-in-clear-text"},
         {"source":"3 packages have no source","kind":"mapping","reason":"package source mapping in C:\\Users\\someone\\AppData\\Roaming\\NuGet\\NuGet.Config gives Acme.Http, Acme.Json, Acme.Widgets no source; it names nuget.org (not a source here)",
          "fix":"add <packageSourceMapping><clear /></packageSourceMapping> to C:\\repos\\example\\nuget.config, or map the packages to one of the sources (feed) there: <packageSourceMapping><packageSource key=\"feed\"><package pattern=\"*\" /></packageSource></packageSourceMapping>"}]
        """;

    [Fact]
    public Task PackagesNameEachSourceThatCannotBeReadWithItsReasonAndFix() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            api.Answers[Root + "/packages"] = $$"""{"packages":{},"problems":{{UnreadableSources}},"notes":[]}""";
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.HasProblems);
            Ui.Settle();

            string?[] Shown(string name) =>
                [
                    .. window
                        .GetVisualDescendants()
                        .OfType<SelectableTextBlock>()
                        .Where(t => t.Name == name && t.IsEffectivelyVisible)
                        .Select(t => t.Text),
                ];
            Shown("SourceFailureTitle")
                .Should()
                .Equal(
                    table.Problems[0].Source + " could not be read",
                    table.Problems[1].Source + " could not be read",
                    "3 packages have no source"
                );
            Shown("SourceFailureReason").Should().Equal(table.Problems.Select(p => p.Reason));
            Shown("SourceFailureFix").Should().Equal(table.Problems.Select(p => "Fix: " + p.Fix));
            table.Notes.Should().BeNull();
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Should()
                .NotContain(t => (t.Text ?? "").Contains("harness doctor", StringComparison.Ordinal));

            // read again without a problem: they go
            api.Answers[Root + "/packages"] = """{"packages":{},"notes":[]}""";
            await Architecture(model).Structure.LoadAsync();
            await Ui.UntilAsync(() => !table.HasProblems);
            Ui.Settle();
            Shown("SourceFailureTitle").Should().BeEmpty();
            window.Close();
        });

    /// <summary>At every size of the UI checks (1280, 390 and a short window) in both themes, nothing overflows or is clipped.</summary>
    [Fact]
    public Task PackagesWithLongReasonsAndFixesPassTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = Api();
                    api.Answers[Root + "/packages"] =
                        $$"""{"packages":{},"problems":{{UnreadableSources}},"notes":[]}""";
                    var (window, _, model) = await OpenAsync("architecture/packages", api, width, height);
                    await Ui.UntilAsync(() => Architecture(model).Structure.Dependencies.HasProblems);
                    Ui.Settle();
                    foreach (
                        var text in window
                            .GetVisualDescendants()
                            .OfType<SelectableTextBlock>()
                            .Where(t => t.Name?.StartsWith("SourceFailure", StringComparison.Ordinal) == true)
                    )
                    {
                        text.IsEffectivelyVisible.Should().BeTrue();
                        text.Bounds.Width.Should().BeLessThanOrEqualTo(width);
                    }
                    return window;
                }
            )
        );

    [Fact]
    public Task PackagesCreateTaskMakesOneLinkedTaskAndTheIdOpensIt() =>
        Ui.RunAsync(async () =>
        {
            var api = Api();
            var structure = JsonNode.Parse(PackagesStructure())!;
            // Serilog outdated too: Create task for all offers both
            api.Answers[Root + "/structure"] = structure.ToJsonString();
            api.Answers[Root + "/packages"] = PackagesMarks.Replace(
                "\"serilog@4.0.0\":{\"version\":\"4.0.0\",",
                "\"serilog@4.0.0\":{\"version\":\"4.0.0\",\"latest\":\"4.2.0\",",
                StringComparison.Ordinal
            );
            api.Reply = (path, _) =>
                path == Root + "/packages/task" ? """{"task":"ARCH-0009","packages":["Newtonsoft.Json"]}""" : null;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Rows.All(r => r.IsNewer));
            Ui.Settle();
            table.Rows.Select(r => r.CanTask).Should().Equal(true, true);
            (table.CanTaskAll, table.TaskAllLabel).Should().Be((true, "Create task for all 2"));
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            Button[] Visible(string name) =>
                [.. view.GetVisualDescendants().OfType<Button>().Where(b => b.Name == name && b.IsEffectivelyVisible)];
            Visible("PkgTaskAll").Should().ContainSingle();
            Visible("PkgMakeTask")
                .Select(AutomationProperties.GetName)
                .Should()
                .Equal("Create a task to update Newtonsoft.Json", "Create a task to update Serilog");

            // Create task on Newtonsoft.Json: confirmed, posted, the table reloads and shows the task linked to it
            structure["package_tasks"] = JsonNode.Parse(
                """{"Newtonsoft.Json":{"state":"task","task_id":"ARCH-0009","task_project":"prj_fixture"}}"""
            );
            api.Answers[Root + "/structure"] = structure.ToJsonString();
            var make = Visible("PkgMakeTask")[0];
            make.Command!.Execute(make.CommandParameter);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            (confirm.Title, confirm.Sub).Should().Be(("Make it a task?", "Update Newtonsoft.Json"));
            confirm
                .Message.Should()
                .Contain("the versions in use, the version to move to and the known advisories in its goal");
            await confirm.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => table.Rows[0].HasTask);
            Ui.Settle();
            api.Posts.Should()
                .ContainSingle(p => p.Path == Root + "/packages/task")
                .Which.Body.Should()
                .Be("""{"packages":["Newtonsoft.Json"]}""");
            (table.Rows[0].TaskId, table.Rows[0].CanTask).Should().Be(("ARCH-0009", false));
            table.Rows[1].CanTask.Should().BeTrue();
            table.CanTaskAll.Should().BeFalse("one package is left to update");
            Visible("PkgTask").Select(AutomationProperties.GetName).Should().Equal("Open task ARCH-0009");
            Visible("PkgMakeTask").Should().ContainSingle().Which.DataContext.Should().BeSameAs(table.Rows[1]);

            // the id opens the task's dialog
            var open = Visible("PkgTask").Single();
            open.Command!.Execute(open.CommandParameter);
            var dialog = await DialogAsync<TaskDialog>(model);
            (dialog.Title, dialog.Sub).Should().Be(("ARCH-0009", "Newtonsoft.Json"));
            dialog.Cancel();
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
            window.Close();
        });

    [Fact]
    public Task PackagesSayWhyMarksAreMissingInsteadOfFailing() =>
        Ui.RunAsync(async () =>
        {
            // the packages endpoint refused: a note, the rows stay without marks
            var api = Api();
            api.Failures[Root + "/packages"] = System.Net.HttpStatusCode.InternalServerError;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Notes is not null);
            table.Notes.Should().StartWith("the package sources could not be asked:");
            table.Rows.Select(r => (r.Name, r.State, r.LatestText)).Should().Equal(("Newtonsoft.Json", "unknown", "—"));
            Architecture(model).Structure.HasError.Should().BeFalse();
            window.Close();

            // lookups turned off: the server's note
            api = Api();
            api.Answers[Root + "/packages"] =
                """{"packages":{},"notes":["package lookups are off ([architecture.packages] enabled = false)"]}""";
            (window, _, model) = await OpenAsync("architecture/packages", api);
            table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Notes is not null);
            table.Notes.Should().Be("package lookups are off ([architecture.packages] enabled = false)");
            table.Rows.Single().State.Should().Be("unknown");
            window.Close();

            // a TypeScript project: its packages listed, none looked up
            var data = JsonNode.Parse(Structure)!;
            data["language"] = "typescript";
            data["architecture"]!["language"] = "typescript";
            api = Api();
            api.Answers[Root + "/structure"] = data.ToJsonString();
            (window, _, model) = await OpenAsync("architecture/packages", api);
            table = Architecture(model).Structure.Dependencies;
            table.Rows.Select(r => (r.Name, r.State)).Should().Equal(("Newtonsoft.Json", "none"));
            table.Notes.Should().Be("Newer versions and vulnerabilities are looked up for NuGet packages only.");
            api.GetsWithQuery.Should().NotContain(g => g.StartsWith(Root + "/packages", StringComparison.Ordinal));
            window.Close();
        });

    // A mixed repository (TASK-0288): Fixture.Core's NuGet package, a ClientApp's npm packages from its lock file
    // (left-pad deprecated, outdated and vulnerable; lodash current) and a tools folder without a lock file
    private static string MixedStructure(string? links = null)
    {
        var data = JsonNode.Parse(Structure)!;
        data["inventory"] = JsonNode.Parse(
            """
            {"manifests":[
              {"path":"ClientApp/package.json","name":"client","ecosystem":"npm","lock":"ClientApp/package-lock.json","packages":[
                {"name":"left-pad","declared":"^1.0.0","version":"1.0.0","source":"registry","section":"dependencies"},
                {"name":"lodash","declared":"^4.17.0","version":"4.17.21","source":"registry","section":"dependencies"},
                {"name":"ui-kit","declared":"workspace:*","source":"workspace","section":"dependencies"}]},
              {"path":"src/Fixture.Core/Fixture.Core.csproj","name":"Fixture.Core","ecosystem":"nuget","packages":[
                {"name":"Newtonsoft.Json","declared":"13.0.1","version":"13.0.1","source":"registry"}]},
              {"path":"tools/package.json","name":"tools","ecosystem":"npm","packages":[
                {"name":"typescript","declared":"^5.4.0","source":"registry","section":"devDependencies"}]}]}
            """
        );
        if (links is not null)
        {
            data["package_tasks"] = JsonNode.Parse(links);
        }
        return data.ToJsonString();
    }

    private const string MixedMarks = """
        {"packages":{"newtonsoft.json@13.0.1":{"version":"13.0.1","latest":"13.0.3","vulnerabilities":[]},
          "npm:left-pad@1.0.0":{"name":"left-pad","version":"1.0.0","latest":"1.3.0","ecosystem":"npm",
            "deprecated":"use String.prototype.padStart()",
            "vulnerabilities":[{"severity":"high","url":"https://github.com/advisories/GHSA-test-lpad","versions":"<1.1.0","fixed":"1.1.0"}]},
          "npm:lodash@4.17.21":{"name":"lodash","version":"4.17.21","ecosystem":"npm","vulnerabilities":[]}},
         "notes":["HARNESS_NPM_OFFLINE is set: the npm marks come from the package cache alone, no registry is read"]}
        """;

    private static FixtureApi MixedApi()
    {
        var api = Api();
        api.Answers[Root + "/structure"] = MixedStructure();
        api.Answers[Root + "/packages"] = MixedMarks;
        return api;
    }

    [Fact]
    public Task PackagesMergeTheSpellingsAndVersionsOfOnePackageAndAreUnknownUntilEveryVersionIsMarked() =>
        Ui.RunAsync(async () =>
        {
            var data = JsonNode.Parse(Structure)!;
            data["inventory"] = JsonNode.Parse(
                """
                {"manifests":[
                  {"path":"a.csproj","name":"A","ecosystem":"nuget","packages":[
                    {"name":"Serilog","declared":"4.*","source":"registry"},
                    {"name":"Dapper","declared":"2.0.0","version":"2.0.0","source":"registry"}]},
                  {"path":"b.csproj","name":"B","ecosystem":"nuget","packages":[
                    {"name":"serilog","declared":"10.0.0","version":"10.0.0","source":"registry"},
                    {"name":"Dapper","declared":"2.1.0","version":"2.1.0","source":"registry"}]},
                  {"path":"c.csproj","name":"C","ecosystem":"nuget","packages":[
                    {"name":"Serilog","declared":"9.0.0","version":"9.0.0","source":"registry"}]}]}
                """
            );
            data["package_tasks"] = JsonNode.Parse(
                """{"DAPPER":{"state":"task","task_id":"ARCH-0011","task_project":"prj_fixture"}}"""
            );
            var api = Api();
            api.Answers[Root + "/structure"] = data.ToJsonString();
            api.Answers[Root + "/packages"] = """
                {"packages":{"dapper@2.0.0":{"version":"2.0.0","vulnerabilities":[{"severity":"low","url":"https://github.com/advisories/GHSA-a","versions":"< 3"}]},
                  "serilog@9.0.0":{"version":"9.0.0","vulnerabilities":[{"severity":"low","url":"https://github.com/advisories/GHSA-b","versions":"< 11"}]},
                  "serilog@10.0.0":{"version":"10.0.0","vulnerabilities":[{"severity":"low","url":"https://github.com/advisories/GHSA-B","versions":"< 11"}]}},"notes":[]}
                """;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Rows.Any(r => r.HasAdvisories));

            table
                .Rows.Select(r => (r.Name, r.Version, r.Units, r.State, r.Advisories.Count, r.TaskId))
                .Should()
                .Equal(
                    ("Dapper", "2.0.0, 2.1.0", "A, B", "unknown", 1, "ARCH-0011"),
                    ("Serilog", "9.0.0, 10.0.0, 4.*", "A, B, C", "current", 1, null)
                );
            window.Close();
        });

    [Fact]
    public Task PubPackagesShowTheirMarksAndOnlyPubDevsAreAskedAbout() =>
        Ui.RunAsync(async () =>
        {
            var data = JsonNode.Parse(Structure)!;
            data["inventory"] = JsonNode.Parse(
                """
                {"manifests":[{"path":"pubspec.yaml","name":"shop","ecosystem":"pub","lock":"pubspec.lock","packages":[
                  {"name":"flutter","declared":"","source":"sdk"},
                  {"name":"git_kit","declared":"","version":"0.3.0","source":"git"},
                  {"name":"http","declared":"^1.2.0","version":"1.2.2+1","source":"registry"},
                  {"name":"intl","declared":"any","version":"0.20.2","source":"registry"},
                  {"name":"local_kit","declared":"","source":"path"},
                  {"name":"private_kit","declared":"^2.0.0","source":"hosted","registry":"https://pub.example.test/"}]}]}
                """
            );
            var api = Api();
            api.Answers[Root + "/structure"] = data.ToJsonString();
            api.Answers[Root + "/packages"] = """
                {"packages":{
                  "pub:http@1.2.2+1":{"version":"1.2.2+1","latest":"1.4.0","retracted":true,"vulnerabilities":[
                    {"severity":"high","url":"https://github.com/advisories/GHSA-test-http","versions":"<1.3.0","fixed":"1.3.0"}]},
                  "pub:intl@0.20.2":{"version":"0.20.2","retracted":true,"deprecated":"discontinued, replaced by intl4x","vulnerabilities":[]}},
                 "sources":[],"notes":[],"problems":[]}
                """;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Rows.Any(r => r.IsNewer));
            Ui.Settle();

            table
                .Rows.Select(r => (r.Id, r.Version, r.State, r.Reason))
                .Should()
                .Equal(
                    ("pub:flutter", "sdk", "none", "an SDK dependency, part of the Dart or Flutter SDK"),
                    ("pub:git_kit", "0.3.0", "none", "a git dependency, not from the registry"),
                    ("pub:http", "1.2.2+1", "newer", null),
                    ("pub:intl", "0.20.2", "unknown", null),
                    ("pub:local_kit", "path", "none", "a path dependency, not from the registry"),
                    ("pub:private_kit", "^2.0.0", "none", "from https://pub.example.test/, not pub.dev")
                );
            table
                .Summary.Should()
                .Be(
                    "6 direct packages · 1 with a newer stable version · 1 with known vulnerabilities · 1 deprecated · 2 retracted"
                );
            var asked = api.GetsWithQuery.Single(g => g.StartsWith(Root + "/packages", StringComparison.Ordinal));
            Uri.UnescapeDataString(asked).Should().EndWith("packages=pub:http@1.2.2+1,pub:intl@0.20.2");

            var http = table.Rows.Single(r => r.Id is "pub:http");
            (http.Latest, http.CanTask, http.RetractedName)
                .Should()
                .Be(("1.4.0", true, "http: 1.2.2+1 was retracted by its publisher, use another version"));
            var intl = table.Rows.Single(r => r.Id is "pub:intl");
            intl.LatestName.Should().Be("intl: no stable version newer than the retracted 0.20.2");
            intl.Deprecation.Should().Be("0.20.2: discontinued, replaced by intl4x");
            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            view.GetVisualDescendants()
                .OfType<Border>()
                .Count(b => b.Name is "PkgRetracted" && b.IsEffectivelyVisible)
                .Should()
                .Be(2);
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                UiChecks.Check(window).Should().BeEmpty($"the pub packages should fit and remain readable in {theme}");
            }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            window.Close();
        });

    [Fact]
    public Task PackagesOfAMixedRepositoryNameTheirEcosystemAndMarkDeprecatedNpmVersions() =>
        Ui.RunAsync(async () =>
        {
            var api = MixedApi();
            api.Reply = (path, _) =>
                path == Root + "/packages/task" ? """{"task":"ARCH-0010","packages":["npm:left-pad"]}""" : null;
            var (window, _, model) = await OpenAsync("architecture/packages", api);
            var table = Architecture(model).Structure.Dependencies;
            await Ui.UntilAsync(() => table.Rows.Any(r => r.IsNewer));
            Ui.Settle();

            // every manifest's packages once per ecosystem, each naming its own; asked by ecosystem key
            table
                .Rows.Select(r => (r.Id, r.Ecosystem, r.Version, r.Units, r.State))
                .Should()
                .Equal(
                    ("npm:left-pad", "npm", "1.0.0", "client", "newer"),
                    ("npm:lodash", "npm", "4.17.21", "client", "current"),
                    ("Newtonsoft.Json", "NuGet", "13.0.1", "Fixture.Core", "newer"),
                    ("npm:typescript", "npm", "^5.4.0", "tools", "none"),
                    ("npm:ui-kit", "npm", "workspace:*", "client", "none")
                );
            table.Rows.Should().OnlyContain(r => r.ShowsEcosystem);
            table
                .Summary.Should()
                .Be(
                    "5 direct packages (4 npm, 1 NuGet) · 2 with a newer stable version · 1 with known vulnerabilities · 1 deprecated"
                );
            table.Notes.Should().Contain("HARNESS_NPM_OFFLINE");
            var asked = api.GetsWithQuery.Single(g => g.StartsWith(Root + "/packages", StringComparison.Ordinal));
            Uri.UnescapeDataString(asked)
                .Should()
                .Contain("Newtonsoft.Json@13.0.1")
                .And.Contain("npm:left-pad@1.0.0")
                .And.Contain("npm:lodash@4.17.21")
                .And.NotContain("typescript")
                .And.NotContain("ui-kit");

            // left-pad: its own latest version and advisory, and its deprecation with the registry's message
            var pad = table.Rows[0];
            (pad.Latest, pad.Deprecation, pad.CanTask)
                .Should()
                .Be(("1.3.0", "1.0.0: use String.prototype.padStart()", true));
            pad.Advisories.Select(a => a.Label).Should().Equal("high GHSA-test-lpad");
            pad.CreateName.Should().Be("Create a task to update left-pad (npm)");

            // no version in use: the declared range, no marks, and why
            var typescript = table.Rows[3];
            (typescript.Reason, typescript.HasAdvisories, typescript.IsDeprecated, typescript.LatestText)
                .Should()
                .Be(("no lock file names the version installed", false, false, "—"));
            typescript.LatestName.Should().Be("typescript: not looked up, no lock file names the version installed");
            table.Rows[4].Reason.Should().Be("a workspace dependency, not from the registry");

            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            Control[] Named(string name) =>
                [.. view.GetVisualDescendants().OfType<Control>().Where(c => c.Name == name && c.IsEffectivelyVisible)];
            Named("PkgEcosystem")
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Equal("npm", "npm", "NuGet", "npm", "npm");
            Named("PkgReason")
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Equal("no lock file names the version installed", "a workspace dependency, not from the registry");
            var deprecated = Named("PkgDeprecated").Should().ContainSingle().Subject;
            ToolTip.GetTip(deprecated).Should().Be("left-pad: deprecated: 1.0.0: use String.prototype.padStart()");
            AutomationProperties.GetName(deprecated).Should().Be(pad.DeprecationName);

            // Create task on left-pad: posted by its npm id; the link comes back under that id
            api.Answers[Root + "/structure"] = MixedStructure(
                """{"npm:left-pad":{"state":"task","task_id":"ARCH-0010","task_project":"prj_fixture"}}"""
            );
            var make = Named("PkgMakeTask").OfType<Button>().First(b => ReferenceEquals(b.DataContext, pad));
            make.Command!.Execute(make.CommandParameter);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.Sub.Should().Be("Update left-pad");
            await confirm.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => table.Rows[0].HasTask);
            Ui.Settle();
            api.Posts.Should()
                .ContainSingle(p => p.Path == Root + "/packages/task")
                .Which.Body.Should()
                .Be("""{"packages":["npm:left-pad"]}""");
            (table.Rows[0].TaskId, table.Rows[2].TaskId).Should().Be(("ARCH-0010", null));
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                UiChecks
                    .Check(window)
                    .Should()
                    .BeEmpty($"the mixed packages table should fit and remain readable in {theme}");
            }
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
            window.Close();
        });

    [Fact]
    public Task PackagesOfAMixedRepositoryPassTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, model) = await OpenAsync("architecture/packages", MixedApi(), width, height);
                    await Ui.UntilAsync(() =>
                        Architecture(model).Structure.Dependencies.Rows.Any(row => row.IsDeprecated)
                    );
                    Ui.Settle();
                    return window;
                }
            )
        );

    [Theory]
    [InlineData("architecture")]
    [InlineData("architecture/layers")]
    [InlineData("architecture/packages")]
    [InlineData("architecture/complexity")]
    [InlineData("architecture/coupling")]
    [InlineData("architecture/side-effects")]
    public Task ArchitecturePassesTheUiChecks(string view) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var (window, _, model) = await OpenAsync(view, Api(), width, height);
                    if (view.EndsWith("layers", StringComparison.Ordinal))
                    {
                        Architecture(model).Structure.Selected = Core;
                        await Ui.UntilAsync(() =>
                            Architecture(model).Structure.Packages.Any(package => package.HasVulnerable)
                        );
                    }
                    if (view.EndsWith("packages", StringComparison.Ordinal))
                    {
                        await Ui.UntilAsync(() =>
                            Architecture(model).Structure.Dependencies.Rows.Any(row => row.HasAdvisories)
                        );
                        Ui.Settle();
                    }
                    if (view.EndsWith("structure", StringComparison.Ordinal) || view == "architecture")
                    {
                        window.GetVisualDescendants().OfType<Expander>().First().IsExpanded = true;
                        Ui.Settle();
                    }
                    return window;
                }
            )
        );

    private static FixtureApi Api(bool complexity = true)
    {
        var api = new FixtureApi();
        api.Answers[Root + "/structure"] = Structure;
        api.Answers[Root + "/packages"] = Marks;
        api.Answers[Root + "/coupling"] = Coupling;
        api.Answers[Root + "/side-effects"] = SideEffects;
        if (complexity)
        {
            api.Answers[Root + "/complexity"] = Complexity;
        }
        return api;
    }

    [Fact]
    public Task FindingFoldsAreBuiltOnlyWhenOpened() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await OpenAsync("architecture", Api());
            Architecture(model).Structure.Board.ShowMarked = true;
            Ui.Settle();

            // a kind's group, its evidence, the gone ones (TASK-0013)
            OnDemandChecks.AssertFoldsBuildWhenOpened(window).Should().BeGreaterThanOrEqualTo(2);
            window.Close();
        });

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        string view,
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var opened = await Ui.OpenMainAsync(width, height, api: api, address: $"#/p/prj_fixture/{view}");
        await Ui.UntilAsync(() =>
            opened.Model.Page
                is ProjectPage
                {
                    Body: ArchitectureViewModel { Structure.HasContent: true, Complexity.HasContent: true } a
                }
            && (!a.ShowsCoupling || a.Coupling.HasContent)
            && (!a.ShowsSideEffects || a.SideEffects.HasContent)
        );
        Ui.Settle();
        return opened;
    }

    private static async Task<T> DialogAsync<T>(MainViewModel model)
        where T : DialogViewModel
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is T);
        Ui.Settle();
        return (T)model.Services.Dialogs.Current!;
    }

    private static ArchitectureViewModel Architecture(MainViewModel model) =>
        (ArchitectureViewModel)((ProjectPage)model.Page!).Body!;
}
