using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The Avalonia Knowledge against the fixture API: a project's memories (types, scopes, search, what applies, add,
/// correct, retire, promote, share, history), its Inbox (removed memories, proposals approved, edited, decided or
/// rejected), the level view for the user and a workspace, and the UI checks. Each action's request is checked.
/// </summary>
public sealed class KnowledgeViewTests
{
    private const string Root = "/api/projects/prj_fixture";
    private const string Decision = "mem_d6ff7923add57da5";
    private const string Convention = "mem_e901a7447d83a99c";
    private const string Proposal = "prop_489c48357aaf7443";

    [Fact]
    public Task MemoriesAreGroupedByTypeAndFilteredByTypeAndScope() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            var memories = Knowledge(model).Memories;

            memories
                .Groups.Select(g => (g.Type, g.Count))
                .Should()
                .Equal(("decision", 2), ("convention", 2), ("warning", 2));
            memories.Summary.Should().Be("6 memories");
            memories
                .Scopes.Select(s => s.Value)
                .Should()
                .Equal("", "project", "path:src/Harness.Ui", "user", "workspace:main");
            api.GetsWithQuery.Should()
                .Contain(g =>
                    g.StartsWith(Root + "/memories?type=goal,constraint,decision", StringComparison.Ordinal)
                    && g.Contains("levels=1", StringComparison.Ordinal)
                );
            var decision = memories.Groups[0].Cards[0];
            decision.Lead.Should().Be("Live updates use Server-Sent Events:");
            decision.Rest.Should().Be("the page only needs to know what changed.");
            decision.IsShared.Should().BeTrue();
            decision.Provenance.Should().StartWith("stated by you · design review");
            decision.CanPromote.Should().BeTrue();
            memories
                .Groups[0]
                .Cards[1]
                .IsLevel.Should()
                .BeTrue("the workspace's decision is read and changed at its level");
            memories.Groups[0].Cards[1].CanPromote.Should().BeFalse();
            memories.Groups[2].Cards.Single(c => c.Memory.Content == "The old warning").Inactive.Should().BeTrue();

            memories.Types.Single(t => t.Type == "warning").On = false;
            memories.Groups.Select(g => g.Type).Should().Equal("decision", "convention");
            memories.Summary.Should().Be("4 memories");

            memories.Scope = memories.Scopes.Single(s => s.Value == "project");
            memories.Summary.Should().Be("1 memory in project");
        });

    [Fact]
    public Task SearchingAndSupersededOnesAskTheServerAgain() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            var memories = Knowledge(model).Memories;

            memories.Query = "events";
            await Ui.UntilAsync(() => api.GetsWithQuery.Any(g => g.Contains("q=events", StringComparison.Ordinal)));
            memories.IncludeInactive = true;
            await Ui.UntilAsync(() => api.GetsWithQuery.Any(g => g.Contains("inactive=1", StringComparison.Ordinal)));
            api.GetsWithQuery.Should()
                .Contain(g =>
                    g.Contains("q=events", StringComparison.Ordinal)
                    && g.Contains("inactive=1", StringComparison.Ordinal)
                );
        });

    [Fact]
    public Task WhatAppliesHereShowsWhatAnAgentIsTold() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge/src/ui");
            var applies = Knowledge(model).Memories.Applies;

            await Ui.UntilAsync(() => applies.HasResult);
            api.GetsWithQuery.Should().Contain(Root + "/applies?scope=path%3Asrc%2Fui");
            applies.Heading.Should().Be("What an agent is told about project on branch main:");
            applies
                .Groups.Select(g => (g.Type, g.Count))
                .Should()
                .Equal(("goal", 0), ("constraint", 0), ("decision", 2));

            applies.ClearCommand.Execute(null);
            applies.HasResult.Should().BeFalse();
        });

    [Fact]
    public Task AddingKnowledgeSendsItsTypeScopeAndSource() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            api.Reply = (_, body) =>
                body.Contains("similar", StringComparison.Ordinal)
                    ? null
                    : """{"status":"needs_decision","similar":[{"id":"mem_x","type":"decision","content":"Something close","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"}]}""";

            _ = Knowledge(model).Memories.AddCommand.ExecuteAsync(null);
            var add = await DialogAsync<MemoryAddDialog>(model);
            add.Type.Type.Should().Be("decision");
            await add.AcceptCommand.ExecuteAsync(null);
            add.Error.Should().Be("Statement is required.");
            add.Content = "The UI is Avalonia";
            add.Scope = "path:src/Harness.Ui";
            add.SourceRef = "TASK-0144";
            await add.AcceptCommand.ExecuteAsync(null);

            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be(
                    (
                        Root + "/memories",
                        """{"type":"decision","content":"The UI is Avalonia","scope":"path:src/Harness.Ui","source_ref":"TASK-0144"}""",
                        api.Posts[0].Origin,
                        "1"
                    )
                );
            add.Error.Should().Be("Something similar is already recorded: Something close (correct that one instead)");
            model.Services.Dialogs.Current.Should().BeSameAs(add, "a refused add keeps the dialog open");
        });

    [Fact]
    public Task CorrectingAndRetiringAMemoryAskWhy() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            var card = Card(model, Decision);

            _ = card.CorrectCommand.ExecuteAsync(null);
            var correct = await DialogAsync<MemoryChangeDialog>(model);
            correct.Content.Should().StartWith("Live updates use");
            await correct.AcceptCommand.ExecuteAsync(null);
            correct.Error.Should().Be("Why is required.");
            correct.Content = "Live updates use Server-Sent Events.";
            correct.Reason = "shorter";
            await correct.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1].Path.Should().Be($"{Root}/memories/{Decision}/supersede");
            api.Posts[^1].Body.Should().Be("""{"content":"Live updates use Server-Sent Events.","reason":"shorter"}""");

            _ = Card(model, Convention).RetireCommand.ExecuteAsync(null);
            var retire = await DialogAsync<MemoryChangeDialog>(model);
            retire.Danger.Should().BeTrue();
            retire.Reason = "no longer applies";
            await retire.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    (
                        $"{Root}/memories/{Convention}/retire",
                        """{"reason":"no longer applies"}""",
                        api.Posts[^1].Origin,
                        "1"
                    )
                );
        });

    [Fact]
    public Task ALevelsMemoryIsChangedAtItsLevel() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            var workspace = Knowledge(model).Memories.Groups[0].Cards.Single(c => c.IsLevel);

            _ = workspace.RetireCommand.ExecuteAsync(null);
            var retire = await DialogAsync<MemoryChangeDialog>(model);
            retire.Reason = "done";
            await retire.AcceptCommand.ExecuteAsync(null);

            api.Posts[^1]
                .Should()
                .Be(
                    (
                        "/api/knowledge/memories/mem_08a5c41e0b5dff0b/retire",
                        """{"reason":"done","level":"workspace:main"}""",
                        api.Posts[^1].Origin,
                        "1"
                    )
                );
        });

    [Fact]
    public Task PromotingShowsWhereItHoldsThenRecordsIt() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            api.Reply = (_, body) =>
                body.Contains("dry_run", StringComparison.Ordinal)
                    ? """{"status":"would_create","level":"user","holds_in":[{"project":"other","memory":{"id":"mem_o","type":"decision","content":"same","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"}}],"retired":false}"""
                    : """{"status":"recorded","level":"user","holds_in":[],"retired":true}""";

            _ = Card(model, Decision).PromoteCommand.ExecuteAsync(null);
            var promote = await DialogAsync<PromoteDialog>(model);
            promote.Targets.Select(t => t.Value).Should().Equal("workspace:main", "user");
            promote.To = promote.Targets[1];
            await promote.AcceptCommand.ExecuteAsync(null);
            promote.Reviewing.Should().BeTrue();
            promote.ReviewText.Should().Contain("Promote to all your projects?").And.Contain("Already holds in: other");
            await promote.AcceptCommand.ExecuteAsync(null);

            api.Posts.Select(p => (p.Path, p.Body))
                .Should()
                .Equal(
                    ($"{Root}/memories/{Decision}/promote", """{"to":"user","dry_run":true}"""),
                    ($"{Root}/memories/{Decision}/promote", """{"to":"user"}""")
                );
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Promoted to all your projects");
        });

    [Fact]
    public Task SharingIsConfirmedAndAWarningIsShown() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            api.Reply = (_, _) =>
                """{"memory":{"id":"mem_e901a7447d83a99c","type":"convention","content":"x","scope":"path:src/Harness.Ui","source_type":"agent","created_at":"2026-11-13T09:00:00Z"},"shared":"project","warning":"Git ignores .harness/knowledge.toml","fix":"git add -f .harness/knowledge.toml"}""";
            var shared = Card(model, Decision);
            shared.ShareLabel.Should().Be("Withdraw from project");

            var sharing = Card(model, Convention).ShareCommand.ExecuteAsync(null);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.AcceptLabel.Should().Be("Share");
            await confirm.AcceptCommand.ExecuteAsync(null);
            await sharing;

            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be(($"{Root}/memories/{Convention}/share", "{}", api.Posts[0].Origin, "1"));
            model
                .Services.Toasts.Items.Should()
                .Contain(t => t.Bad && t.Text == "Shared here, but Git ignores the file");
        });

    [Fact]
    public Task HistoryShowsTheVersionsAndTheTrail() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories/{mid}"] = """
                {"memory":{"id":"mem_new","type":"warning","content":"New","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"},"current":true,
                 "history":[{"id":"mem_old","type":"warning","content":"Old","scope":"project","source_type":"agent","created_at":"2026-11-12T09:00:00Z"},{"id":"mem_new","type":"warning","content":"New","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"}],
                 "events":[{"event":"superseded","actor":"human:dev","at":"2026-11-13T09:00:00Z","related_id":"mem_old","detail":"clearer"}]}
                """;
            var (_, _, model) = await OpenAsync("knowledge", api);
            var card = Card(model, "mem_768c3fe4929680e9");

            await card.HistoryCommand.ExecuteAsync(null);

            card.HistoryShown.Should().BeTrue();
            card.Versions.Select(v => (v.Text, v.This)).Should().Equal(("Old", false), ("New", true));
            card.Trail.Single().Code.Should().Be("mem_old");
            card.Trail.Single().Detail.Should().Be("clearer");
        });

    [Fact]
    public Task TheInboxApprovesAndAsksWhenAProposalResemblesAMemory() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge/inbox");
            var inbox = Knowledge(model).Inbox;
            Knowledge(model).ShowsInbox.Should().BeTrue();
            var calls = 0;
            api.Reply = (path, body) =>
                path.EndsWith("/approve", StringComparison.Ordinal) && calls++ == 0
                    ? $$$"""{"status":"needs_decision","proposal":{},"similar":[{"memory":{"id":"{{{Decision}}}","type":"decision","content":"Live updates use Server-Sent Events","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"},"similarity":0.81}]}"""
                    : """{"status":"approved"}""";

            var item = inbox.Proposals.Single();
            item.Provenance.Should()
                .Be(
                    "project · source src/LiveUpdates.cs · proposed by agent:test · "
                        + Shell.Ago("2026-11-13T09:00:00Z")
                );
            var approving = inbox.ApproveCommand.ExecuteAsync(item);
            var decide = await DialogAsync<SimilarDecisionDialog>(model);
            decide.Similar.Single().Similarity.Should().Be(0.81);
            decide.ReplaceCommand.Execute(decide.Similar[0]);
            await approving;

            api.Posts.Select(p => (p.Path, p.Body))
                .Should()
                .Equal(
                    ($"{Root}/proposals/{Proposal}/approve", "{}"),
                    ($"{Root}/proposals/{Proposal}/approve", $$$"""{"supersedes":["{{{Decision}}}"]}""")
                );
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Approved");
        });

    [Fact]
    public Task AProposalIsEditedBeforeApprovalOrRejectedWithANote() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge/inbox");
            var inbox = Knowledge(model).Inbox;
            api.Reply = (_, _) => """{"status":"approved"}""";

            _ = inbox.EditAndApproveCommand.ExecuteAsync(inbox.Proposals[0]);
            var edit = await DialogAsync<ProposalEditDialog>(model);
            edit.Content = "Live updates use Server-Sent Events.";
            await edit.AcceptCommand.ExecuteAsync(null);
            await Ui.UntilAsync(() => api.Posts.Count > 0);
            api.Posts[^1].Body.Should().Be("""{"content":"Live updates use Server-Sent Events."}""");

            _ = inbox.RejectCommand.ExecuteAsync(inbox.Proposals[0]);
            var reject = await DialogAsync<MemoryRejectDialog>(model);
            reject.Note = "not a decision";
            await reject.AcceptCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    ($"{Root}/proposals/{Proposal}/reject", """{"note":"not a decision"}""", api.Posts[^1].Origin, "1")
                );
        });

    [Fact]
    public Task AMemoryAGitChangeRemovedIsKeptOrRetired() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories?shared=removed"] =
                $$$"""{"memories":[{"id":"{{{Convention}}}","type":"convention","content":"Views use compiled bindings.","scope":"project","source_type":"agent","created_at":"2026-11-13T09:00:00Z","shared":"removed"}]}""";
            var (_, _, model) = await OpenAsync("knowledge/inbox", api);
            var inbox = Knowledge(model).Inbox;

            inbox.HasRemoved.Should().BeTrue();
            await inbox.KeepCommand.ExecuteAsync(inbox.Removed[0]);
            await inbox.RetireRemovedCommand.ExecuteAsync(inbox.Removed[0]);

            api.Posts.Select(p => (p.Path, p.Body))
                .Should()
                .Equal(
                    ($"{Root}/memories/{Convention}/keep", "{}"),
                    ($"{Root}/memories/{Convention}/retire", """{"reason":"removed from project knowledge"}""")
                );
        });

    [Fact]
    public Task YourKnowledgeIsTheUsersLevelWithAdd() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await Ui.OpenMainAsync(1280, 800, address: "#/knowledge");
            var page = model.Page.Should().BeOfType<UserKnowledgePage>().Subject;
            await Ui.UntilAsync(() => page.Knowledge.HasContent);

            api.GetsWithQuery.Should().Contain("/api/knowledge?level=user");
            var card = page.Knowledge.Groups.Single().Cards.Single();
            card.ShowsScope.Should().BeFalse("its page says the level");
            card.CanPromote.Should().BeFalse();

            api.Reply = (_, _) => """{"status":"created"}""";
            _ = page.Knowledge.AddCommand.ExecuteAsync(null);
            var add = await DialogAsync<MemoryAddDialog>(model);
            add.AsksScope.Should().BeFalse();
            add.Type.Type.Should().Be("convention");
            add.Content = "Answer in English";
            await add.AcceptCommand.ExecuteAsync(null);
            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be(
                    (
                        "/api/knowledge/memories",
                        """{"type":"convention","content":"Answer in English","level":"user"}""",
                        api.Posts[0].Origin,
                        "1"
                    )
                );
        });

    [Fact]
    public Task AWorkspacesKnowledgeIsTheSameLevelView() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/knowledge"] = """{"level":"workspace:main","memories":[]}""";
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/w/main/knowledge");
            var page = model.Page.Should().BeOfType<WorkspacePage>().Subject;
            var level = page.Body.Should().BeOfType<LevelKnowledgeViewModel>().Subject;
            await Ui.UntilAsync(() => level.HasContent);

            api.GetsWithQuery.Should().Contain("/api/knowledge?level=workspace%3Amain");
            level.IsEmpty.Should().BeTrue();
            level.TypeHelp.Should().HaveCount(7);
        });

    [Theory]
    [InlineData("#/p/prj_fixture/knowledge")]
    [InlineData("#/p/prj_fixture/knowledge/inbox")]
    [InlineData("#/knowledge")]
    [InlineData("#/w/main/knowledge")]
    public Task KnowledgePassesTheUiChecks(string address) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = Api();
                    var (window, _, _) = await Ui.OpenMainAsync(width, height, api: api, address: address);
                    await Ui.UntilAsync(() =>
                        api.Gets.Any(g =>
                            g.Contains("knowledge", StringComparison.Ordinal)
                            || g.EndsWith("/memories", StringComparison.Ordinal)
                        )
                    );
                    await Task.Delay(100);
                    Ui.Settle();
                    return window;
                }
            )
        );

    /// <summary>The fixture API with no memory removed from project knowledge (the removed list's own query).</summary>
    [Fact]
    public Task TheSharingFilterShowsAllNotSharedOrSharedWithCountsThatFollowTheOtherFilters() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await OpenAsync("knowledge");
            var memories = Knowledge(model).Memories;

            Sharing(memories).Should().Equal(("All", 6, true), ("Not shared", 5, false), ("Shared", 1, false));
            memories.Groups.Sum(g => g.Count).Should().Be(6);

            // the type selection and the scope narrow the counts
            memories.Types.Single(t => t.Type == "warning").On = false;
            Sharing(memories).Should().Equal(("All", 4, true), ("Not shared", 3, false), ("Shared", 1, false));
            memories.Scope = memories.Scopes.Single(s => s.Value == "project");
            Sharing(memories).Should().Equal(("All", 1, true), ("Not shared", 0, false), ("Shared", 1, false));
            memories.Scope = memories.Scopes.Single(s => s.Value.Length == 0);
            memories.Types.Single(t => t.Type == "warning").On = true;

            // the query asks the server again, and the counts follow its answer
            api.Answers[Root + "/memories?q=events"] = """
                {"memories":[{"id":"mem_d6ff7923add57da5","type":"decision","content":"Live updates use SSE.","scope":"project","source_type":"agent","created_at":"2026-11-13T09:00:00Z","shared":"project"},
                             {"id":"mem_x","type":"decision","content":"Events are local.","scope":"project","source_type":"agent","created_at":"2026-11-13T09:00:00Z","shared":""}]}
                """;
            memories.Query = "events";
            await Ui.UntilAsync(() =>
                Sharing(memories).SequenceEqual([("All", 2, true), ("Not shared", 1, false), ("Shared", 1, false)])
            );

            // Not shared lists only the local ones, Shared only those in knowledge.toml
            Choose(memories, "Not shared");
            memories.Groups.SelectMany(g => g.Cards).Select(c => c.Memory.Id).Should().Equal("mem_x");
            Choose(memories, "Shared");
            memories.Groups.SelectMany(g => g.Cards).Select(c => c.Memory.Id).Should().Equal(Decision);
            Sharing(memories).Select(c => c.On).Should().Equal(false, false, true);
            Choose(memories, "All");
            memories.Groups.Sum(g => g.Count).Should().Be(2);
        });

    [Fact]
    public Task TheSharingFilterDrivesTheTypeBarTheSummaryAndTheEmptyText() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("knowledge");
            var memories = Knowledge(model).Memories;
            TypeCounts(memories).Should().Equal(("decision", 2), ("convention", 2), ("warning", 2));

            Choose(memories, "Not shared");
            TypeCounts(memories).Should().Equal(("decision", 1), ("convention", 2), ("warning", 2));
            memories
                .Groups.Select(g => (g.Type, g.Count))
                .Should()
                .Equal(("decision", 1), ("convention", 2), ("warning", 2));
            memories.Summary.Should().Be("5 memories not shared");
            memories.Empty.Should().BeNull();
            memories.Groups.SelectMany(g => g.Cards).Should().OnlyContain(c => !c.IsShared);

            // everything left in the scope is already shared
            memories.Scope = memories.Scopes.Single(s => s.Value == "project");
            memories.Types.Single(t => t.Type == "warning").On = false;
            memories.Groups.Should().BeEmpty();
            memories.Summary.Should().Be("0 memories not shared in project");
            memories.Empty.Should().Be("Everything shown is already shared with the project.");
            Sharing(memories).Should().Equal(("All", 1, false), ("Not shared", 0, true), ("Shared", 1, false));
            memories.Types.Single(t => t.Type == "warning").On = true;
            memories.Scope = memories.Scopes.Single(s => s.Value.Length == 0);

            Choose(memories, "Shared");
            TypeCounts(memories).Should().Equal(("decision", 1));
            memories.Groups.Select(g => (g.Type, g.Count)).Should().Equal(("decision", 1));
            memories.Summary.Should().Be("1 memory shared");
            memories.Scope = memories.Scopes.Single(s => s.Value == "user");
            memories.Empty.Should().Be("None of the memories shown is shared with the project yet.");
            memories.Scope = memories.Scopes.Single(s => s.Value.Length == 0);

            // choosing the chosen one again keeps it
            memories.SharingChips.Single(c => c.Label == "Shared").On = false;
            Sharing(memories).Select(c => c.On).Should().Equal(false, false, true);
            memories.Types.ToList().ForEach(t => t.On = false);
            memories.Empty.Should().Be("Pick at least one type.");
        });

    [Fact]
    public Task TheSharingFilterSurvivesAReloadAndSwitchingSections() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await OpenAsync("knowledge");
            var memories = Knowledge(model).Memories;
            Choose(memories, "Not shared");
            var cards = memories.Groups.SelectMany(g => g.Cards).ToArray();

            model.Services.Live.RefreshAll();
            Ui.Settle();
            Sharing(memories).Select(c => c.On).Should().Equal(false, true, false);
            memories.Groups.SelectMany(g => g.Cards).Should().Equal(cards, "the same cards, kept");

            model.Navigate("#/p/prj_fixture/knowledge/inbox");
            await Ui.UntilAsync(() => Knowledge(model).ShowsInbox);
            model.Navigate("#/p/prj_fixture/knowledge");
            await Ui.UntilAsync(() => Knowledge(model).ShowsMemories);
            Ui.Settle();
            Knowledge(model).Memories.Should().BeSameAs(memories);
            Sharing(Knowledge(model).Memories).Select(c => c.On).Should().Equal(false, true, false);
            Knowledge(model).Memories.Summary.Should().Be("5 memories not shared");
        });

    private static (string Label, int Count, bool On)[] Sharing(ProjectMemories memories) =>
        [.. memories.SharingChips.Select(c => (c.Label, c.Count, c.On))];

    private static (string Type, int Count)[] TypeCounts(ProjectMemories memories) =>
        [.. memories.Bar.Select(t => (t.Type, t.Count))];

    private static void Choose(ProjectMemories memories, string label) =>
        memories.SharingChips.Single(c => c.Label == label).On = true;

    private static FixtureApi Api(FixtureApi? api = null)
    {
        api ??= new FixtureApi();
        api.Answers.TryAdd(Root + "/memories?shared=removed", """{"memories":[]}""");
        return api;
    }

    [Fact]
    public Task AMemoryListBuildsOnlyTheCardsInView() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var memories = Enumerable
                .Range(1, 80)
                .Select(i =>
                    $$"""{"id":"mem_{{i:D4}}","type":"decision","content":"Decision number {{i}}","scope":"project","source_type":"agent","source_ref":"TASK-0226","recorded_by":"test","created_at":"2026-11-13T09:00:00Z","shared":""}"""
                );
            api.Answers["/api/projects/prj_fixture/memories"] = $$"""{"memories":[{{string.Join(",", memories)}}]}""";
            var (window, _, model) = await OpenAsync("knowledge", api);
            Knowledge(model).Memories.Groups.Sum(g => g.Cards.Count).Should().Be(80);

            var built = window.GetVisualDescendants().OfType<Harness.Ui.Views.MemoryCardView>().ToArray();
            built.Should().NotBeEmpty();
            built
                .Length.Should()
                .BeLessThan(40, "only the cards in and near the view are built (a card costs ~0.3 s in the browser)");
            built.Should().NotContain(card => ((MemoryCard)card.DataContext!).Memory.Id == "mem_0080");

            var scroller = built[0].GetVisualAncestors().OfType<ScrollViewer>().First();
            await Ui.UntilAsync(() =>
                // the unbuilt cards' heights are estimated, so the end moves as cards are built: keep going to it
                Scrolled(scroller)
                && window
                    .GetVisualDescendants()
                    .OfType<Harness.Ui.Views.MemoryCardView>()
                    .Any(card => card.IsEffectivelyVisible && ((MemoryCard)card.DataContext!).Memory.Id == "mem_0080")
            );
            window
                .GetVisualDescendants()
                .OfType<Harness.Ui.Views.MemoryCardView>()
                .Count()
                .Should()
                .BeLessThan(40, "scrolled-away cards are recycled");
        });

    [Fact]
    public Task TabReachesEveryMemoryOfAVirtualizedList() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var memories = Enumerable
                .Range(1, 40)
                .Select(i =>
                    $$"""{"id":"mem_{{i:D4}}","type":"decision","content":"Decision number {{i}}","scope":"project","source_type":"agent","source_ref":"TASK-0226","recorded_by":"test","created_at":"2026-11-13T09:00:00Z","shared":""}"""
                );
            api.Answers["/api/projects/prj_fixture/memories"] = $$"""{"memories":[{{string.Join(",", memories)}}]}""";
            var (window, _, _) = await OpenAsync("knowledge", api);
            var stops = new HashSet<(string, string?)>();

            // the cards are built as focus reaches them: Tab goes on through the whole list, every action of every card
            for (var i = 0; i < 600 && !stops.Contains(("mem_0040", "History")); i++)
            {
                window.KeyPress(
                    Avalonia.Input.Key.Tab,
                    Avalonia.Input.RawInputModifiers.None,
                    Avalonia.Input.PhysicalKey.Tab,
                    null
                );
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                if (window.FocusManager?.GetFocusedElement() is Control { DataContext: MemoryCard card } focused)
                {
                    stops.Add((card.Memory.Id, Avalonia.Automation.AutomationProperties.GetName(focused)));
                }
            }

            foreach (var id in Enumerable.Range(1, 40).Select(i => $"mem_{i:D4}"))
            {
                stops
                    .Should()
                    .Contain(
                        [(id, "Correct"), (id, "Retire"), (id, "History")],
                        $"Tab stops at each of {id}'s actions"
                    );
            }

            // and back with Shift+Tab
            var back = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < 600 && !back.Contains("mem_0001"); i++)
            {
                window.KeyPress(
                    Avalonia.Input.Key.Tab,
                    Avalonia.Input.RawInputModifiers.Shift,
                    Avalonia.Input.PhysicalKey.Tab,
                    null
                );
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                if (window.FocusManager?.GetFocusedElement() is Control { DataContext: MemoryCard card })
                {
                    back.Add(card.Memory.Id);
                }
            }
            back.Should()
                .Contain(
                    Enumerable.Range(1, 39).Select(i => $"mem_{i:D4}"),
                    "Shift+Tab goes back through every memory before the last"
                );
        });

    [Fact]
    public Task PageDownAndPageUpScrollTheMemoriesWhereverFocusIs() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            var memories = Enumerable
                .Range(1, 40)
                .Select(i =>
                    $$"""{"id":"mem_{{i:D4}}","type":"decision","content":"Decision number {{i}}","scope":"project","source_type":"agent","source_ref":"TASK-0251","recorded_by":"test","created_at":"2026-11-13T09:00:00Z","shared":""}"""
                );
            api.Answers["/api/projects/prj_fixture/memories"] = $$"""{"memories":[{{string.Join(",", memories)}}]}""";
            var (window, _, _) = await OpenAsync("knowledge", api);
            var scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single(s => s.Name == "PageScroller");
            void Press(Avalonia.Input.Key key, Avalonia.Input.PhysicalKey physical)
            {
                window.KeyPress(key, Avalonia.Input.RawInputModifiers.None, physical, null);
                Ui.Settle();
            }

            // focus on a memory card's action
            var card = window
                .GetVisualDescendants()
                .OfType<Harness.Ui.Views.MemoryCardView>()
                .First(c => c.IsEffectivelyVisible);
            card.GetVisualDescendants()
                .OfType<Button>()
                .First(b => b.IsEffectivelyVisible)
                .Focus(Avalonia.Input.NavigationMethod.Tab)
                .Should()
                .BeTrue();
            scroller.Offset.Y.Should().Be(0);
            Press(Avalonia.Input.Key.PageDown, Avalonia.Input.PhysicalKey.PageDown);
            var page = scroller.Offset.Y;
            page.Should().BeGreaterThan(scroller.Viewport.Height / 2, "Page Down scrolls by about one viewport");
            Press(Avalonia.Input.Key.PageDown, Avalonia.Input.PhysicalKey.PageDown);
            scroller
                .Offset.Y.Should()
                .BeGreaterThan(page, "focus left with the card the list recycled, and Page Down still scrolls");
            Press(Avalonia.Input.Key.PageUp, Avalonia.Input.PhysicalKey.PageUp);
            Press(Avalonia.Input.Key.PageUp, Avalonia.Input.PhysicalKey.PageUp);
            scroller.Offset.Y.Should().Be(0);

            // focus elsewhere, outside the page's scroll viewer: on the window itself
            window.Focus();
            Press(Avalonia.Input.Key.PageDown, Avalonia.Input.PhysicalKey.PageDown);
            scroller
                .Offset.Y.Should()
                .BeGreaterThan(scroller.Viewport.Height / 2, "Page Down scrolls with nothing focused");
            Press(Avalonia.Input.Key.PageUp, Avalonia.Input.PhysicalKey.PageUp);
            scroller.Offset.Y.Should().Be(0);

            // End and Home
            Press(Avalonia.Input.Key.End, Avalonia.Input.PhysicalKey.End);
            scroller.Offset.Y.Should().BeGreaterThan(page);
            Press(Avalonia.Input.Key.Home, Avalonia.Input.PhysicalKey.Home);
            scroller.Offset.Y.Should().Be(0);
            window.Close();
        });

    private static bool Scrolled(ScrollViewer scroller)
    {
        scroller.ScrollToEnd();
        return true;
    }

    [Fact]
    public Task AMemorysActionsComeUpWhenItsCardIsPointedAtOrFocused() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories/{mid}"] = """
                {"memory":{"id":"mem_new","type":"warning","content":"New","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"},"current":true,"history":[],"events":[]}
                """;
            var (window, _, _) = await OpenAsync("knowledge", api);
            var card = window
                .GetVisualDescendants()
                .OfType<Harness.Ui.Views.MemoryCardView>()
                .First(c => c.IsEffectivelyVisible);
            var actions = card.GetVisualDescendants().OfType<WrapPanel>().Single(p => p.Classes.Contains("memacts"));
            actions.Opacity.Should().Be(1, "touch and other non-hover input starts with the actions shown");

            // a mouse elsewhere: the card's actions step back; pointed at, they come up (style.css .memacts)
            window.MouseMove(new Avalonia.Point(1, 1));
            await Ui.UntilAsync(() => actions.Opacity < 0.01);
            window.MouseMove(Middle(card, window));
            await Ui.UntilAsync(() => actions.Opacity > 0.99);

            // reached by keyboard: still in the tab order, and shown once one has focus
            window.MouseMove(new Avalonia.Point(1, 1));
            await Ui.UntilAsync(() => actions.Opacity < 0.01);
            var first = actions.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible);
            first.Focusable.Should().BeTrue();
            first.Focus(Avalonia.Input.NavigationMethod.Tab).Should().BeTrue();
            await Ui.UntilAsync(() => actions.Opacity > 0.99);

            // its history open: the actions stay, as .mpanel:not(:empty) ~ .memacts kept them
            actions.GetVisualDescendants().OfType<Button>().Should().ContainSingle(b => Equals(b.Content, "History"));
            var memory = (MemoryCard)card.DataContext!;
            await memory.HistoryCommand.ExecuteAsync(null);
            memory.HistoryShown.Should().BeTrue();
            window.Focus();
            window.MouseMove(new Avalonia.Point(1, 1));
            Ui.Settle();
            await Task.Delay(300);
            Ui.Settle();
            actions.Opacity.Should().Be(1, "an open history keeps its card's actions in view");
            window.Close();
        });

    private static Avalonia.Point Middle(Control control, Window window) =>
        Avalonia
            .VisualExtensions.TranslatePoint(
                control,
                new Avalonia.Point(control.Bounds.Width / 2, Math.Min(control.Bounds.Height / 2, 20)),
                window
            )
            .GetValueOrDefault();

    [Fact]
    public Task AMemorysHistoryIsBuiltOnlyWhileShown() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers[Root + "/memories/{mid}"] = """
                {"memory":{"id":"mem_new","type":"warning","content":"New","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"},"current":true,
                 "history":[{"id":"mem_old","type":"warning","content":"Old","scope":"project","source_type":"agent","created_at":"2026-11-12T09:00:00Z"},{"id":"mem_new","type":"warning","content":"New","scope":"project","source_type":"user","created_at":"2026-11-13T09:00:00Z"}],
                 "events":[{"event":"superseded","actor":"human:dev","at":"2026-11-13T09:00:00Z","related_id":"mem_old","detail":"clearer"}]}
                """;
            var (window, _, _) = await OpenAsync("knowledge", api);
            var view = window
                .GetVisualDescendants()
                .OfType<Harness.Ui.Views.MemoryCardView>()
                .First(c => c.IsEffectivelyVisible);
            var card = (MemoryCard)view.DataContext!;
            Border? History() =>
                view.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Classes.Contains("inset"));

            History().Should().BeNull("a memory's history is built only once History shows it (TASK-0013)");

            await card.HistoryCommand.ExecuteAsync(null);
            Ui.Settle();
            var history = History();
            history.Should().NotBeNull();
            history.IsEffectivelyVisible.Should().BeTrue();
            history
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Contain(["Versions (oldest first)", "Audit trail"]);
            history.GetVisualDescendants().OfType<SelectableTextBlock>().Should().Contain(t => t.Text == "clearer");

            await card.HistoryCommand.ExecuteAsync(null);
            Ui.Settle();
            History().Should().BeNull("hiding the history drops it");
            window.Close();
        });

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenAsync(
        string view,
        FixtureApi? api = null
    )
    {
        api = Api(api);
        var opened = await Ui.OpenMainAsync(1280, 800, api: api, address: $"#/p/prj_fixture/{view}");
        await Ui.UntilAsync(() =>
            opened.Model.Page
                is ProjectPage { Body: KnowledgeViewModel { Memories.HasContent: true, Inbox.HasContent: true } }
        );
        Ui.Settle();
        return opened;
    }

    private static KnowledgeViewModel Knowledge(MainViewModel model) =>
        (KnowledgeViewModel)((ProjectPage)model.Page!).Body!;

    private static MemoryCard Card(MainViewModel model, string id) =>
        Knowledge(model).Memories.Groups.SelectMany(g => g.Cards).Single(c => c.Memory.Id == id);

    private static async Task<T> DialogAsync<T>(MainViewModel model)
        where T : DialogViewModel
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is T);
        Ui.Settle();
        return (T)model.Services.Dialogs.Current!;
    }
}
