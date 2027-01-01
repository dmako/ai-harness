using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Core.Hooks;
using Harness.Core.Memory;
using Harness.Core.Tasks;
using Harness.Infrastructure.Storage;
using Harness.Infrastructure.Tasks;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Harness.Integration.Tasks;

public sealed class TaskExecutionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static TaskDefinition Definition(string id, params string[] dependencies) =>
        new()
        {
            Id = id,
            Title = id,
            Goal = "verify execution",
            Acceptance = ["one", "two"],
            DependsOn = dependencies,
        };

    [Fact]
    public void TokensLeaseRenewalCompletionAndUnlockingAreTransactional()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1"), Definition("T-2", "T-1")], "fixture", cancellationToken: Token);
        var claim = state.Store.Claim("T-1", new("claude"), TimeSpan.FromMinutes(1), Token);
        claim.Token.Should().StartWith("clm_");
        claim.Token.Length.Should().Be(28);
        claim.Task.Claimant.Should().Be("claude");
        var before = Snapshot(state.Database);
        FluentActions
            .Invoking(() =>
                state.Store.Update(
                    "T-1",
                    new("claude", "wrong"),
                    new("in_progress", "should not persist", Acceptance: [new(1, "pass")]),
                    Token
                )
            )
            .Should()
            .ThrowExactly<InvalidOperationException>();
        Snapshot(state.Database).Should().Be(before);
        state.Clock.Advance(TimeSpan.FromSeconds(30));
        var updated = state.Store.Update(
            "T-1",
            new("codex", claim.Token),
            new("in_progress", "API_KEY='synthetic'", Acceptance: [new(1, "pass", "evidence")]),
            Token
        );
        updated.Claimant.Should().Be("claude");
        updated.LeaseUntil.Should().Be(new MemoryTimestamp(state.Clock.GetUtcNow().AddMinutes(1)));
        updated.Definition.Notes.Should().Contain("API_KEY=[redacted]");
        state.Store.Events("T-1", Token)[^1].Actor.Should().Be("codex");
        before = Snapshot(state.Database);
        FluentActions
            .Invoking(() =>
                state.Store.Complete(
                    "T-1",
                    new("codex", claim.Token),
                    new("complete", Acceptance: [new(1, "pass")]),
                    Token
                )
            )
            .Should()
            .ThrowExactly<InvalidTaskCompletionException>();
        FluentActions
            .Invoking(() =>
                state.Store.Complete(
                    "T-1",
                    new("codex", claim.Token),
                    new("complete", Acceptance: [new(1, "pass"), new(2, "pass")], Checks: [new("build", "fail")]),
                    Token
                )
            )
            .Should()
            .ThrowExactly<InvalidTaskCompletionException>();
        FluentActions
            .Invoking(() =>
                state.Store.Update(
                    "T-1",
                    new("codex", claim.Token),
                    new("done", "not stored", Acceptance: [new(2, "pass")]),
                    Token
                )
            )
            .Should()
            .ThrowExactly<InvalidOperationException>();
        Snapshot(state.Database).Should().Be(before);
        var complete = state.Store.Complete(
            "T-1",
            new("codex", claim.Token),
            new(
                "completed",
                "abcdef1",
                [new(1, "pass"), new(2, "n/a", "not applicable")],
                [new("build", "pass", "password='synthetic'")]
            ),
            Token
        );
        complete.Task.Status.Should().Be("done");
        complete.Unlocked.Should().Equal("T-2");
        complete.ReviewSkipped.Should().BeTrue();
        complete.Task.CompletedBy.Should().Be("codex");
        complete.Task.ClaimedAt.Should().Be(claim.Task.ClaimedAt);
        complete.Task.ClaimToken.Should().Be("");
        complete.Task.LeaseUntil.Should().BeNull();
        complete.Task.CompletionChecks[0].Output.Should().Be("password=[redacted]");
        state.Store.Next(cancellationToken: Token)!.Id.Should().Be("T-2");
    }

    [Fact]
    public void ExpiryReclaimAndPrivilegedReleaseKeepAuditAndInvalidateOldToken()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var first = state.Store.Claim("T-1", new("same-client"), TimeSpan.FromSeconds(1), Token);
        state.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = state.Store.Claim("T-1", new("same-client"), cancellationToken: Token);
        second.Token.Should().NotBe(first.Token);
        state.Store.Events("T-1", Token)[^2].Event.Should().Be("lease_expired");
        var before = Snapshot(state.Database);
        FluentActions
            .Invoking(() => state.Store.Update("T-1", new("same-client", first.Token), new("review"), Token))
            .Should()
            .ThrowExactly<InvalidOperationException>();
        FluentActions
            .Invoking(() => state.Store.Release("T-1", new("human", Privileged: true), cancellationToken: Token))
            .Should()
            .ThrowExactly<ArgumentException>();
        Snapshot(state.Database).Should().Be(before);
        state
            .Store.Release("T-1", new("human", Privileged: true), "stopped session", Token)
            .Status.Should()
            .Be("ready");
        state.Store.Events("T-1", Token)[^1].Event.Should().Be("force_released");
    }

    [Fact]
    public void AnUpdateRenewsByTheClaimedLengthAlsoAfterARestart()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var claim = state.Store.Claim("T-1", new("agent"), TimeSpan.FromHours(8), Token);
        var actor = new TaskActor("agent", claim.Token);
        state.Store.Update("T-1", actor, new("in_progress"), Token).LeaseUntil.Should().Be(claim.Task.LeaseUntil);

        state.Clock.Advance(TimeSpan.FromHours(5));
        using var database = HarnessDatabase.Open(state.Database.Path, cancellationToken: Token);
        new TaskStore(database, state.Clock)
            .Update("T-1", actor, new(Note: "still working"), Token)
            .LeaseUntil.Should()
            .Be(In(state, TimeSpan.FromHours(8)));
    }

    [Fact]
    public void AnExplicitLeaseExtendsButNeverShortensAndKeepsTheClaimedLength()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var claim = state.Store.Claim("T-1", new("agent"), TimeSpan.FromHours(8), Token);
        var actor = new TaskActor("agent", claim.Token);
        state
            .Store.Update("T-1", actor, new(Lease: TimeSpan.FromHours(1)), Token)
            .LeaseUntil.Should()
            .Be(claim.Task.LeaseUntil);
        var extended = In(state, TimeSpan.FromHours(20));
        state.Store.Update("T-1", actor, new(Lease: TimeSpan.FromHours(20)), Token).LeaseUntil.Should().Be(extended);
        state.Store.Update("T-1", actor, new("review"), Token).LeaseUntil.Should().Be(extended);

        state.Clock.Advance(TimeSpan.FromHours(15));
        state.Store.Update("T-1", actor, new(), Token).LeaseUntil.Should().Be(In(state, TimeSpan.FromHours(8)));
    }

    [Fact]
    public void AClaimWithoutARequestedLengthIsRenewedByTwoHours()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var claim = state.Store.Claim("T-1", new("agent"), cancellationToken: Token);
        state.Clock.Advance(TimeSpan.FromHours(1));
        state
            .Store.Update("T-1", new("agent", claim.Token), new("in_progress"), Token)
            .LeaseUntil.Should()
            .Be(In(state, TimeSpan.FromHours(2)));
    }

    [Fact]
    public void ARenewedLeaseStillRunsOutAndTheNextClaimHasItsOwnLength()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var first = state.Store.Claim("T-1", new("agent"), TimeSpan.FromHours(8), Token);
        state.Store.Update("T-1", new("agent", first.Token), new("in_progress"), Token);
        state.Clock.Advance(TimeSpan.FromHours(8));
        state.Store.Get("T-1", Token).Status.Should().Be("ready");
        LeaseTicks(state, "T-1").Should().Be(DBNull.Value);

        var second = state.Store.Claim("T-1", new("agent"), TimeSpan.FromHours(4), Token);
        state.Store.Release("T-1", new("agent", second.Token), cancellationToken: Token);
        LeaseTicks(state, "T-1").Should().Be(DBNull.Value);

        var third = state.Store.Claim("T-1", new("agent"), cancellationToken: Token);
        LeaseTicks(state, "T-1").Should().Be(TaskStore.DefaultLease.Ticks);
        state.Store.Complete(
            "T-1",
            new("agent", third.Token),
            new("done", Acceptance: [new(1, "pass"), new(2, "pass")]),
            Token
        );
        LeaseTicks(state, "T-1").Should().Be(DBNull.Value);
    }

    [Fact]
    public void AClaimStoredBeforeTheLengthWasKeptHoldsAndIsRenewedByTwoHours()
    {
        var directory = Path.Combine(Path.GetTempPath(), "harness-task-lease-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, ".harness", "harness.db");
        var clock = new Clock();
        var until = clock.GetUtcNow().AddHours(8);
        try
        {
            var before = MigrationCatalog.All.TakeWhile(m => m.Name != "0033_claim_lease_length").ToArray();
            using (var old = HarnessDatabase.Open(path, new StorageOptions(), before, Token))
            {
                new TaskStore(old, clock).Import([Definition("T-1")], "fixture", cancellationToken: Token);
                using var connection = old.OpenConnection();
                using var command = connection.CreateCommand();
                command.CommandText =
                    "UPDATE tasks SET status='claimed',claimant='agent',claim_token='clm_old',claimed_at=$at,lease_until=$until";
                command.Parameters.AddWithValue("$at", HarnessDatabase.FormatTime(clock.GetUtcNow()));
                command.Parameters.AddWithValue("$until", HarnessDatabase.FormatTime(until));
                command.ExecuteNonQuery();
            }

            using var database = HarnessDatabase.Open(path, cancellationToken: Token);
            var store = new TaskStore(database, clock);
            var actor = new TaskActor("agent", "clm_old");
            store.Update("T-1", actor, new("in_progress"), Token).LeaseUntil.Should().Be(new MemoryTimestamp(until));
            clock.Advance(TimeSpan.FromHours(7));
            store
                .Update("T-1", actor, new(), Token)
                .LeaseUntil.Should()
                .Be(new MemoryTimestamp(clock.GetUtcNow().AddHours(2)));
        }
        finally
        {
            TestDirectory.Delete(directory);
        }
    }

    private static MemoryTimestamp In(State state, TimeSpan after) => new(state.Clock.GetUtcNow().Add(after));

    private static object? LeaseTicks(State state, string id)
    {
        using var connection = state.Database.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT lease_ticks FROM tasks WHERE id=$id";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteScalar();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("n/a")]
    [InlineData("pending")]
    [InlineData("fail")]
    [InlineData("commit")]
    public void RejectedCompletionDoesNotPersistAnyState(string kind)
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var claim = state.Store.Claim("T-1", new("agent"), cancellationToken: Token);
        TaskReport[] acceptance = kind switch
        {
            "missing" => [new(1, "pass")],
            "duplicate" => [new(1, "pass"), new(1, "pass"), new(2, "pass")],
            "unknown" => [new(1, "pass"), new(2, "pass"), new(3, "pass")],
            "commit" => [new(1, "pass"), new(2, "pass")],
            _ => [new(1, "pass"), new(2, kind)],
        };
        var before = Snapshot(state.Database);
        FluentActions
            .Invoking(() =>
                state.Store.Complete(
                    "T-1",
                    new("agent", claim.Token),
                    new("summary", kind is "commit" ? "NOT_A_COMMIT" : "", acceptance),
                    Token
                )
            )
            .Should()
            .ThrowExactly<InvalidTaskCompletionException>();
        Snapshot(state.Database).Should().Be(before);
    }

    [Fact]
    public void ProposalCreationApprovalAndRejectionAreAtomicAndPreserveOrigin()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1")], "fixture", cancellationToken: Token);
        var proposal = state.Store.Propose(Definition("proposal") with { DependsOn = ["T-1"] }, "why", "claude", Token);
        state.Store.PendingProposals(Token).Should().Be(1);
        state.Store.List(cancellationToken: Token).Should().ContainSingle();
        var before = Snapshot(state.Database);
        FluentActions
            .Invoking(() =>
                state.Store.Approve(proposal.Id, proposal.Task with { DependsOn = ["T-99"] }, "", "human", Token)
            )
            .Should()
            .ThrowExactly<ArgumentException>();
        Snapshot(state.Database).Should().Be(before);
        var approved = state.Store.Approve(proposal.Id, null, "", "human", Token);
        approved.Task.Id.Should().Be("T-2");
        approved.Task.Status.Should().Be("backlog");
        approved.Task.Source.Should().Be("proposal:" + proposal.Id);
        state.Store.Events("T-2", Token)[0].Detail.Should().Contain("proposed by claude");
        before = Snapshot(state.Database);
        FluentActions
            .Invoking(() => state.Store.Approve(proposal.Id, null, "", "other", Token))
            .Should()
            .ThrowExactly<InvalidOperationException>();
        Snapshot(state.Database).Should().Be(before);
        var rejection = state.Store.Propose(Definition("proposal"), "why", "codex", Token);
        state.Store.Reject(rejection.Id, " no ", "human", Token).Status.Should().Be("rejected");
        state.Store.GetProposal(rejection.Id, Token).Note.Should().Be("no");
        state.Store.List(cancellationToken: Token).Count.Should().Be(2);
    }

    [Fact]
    public async Task McpProposalsApprovedOutsideHarnessAreApprovedAtOnceAndRefusalsLeaveNothing()
    {
        using var state = new State();
        state.Store.ImportBlueprints([new("M1", "Existing", "Its goal")], "fixture", cancellationToken: Token);
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> arguments) =>
            await client.CallToolAsync(tool, arguments, cancellationToken: Token);
        static Dictionary<string, object?> Task(string title, string? approvedBy, params string[] dependsOn)
        {
            var arguments = new Dictionary<string, object?>
            {
                ["title"] = title,
                ["goal"] = "the outcome",
                ["acceptance"] = new[] { "checked" },
                ["depends_on"] = dependsOn,
            };
            if (approvedBy is not null)
            {
                arguments["approved_by"] = approvedBy;
            }

            return arguments;
        }

        // approved outside harness: the task exists at once, recorded as approved externally
        var approved = await CallAsync("task_propose", Task("Approved by the board", " change board "));
        approved.IsError.Should().NotBe(true);
        var answer = approved.StructuredContent!.Value;
        var id = answer.GetProperty("task_id").GetString()!;
        answer.GetProperty("note").GetString().Should().StartWith("Approved externally by change board: task " + id);
        answer.GetProperty("note").GetString().Should().NotContain("Waiting for the user");
        var proposal = state.Store.GetProposal(answer.GetProperty("proposal").GetProperty("id").GetString()!, Token);
        (proposal.Status, proposal.DecidedBy, proposal.Result).Should().Be(("approved", "external: change board", id));
        proposal.DecidedAt.Should().NotBeEmpty();
        state.Store.Get(id, Token).Definition.Title.Should().Be("Approved by the board");
        state.Store.Events(id, Token)[0].Detail.Should().Contain("approved by external: change board");
        state.Store.PendingProposals(Token).Should().Be(0);

        // blank or left out: it waits, as before
        foreach (var blank in new[] { "  ", null })
        {
            var waiting = await CallAsync("task_propose", Task("Waits", blank));
            waiting.StructuredContent!.Value.GetProperty("note").GetString().Should().Contain("Waiting for the user");
            waiting.StructuredContent.Value.TryGetProperty("task_id", out _).Should().BeFalse();
        }

        state.Store.PendingProposals(Token).Should().Be(2);

        // refused as an approval would be: nothing is proposed or created
        var tasks = state.Store.List(cancellationToken: Token).Count;
        var proposals = state.Store.Proposals("", Token).Count;
        (await CallAsync("task_propose", Task("Unknown dependency", "change board", "T-404")))
            .IsError.Should()
            .BeTrue();
        state.Store.List(cancellationToken: Token).Count.Should().Be(tasks);
        state.Store.Proposals("", Token).Count.Should().Be(proposals);

        // blueprints: a new one made at once; one titled like an existing one needs merge or new
        var made = await CallAsync(
            "task_blueprint_propose",
            new()
            {
                ["title"] = "Planned",
                ["goal"] = "planned elsewhere",
                ["approved_by"] = "planning meeting",
            }
        );
        made.IsError.Should().NotBe(true);
        var blueprint = made.StructuredContent!.Value.GetProperty("blueprint_id").GetString()!;
        state
            .Store.Blueprints(Token)
            .Should()
            .Contain(b => b.Definition.Id == blueprint && b.Definition.Title == "Planned");
        made.StructuredContent.Value.GetProperty("note")
            .GetString()
            .Should()
            .StartWith("Approved externally by planning meeting");
        var same = new Dictionary<string, object?>
        {
            ["title"] = "Existing",
            ["goal"] = "restated",
            ["approved_by"] = "planning meeting",
        };
        var before = state.Store.BlueprintProposals("", Token).Count;
        (await CallAsync("task_blueprint_propose", same)).IsError.Should().BeTrue();
        state.Store.BlueprintProposals("", Token).Count.Should().Be(before);
        same["same_name"] = "merge";
        var merged = await CallAsync("task_blueprint_propose", same);
        merged.StructuredContent!.Value.GetProperty("blueprint_id").GetString().Should().Be("M1");
        state.Store.Blueprints(Token).Single(b => b.Definition.Id == "M1").Definition.Goal.Should().Be("restated");
        state.Store.BlueprintProposals("pending", Token).Should().BeEmpty();
    }

    [Fact]
    public async Task McpListsBlueprintsAndOnlyProposesNewOrChangedOnes()
    {
        using var state = new State();
        state.Store.ImportBlueprints(
            [new("M1", "One", "First goal", ["tested"], "kept")],
            "fixture",
            cancellationToken: Token
        );
        state.Store.Import([Definition("T-1") with { Blueprint = "M1" }], "fixture", cancellationToken: Token);
        await using var client = await StartAsync(state.Directory, "codex");
        var listed = await client.CallToolAsync("task_blueprints", cancellationToken: Token);
        listed.IsError.Should().NotBe(true);
        var one = listed.StructuredContent!.Value.GetProperty("blueprints").EnumerateArray().Single();
        one.GetProperty("id").GetString().Should().Be("M1");
        one.GetProperty("total").GetInt32().Should().Be(1);
        one.GetProperty("exit")[0].GetString().Should().Be("tested");

        async Task<CallToolResult> ProposeAsync(Dictionary<string, object?> arguments) =>
            await client.CallToolAsync("task_blueprint_propose", arguments, cancellationToken: Token);
        var created = await ProposeAsync(
            new()
            {
                ["title"] = "Two",
                ["goal"] = "Second goal",
                ["exit"] = new[] { "shipped" },
                ["reason"] = "why",
            }
        );
        created.IsError.Should().NotBe(true);
        var proposal = created.StructuredContent!.Value.GetProperty("proposal");
        proposal.GetProperty("id").GetString().Should().StartWith("bpr_");
        proposal.TryGetProperty("changes", out _).Should().BeFalse();
        var changed = await ProposeAsync(new() { ["blueprint"] = "M1", ["goal"] = "Restated goal" });
        changed.IsError.Should().NotBe(true);
        var restated = changed.StructuredContent!.Value.GetProperty("proposal");
        restated.GetProperty("changes").GetString().Should().Be("M1");
        restated.GetProperty("blueprint").GetProperty("title").GetString().Should().Be("One", "left out, it stays");
        restated.GetProperty("blueprint").GetProperty("notes").GetString().Should().Be("kept");
        (await ProposeAsync(new() { ["title"] = "No goal" })).IsError.Should().BeTrue();
        (await ProposeAsync(new() { ["blueprint"] = "M404", ["title"] = "x" })).IsError.Should().BeTrue();
        (await ProposeAsync(new() { ["milestone"] = "M1", ["notes"] = "former argument" }))
            .IsError.Should()
            .NotBe(true);

        state.Store.Blueprints(Token).Single().Definition.Goal.Should().Be("First goal", "agents only propose");
        var pending = state.Store.BlueprintProposals("pending", Token);
        pending.Should().HaveCount(3);
        pending.Should().OnlyContain(p => p.ProposedBy.StartsWith("codex", StringComparison.Ordinal));
        pending[^1].Definition.Notes.Should().Be("former argument");
    }

    [Fact]
    public async Task McpHintsLeadThroughInProgressAndReviewAndRecordASkippedReview()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1"), Definition("T-2")], "fixture", cancellationToken: Token);
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: Token);
            result.IsError.Should().NotBe(true);
            return result.StructuredContent!.Value;
        }

        static Dictionary<string, object?> Completion(string id, string token) =>
            new()
            {
                ["id"] = id,
                ["claim_token"] = token,
                ["summary"] = "done",
                ["acceptance"] = new[]
                {
                    new Dictionary<string, object?> { ["index"] = 1, ["result"] = "pass" },
                    new Dictionary<string, object?> { ["index"] = 2, ["result"] = "pass" },
                },
            };

        var claimed = await CallAsync("task_claim", new() { ["id"] = "T-1" });
        claimed.GetProperty("hint").GetString().Should().Contain("in_progress").And.Contain("review");
        var token = claimed.GetProperty("claim_token").GetString()!;
        foreach (var (status, next) in new[] { ("in_progress", "status review"), ("review", "task_complete") })
        {
            var updated = await CallAsync(
                "task_update",
                new()
                {
                    ["id"] = "T-1",
                    ["claim_token"] = token,
                    ["status"] = status,
                }
            );
            updated.GetProperty("task").GetProperty("status").GetString().Should().Be(status);
            updated.GetProperty("hint").GetString().Should().Contain(next);
        }

        var reviewed = await CallAsync("task_complete", Completion("T-1", token));
        reviewed.GetProperty("hint").GetString().Should().NotContain("skipped review");
        state.Store.Events("T-1", Token).Should().NotContain(e => e.Event == "review_skipped");

        token = (await CallAsync("task_claim", new() { ["id"] = "T-2" })).GetProperty("claim_token").GetString()!;
        var skipped = await CallAsync("task_complete", Completion("T-2", token));
        skipped.GetProperty("task").GetProperty("status").GetString().Should().Be("done");
        skipped.GetProperty("hint").GetString().Should().StartWith("This task skipped review");
        state
            .Store.Events("T-2", Token)
            .Should()
            .ContainSingle(e => e.Event == "review_skipped")
            .Which.Detail.Should()
            .Be("completed from claimed without a review step");
    }

    [Fact]
    public async Task McpEditsAnUnclaimedTaskAndDeletesOneOnlyWhenAskedAndFree()
    {
        using var state = new State();
        state.Store.Import(
            [Definition("T-1"), Definition("T-2", "T-1"), Definition("T-3"), Definition("T-4")],
            "fixture",
            cancellationToken: Token
        );
        await using var client = await StartAsync(state.Directory, "codex");
        Task<CallToolResult> CallAsync(string tool, Dictionary<string, object?> arguments) =>
            client.CallToolAsync(tool, arguments, cancellationToken: Token).AsTask();
        static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;

        var edited = await CallAsync(
            "task_edit",
            new()
            {
                ["id"] = "t-1",
                ["title"] = "Sharper title",
                ["acceptance"] = new[] { "only this" },
                ["priority"] = "high",
            }
        );
        edited.IsError.Should().NotBe(true, Text(edited));
        var task = state.Store.Get("T-1", Token);
        task.Definition.Title.Should().Be("Sharper title");
        task.Definition.Priority.Should().Be("high");
        task.Definition.Goal.Should().Be("verify execution", "a field left out keeps its value");
        task.Criteria.Select(a => a.Criterion).Should().Equal("only this");
        state
            .Store.Events("T-1", Token)
            .Should()
            .ContainSingle(e => e.Event == "definition_updated")
            .Which.Actor.Should()
            .StartWith("codex");

        (await CallAsync("task_claim", new() { ["id"] = "T-3" })).IsError.Should().NotBe(true);
        var before = Snapshot(state.Database);
        var cycle = await CallAsync("task_edit", new() { ["id"] = "T-1", ["depends_on"] = new[] { "T-2" } });
        cycle.IsError.Should().BeTrue();
        Text(cycle).Should().Contain("dependency cycle");
        Snapshot(state.Database).Should().Be(before, "a refused edit changes nothing");
        var waiting = await CallAsync("task_edit", new() { ["id"] = "T-2", ["title"] = "Not yet" });
        waiting.IsError.Should().NotBe(true, "a task waiting on its dependencies is unclaimed too: " + Text(waiting));
        state.Store.Get("T-2", Token).Definition.Title.Should().Be("Not yet");
        before = Snapshot(state.Database);
        var claimed = await CallAsync("task_edit", new() { ["id"] = "T-3", ["title"] = "Taken" });
        claimed.IsError.Should().BeTrue();
        Text(claimed).Should().Contain("status claimed");
        Snapshot(state.Database).Should().Be(before, "a refused edit changes nothing");

        var unasked = await CallAsync("task_delete", new() { ["id"] = "T-4", ["requested"] = " " });
        unasked.IsError.Should().BeTrue();
        Text(unasked).Should().Contain("user's request");
        var depended = await CallAsync("task_delete", new() { ["id"] = "T-1", ["requested"] = "delete T-1" });
        depended.IsError.Should().BeTrue();
        Text(depended).Should().Contain("T-2 depends on it");
        var held = await CallAsync("task_delete", new() { ["id"] = "T-3", ["requested"] = "delete T-3" });
        held.IsError.Should().BeTrue();
        Text(held).Should().Contain("release the claim");
        Snapshot(state.Database).Should().Be(before, "a refused delete changes nothing");

        var deleted = await CallAsync("task_delete", new() { ["id"] = "T-4", ["requested"] = "please delete T-4" });
        deleted.IsError.Should().NotBe(true, Text(deleted));
        deleted.StructuredContent!.Value.GetProperty("deleted").GetString().Should().Be("T-4");
        FluentActions.Invoking(() => state.Store.Get("T-4", Token)).Should().Throw<KeyNotFoundException>();
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("backlog")]
    public async Task McpRestatesAReadyAndABacklogTaskTheSameWay(string status)
    {
        using var state = new State();
        var task = Definition("T-2", status is "backlog" ? ["T-1"] : []) with
        {
            Validation = ["run the tests"],
            Notes = "keep me",
        };
        state.Store.Import([Definition("T-1"), task], "fixture", cancellationToken: Token);
        await using var client = await StartAsync(state.Directory, "codex");

        var edited = await client.CallToolAsync(
            "task_edit",
            new Dictionary<string, object?> { ["id"] = "t-2", ["title"] = "Restated" },
            cancellationToken: Token
        );

        edited.IsError.Should().NotBe(true, ((TextContentBlock)edited.Content[0]).Text);
        edited.StructuredContent!.Value.GetProperty("task").GetProperty("status").GetString().Should().Be(status);
        var stored = state.Store.Get("T-2", Token);
        stored.Status.Should().Be(status);
        stored.Definition.Id.Should().Be("T-2");
        stored.Definition.Title.Should().Be("Restated");
        stored.Definition.Goal.Should().Be("verify execution", "a field left out keeps its value");
        stored.Definition.DependsOn.Should().Equal(task.DependsOn);
        stored.Definition.Validation.Should().Equal("run the tests");
        stored.Definition.Notes.Should().Be("keep me");
        stored.Criteria.Select(a => a.Criterion).Should().Equal("one", "two");
        state
            .Store.Events("T-2", Token)
            .Should()
            .ContainSingle(e => e.Event == "definition_updated")
            .Which.Actor.Should()
            .StartWith("codex");
    }

    [Fact]
    public async Task McpRefusesToEditAClaimedStartedReviewedBlockedDeferredOrDoneTask()
    {
        using var state = new State();
        string[] ids = ["T-1", "T-2", "T-3", "T-4", "T-5", "T-6"];
        state.Store.Import(ids.Select(id => Definition(id)).ToArray(), "fixture", cancellationToken: Token);
        // the server reads the real time, so the claims' leases start from it too
        var store = new TaskStore(state.Database);
        TaskActor Claim(string id) => new("agent", store.Claim(id, new("agent"), cancellationToken: Token).Token);
        TaskActor human = new("human", Privileged: true);
        Claim("T-1");
        store.Update("T-2", Claim("T-2"), new("in_progress"), Token);
        store.Update("T-3", Claim("T-3"), new("review"), Token);
        store.Block("T-4", human, "stuck", Token);
        store.Defer("T-5", human, "later", Token);
        store.Complete("T-6", Claim("T-6"), new("completed", Acceptance: [new(1, "pass"), new(2, "pass")]), Token);
        await using var client = await StartAsync(state.Directory, "codex");
        var before = Snapshot(state.Database);

        string[] statuses = ["claimed", "in progress", "review", "blocked", "deferred", "done"];
        foreach (var (id, status) in ids.Zip(statuses))
        {
            var refused = await client.CallToolAsync(
                "task_edit",
                new Dictionary<string, object?> { ["id"] = id, ["title"] = "Taken" },
                cancellationToken: Token
            );
            refused.IsError.Should().BeTrue(status);
            ((TextContentBlock)refused.Content[0])
                .Text.Should()
                .Contain($"{id}: only a ready or backlog task can be edited (status {status})");
        }

        Snapshot(state.Database).Should().Be(before, "a refused edit changes nothing");
    }

    [Fact]
    public async Task McpEditOfDependenciesMovesATaskBetweenBacklogAndReady()
    {
        using var state = new State();
        state.Store.Import(
            [Definition("T-1"), Definition("T-2"), Definition("T-3", "T-2")],
            "fixture",
            cancellationToken: Token
        );
        await using var client = await StartAsync(state.Directory, "codex");
        Task<CallToolResult> EditAsync(string id, params string[] dependencies) =>
            client
                .CallToolAsync(
                    "task_edit",
                    new Dictionary<string, object?> { ["id"] = id, ["depends_on"] = dependencies },
                    cancellationToken: Token
                )
                .AsTask();
        static string Text(CallToolResult result) => ((TextContentBlock)result.Content[0]).Text;
        static string Status(CallToolResult result) =>
            result.StructuredContent!.Value.GetProperty("task").GetProperty("status").GetString()!;

        var waiting = await EditAsync("T-2", "T-1");
        waiting.IsError.Should().NotBe(true, Text(waiting));
        Status(waiting).Should().Be("backlog");
        state.Store.Get("T-2", Token).Status.Should().Be("backlog");

        // T-3 (backlog) waits for T-2, which now waits for T-1; T-1 is ready
        var before = Snapshot(state.Database);
        foreach (var id in new[] { "T-1", "T-2" })
        {
            var unknown = await EditAsync(id, "T-99");
            unknown.IsError.Should().BeTrue(id);
            Text(unknown).Should().Contain("depends on unknown task T-99");
            var cycle = await EditAsync(id, "T-3");
            cycle.IsError.Should().BeTrue(id);
            Text(cycle).Should().Contain("dependency cycle");
        }

        Snapshot(state.Database).Should().Be(before, "a refused edit changes nothing");

        var freed = await EditAsync("T-2");
        freed.IsError.Should().NotBe(true, Text(freed));
        Status(freed).Should().Be("ready");
        state.Store.Get("T-2", Token).Status.Should().Be("ready");
    }

    [Fact]
    public async Task MarkdownGoalsAndNotesRoundTripThroughMcpAndTheBacklogFile()
    {
        const string Markdown =
            "Do **this**:\n\n- `a: b` # not a comment\n- [a link](https://example.com)\n\n```yaml\nkey: value\n```";
        using var state = new State();
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<JsonElement> CallAsync(string tool, Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync(tool, arguments, cancellationToken: Token);
            result.IsError.Should().NotBe(true);
            return result.StructuredContent!.Value;
        }

        var blueprint = (
            await CallAsync(
                "task_blueprint_propose",
                new()
                {
                    ["title"] = "Markdown",
                    ["goal"] = Markdown,
                    ["notes"] = Markdown,
                    ["approved_by"] = "the user",
                }
            )
        )
            .GetProperty("blueprint_id")
            .GetString()!;
        var id = (
            await CallAsync(
                "task_propose",
                new()
                {
                    ["title"] = "Rendered",
                    ["goal"] = Markdown,
                    ["acceptance"] = new[] { "it renders" },
                    ["blueprint"] = blueprint,
                    ["approved_by"] = "the user",
                }
            )
        )
            .GetProperty("task_id")
            .GetString()!;

        (await CallAsync("task_get", new() { ["id"] = id }))
            .GetProperty("task")
            .GetProperty("goal")
            .GetString()
            .Should()
            .Be(Markdown);
        var listed = (await CallAsync("task_blueprints", new()))
            .GetProperty("blueprints")
            .EnumerateArray()
            .Single(b => b.GetProperty("id").GetString() == blueprint);
        listed.GetProperty("goal").GetString().Should().Be(Markdown);
        listed.GetProperty("notes").GetString().Should().Be(Markdown);

        var file = Path.Combine(state.Directory, "backlog.yaml");
        state.Store.Export(file, cancellationToken: Token);
        var exported = BacklogCodec.Read(file);
        exported.Tasks.Single(t => t.Id == id).Goal.Should().Be(Markdown);
        var written = BacklogCodec.Parse(
            BacklogCodec.Write(exported with { Blueprints = [new(blueprint, "Markdown", Markdown, [], Markdown)] })
        );
        written.Tasks.Single(t => t.Id == id).Goal.Should().Be(Markdown);
        written.Blueprints.Single().Goal.Should().Be(Markdown);
        written.Blueprints.Single().Notes.Should().Be(Markdown);
    }

    [Fact]
    public async Task TaskGetReturnsTheAgentSessionsThatWorkedOnTheTask()
    {
        using var state = new State();
        state.Store.Import(
            [Definition("T-1"), Definition("T-2"), Definition("T-3")],
            "fixture",
            cancellationToken: Token
        );
        var at = new DateTimeOffset(2026, 11, 8, 10, 0, 0, TimeSpan.Zero);
        state.Store.RecordSession("claude-code", "s-1", "T-1", HookTaskActions.Claim, at, Token);
        state.Store.RecordSession("claude-code", "s-1", "T-1", HookTaskActions.Complete, at.AddMinutes(12), Token);
        state.Store.RecordSession("claude-code", "s-3", "T-3", HookTaskActions.Claim, at, Token);
        using (var connection = state.Database.OpenConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                UPDATE agent_sessions SET cache_write_tokens=5,cache_write_1h_tokens=4,cost_usd=0.5,
                    cost_estimates='[{"model":"claude-opus-5-9","priced_as":"claude-opus-5"}]'
                WHERE session_id='s-3'
                """;
            (await command.ExecuteNonQueryAsync(Token)).Should().Be(1);
        }
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<JsonElement> GetAsync(string id)
        {
            var result = await client.CallToolAsync(
                "task_get",
                new Dictionary<string, object?> { ["id"] = id },
                cancellationToken: Token
            );
            result.IsError.Should().NotBe(true);
            return result.StructuredContent!.Value;
        }

        var session = (await GetAsync("T-1")).GetProperty("sessions").EnumerateArray().Should().ContainSingle().Subject;
        session.GetProperty("client").GetString().Should().Be("claude-code");
        session.GetProperty("session_id").GetString().Should().Be("s-1");
        session.GetProperty("origin").GetString().Should().Be("hook");
        session.GetProperty("status").GetString().Should().Be("completed");
        session.GetProperty("started_at").GetString().Should().Be("2026-11-08T10:00:00Z");
        session.GetProperty("ended_at").GetString().Should().Be("2026-11-08T10:12:00Z");
        session.TryGetProperty("cost_usd", out _).Should().BeFalse("no usage is known yet");
        (await GetAsync("T-2")).TryGetProperty("sessions", out _).Should().BeFalse("no session worked on it");
        var estimated = (await GetAsync("T-3")).GetProperty("sessions")[0];
        estimated.GetProperty("cache_write_1h_tokens").GetInt64().Should().Be(4);
        var estimate = estimated.GetProperty("cost_estimates").EnumerateArray().Should().ContainSingle().Subject;
        estimate.GetProperty("model").GetString().Should().Be("claude-opus-5-9");
        estimate.GetProperty("priced_as").GetString().Should().Be("claude-opus-5");
    }

    [Fact]
    public async Task ProposedTaskKeepsItsBlueprintNamedByIdIgnoringCaseOrByTitleOnceApproved()
    {
        using var state = new State();
        state.Store.CreateBlueprint(new("M1", "Code metrics", Exit: []), "fixture", Token);
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<JsonElement> ProposeAsync(string blueprint)
        {
            var result = await client.CallToolAsync(
                "task_propose",
                new Dictionary<string, object?>
                {
                    ["title"] = "Into " + blueprint,
                    ["goal"] = "Belongs to a blueprint",
                    ["acceptance"] = new[] { "Grouped" },
                    ["blueprint"] = blueprint,
                },
                cancellationToken: Token
            );
            result.IsError.Should().NotBe(true);
            return result.StructuredContent!.Value;
        }

        foreach (var named in new[] { "M1", "m1", "code METRICS" })
        {
            var proposed = await ProposeAsync(named);
            proposed.GetProperty("note").GetString().Should().StartWith("Waiting for the user");
            var id = proposed.GetProperty("proposal").GetProperty("id").GetString()!;
            state.Store.Approve(id, null, "", "human", Token).Task.Definition.Blueprint.Should().Be("M1", named);
        }

        var unknown = await ProposeAsync("M9");
        unknown.GetProperty("note").GetString().Should().StartWith("No blueprint M9 exists");
        var created = state.Store.Approve(
            unknown.GetProperty("proposal").GetProperty("id").GetString()!,
            null,
            "",
            "human",
            Token
        );
        created.Task.Definition.Blueprint.Should().Be("M9");
    }

    [Fact]
    public async Task McpTaskToolsTakeBlueprintsAndStillAcceptTheFormerMilestoneArgument()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1") with { Blueprint = "M1" }], "fixture", cancellationToken: Token);
        await using var client = await StartAsync(state.Directory, "codex");
        async Task<JsonElement> NextAsync(Dictionary<string, object?> arguments)
        {
            var result = await client.CallToolAsync("task_next", arguments, cancellationToken: Token);
            result.IsError.Should().NotBe(true);
            return result.StructuredContent!.Value.GetProperty("task");
        }

        (await NextAsync(new() { ["blueprint"] = "M1" })).GetProperty("blueprint").GetString().Should().Be("M1");
        (await NextAsync(new() { ["milestone"] = "M1" })).GetProperty("id").GetString().Should().Be("T-1");
        (await NextAsync(new() { ["milestone"] = "M2" })).ValueKind.Should().Be(JsonValueKind.Null);
        var both = await client.CallToolAsync(
            "task_next",
            new Dictionary<string, object?> { ["blueprint"] = "M1", ["milestone"] = "M1" },
            cancellationToken: Token
        );
        both.IsError.Should().BeTrue();
        var proposed = await client.CallToolAsync(
            "task_propose",
            new Dictionary<string, object?>
            {
                ["title"] = "Proposed",
                ["goal"] = "Former argument name",
                ["acceptance"] = new[] { "Kept" },
                ["milestone"] = "M1",
            },
            cancellationToken: Token
        );
        proposed.IsError.Should().NotBe(true);
        state.Store.Proposals(cancellationToken: Token).Should().ContainSingle().Which.Task.Blueprint.Should().Be("M1");
    }

    [Fact]
    public async Task IndependentMcpProcessesCompeteForOneClaimAndAtomicallyDrainNextTasks()
    {
        using var state = new State();
        state.Store.Import([Definition("T-1"), Definition("T-2", "T-1")], "fixture", cancellationToken: Token);
        List<McpClient> clients = [];
        try
        {
            for (var i = 0; i < 4; i++)
            {
                clients.Add(await StartAsync(state.Directory, "same-client"));
            }

            var attempts = await Task.WhenAll(
                clients.Select(c =>
                    c.CallToolAsync(
                            "task_claim",
                            new Dictionary<string, object?> { ["id"] = "T-1" },
                            cancellationToken: Token
                        )
                        .AsTask()
                )
            );
            var winnerIndex = Array.FindIndex(attempts, r => r.IsError is not true);
            attempts.Where(result => result.IsError is not true).Should().ContainSingle();
            var leaseToken = attempts[winnerIndex].StructuredContent!.Value.GetProperty("claim_token").GetString()!;
            state.Store.Get("T-1", Token).Claimant.Should().Be("same-client fixture");
            var before = Snapshot(state.Database);
            var malformed = await clients[0]
                .CallToolAsync(
                    "task_complete",
                    new Dictionary<string, object?>
                    {
                        ["id"] = "T-1",
                        ["claim_token"] = leaseToken,
                        ["summary"] = "done",
                        ["acceptance"] = new object[]
                        {
                            new
                            {
                                index = 1,
                                result = "pass",
                                unexpected = true,
                            },
                        },
                    },
                    cancellationToken: Token
                );
            malformed.IsError.Should().BeTrue();
            Snapshot(state.Database).Should().Be(before);
            var invalid = await clients[(winnerIndex + 1) % clients.Count]
                .CallToolAsync(
                    "task_complete",
                    new Dictionary<string, object?>
                    {
                        ["id"] = "T-1",
                        ["claim_token"] = "wrong",
                        ["summary"] = "done",
                    },
                    cancellationToken: Token
                );
            invalid.IsError.Should().BeTrue();
            Snapshot(state.Database).Should().Be(before);
            var complete = await clients[winnerIndex]
                .CallToolAsync(
                    "task_complete",
                    new Dictionary<string, object?>
                    {
                        ["id"] = "T-1",
                        ["claim_token"] = leaseToken,
                        ["summary"] = "done",
                        ["acceptance"] = new[]
                        {
                            new { index = 1, result = "pass" },
                            new { index = 2, result = "pass" },
                        },
                        ["validation"] = new object[] { "test passed" },
                    },
                    cancellationToken: Token
                );
            complete.IsError.Should().NotBe(true);
            complete.StructuredContent!.Value.GetProperty("unlocked")[0].GetString().Should().Be("T-2");
            var next = await Task.WhenAll(
                clients.Select(c =>
                    c.CallToolAsync(
                            "task_next",
                            new Dictionary<string, object?> { ["claim"] = true },
                            cancellationToken: Token
                        )
                        .AsTask()
                )
            );
            next.Should().AllSatisfy(r => r.IsError.Should().NotBe(true));
            next.Where(result => result.StructuredContent!.Value.GetProperty("task").ValueKind is JsonValueKind.Object)
                .Should()
                .ContainSingle();
            next.Count(r => r.StructuredContent!.Value.GetProperty("task").ValueKind is JsonValueKind.Null)
                .Should()
                .Be(3);
            state.Store.Events("T-2", Token).Where(item => item.Event is "claimed").Should().ContainSingle();
        }
        finally
        {
            foreach (var client in clients)
            {
                await client.DisposeAsync();
            }
        }
    }

    private static Task<McpClient> StartAsync(string root, string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Harness.slnx")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull();
#if DEBUG
        const string Configuration = "Debug";
#else
        const string Configuration = "Release";
#endif
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment["HARNESS_CONFIG_DIR"] = Path.Combine(root, "config");
        return McpClient.CreateAsync(
            new StdioClientTransport(
                new StdioClientTransportOptions
                {
                    Command = "dotnet",
                    Arguments =
                    [
                        Path.Combine(
                            directory.FullName,
                            "src",
                            "Harness.Cli",
                            "bin",
                            Configuration,
                            TestDirectory.TargetFramework,
                            "harness.dll"
                        ),
                        "mcp",
                        "--project",
                        root,
                    ],
                    WorkingDirectory = root,
                    EnvironmentVariables = environment,
                    InheritEnvironmentVariables = false,
                }
            ),
            new McpClientOptions
            {
                ClientInfo = new Implementation { Name = name, Version = "fixture" },
                ProtocolVersion = "2025-06-18",
            },
            cancellationToken: Token
        );
    }

    [SuppressMessage(
        "Security",
        "CA2100:Review SQL queries for security vulnerabilities",
        Justification = "Only constant fixture queries are executed."
    )]
    private static string Snapshot(HarnessDatabase database)
    {
        using var c = database.OpenConnection();
        List<object?[]> rows = [];
        foreach (
            var sql in new[]
            {
                "SELECT * FROM tasks ORDER BY id",
                "SELECT * FROM task_dependencies ORDER BY task_id,depends_on",
                "SELECT * FROM task_acceptance ORDER BY task_id,idx",
                "SELECT * FROM task_events ORDER BY id",
                "SELECT * FROM task_proposals ORDER BY id",
            }
        )
        {
            using var command = c.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                rows.Add(
                    Enumerable
                        .Range(0, reader.FieldCount)
                        .Select(i => reader.IsDBNull(i) ? null : reader.GetValue(i))
                        .ToArray()
                );
            }
        }
        return JsonSerializer.Serialize(rows);
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan duration) => _now += duration;
    }

    private sealed class State : IDisposable
    {
        public State()
        {
            Directory = Path.Combine(Path.GetTempPath(), "harness-task-execution-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            Database = HarnessDatabase.Open(
                Path.Combine(Directory, ".harness", "harness.db"),
                cancellationToken: Token
            );
            Store = new(Database, Clock);
        }

        public string Directory { get; }
        public HarnessDatabase Database { get; }
        public TaskStore Store { get; }
        public Clock Clock { get; } = new();

        public void Dispose()
        {
            Database.Dispose();
            TestDirectory.Delete(Directory);
        }
    }
}
