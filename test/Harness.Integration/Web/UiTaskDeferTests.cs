using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Tasks;
using Harness.Infrastructure.Tasks;
using Harness.Integration.Sync;
using Harness.Ui.Api;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// harness ui's Defer and Bring back (TASK-0337) over a real server: the statuses each takes, what is refused (a task
/// claimed meanwhile with it, which keeps its claim), and the audit trail beside 'harness tasks defer' and 'ready'.
/// </summary>
public sealed class UiTaskDeferTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TaskOrigin Origin = new("test", "test", "fixture");
    private static readonly TaskActor Agent = new("claude-code");

    [Fact]
    public async Task ReadyBacklogAndBlockedTasksAreDeferredAndComeBackReadyOrWaiting()
    {
        using var fixture = await SyncFixture.CreateAsync();
        using var database = fixture.Database();
        var store = new TaskStore(database);
        Add(store, "UI-0001");
        Add(store, "UI-0002", "UI-0001");
        Add(store, "UI-0003");
        store.Block("UI-0003", new("human:x", Privileged: true), "waits for a key", Token);
        await using var server = await UiFixture.StartAsync(fixture);
        using var http = new HttpClient { BaseAddress = server.Client.BaseAddress };
        var api = new HarnessApi(http) { Origin = server.Client.BaseAddress!.GetLeftPart(UriPartial.Authority) };
        var id = UiWriteTests.ProjectId(fixture);

        foreach (var (task, from) in new[] { ("UI-0001", "ready"), ("UI-0002", "backlog"), ("UI-0003", "blocked") })
        {
            store.Get(task, Token).Status.Should().Be(from);
            await api.DeferTaskAsync(id, task, "not this quarter", Token);
            var deferred = store.Get(task, Token);
            (deferred.Status, deferred.BlockedReason).Should().Be(("deferred", "not this quarter"), task);
        }

        // UI-0002 still waits for UI-0001, which is deferred
        (await api.ResumeTaskAsync(id, "UI-0002", Token)).Should().Be("backlog");
        (await api.ResumeTaskAsync(id, "UI-0001", Token)).Should().Be("ready");
        (await api.ResumeTaskAsync(id, "UI-0003", Token)).Should().Be("ready");
        store.Get("UI-0002", Token).Status.Should().Be("backlog");
        store.Get("UI-0001", Token).BlockedReason.Should().BeEmpty();
    }

    [Fact]
    public async Task AMissingReasonOtherStatusesAndAClaimMadeMeanwhileAreRefusedAndNothingChanges()
    {
        using var fixture = await SyncFixture.CreateAsync();
        using var database = fixture.Database();
        var store = new TaskStore(database);
        Add(store, "UI-0001");
        Add(store, "UI-0002");
        Add(store, "UI-0003");
        Add(store, "UI-0004");
        Add(store, "UI-0006");
        store.Import(
            [
                new TaskDefinition
                {
                    Id = "UI-0005",
                    Title = "Done",
                    Status = "done",
                },
            ],
            "fixture",
            cancellationToken: Token
        );
        await using var server = await UiFixture.StartAsync(fixture);
        var root = Root(fixture);

        foreach (var body in new[] { "{}", """{"reason":""}""", """{"reason":"  "}""" })
        {
            (await RefusedAsync(server.Client, root + "UI-0001/defer", body))
                .Should()
                .Be("UI-0001: deferring requires a reason");
        }
        store.Get("UI-0001", Token).Status.Should().Be("ready");

        // the dialog showed them ready; an agent claims them before the reason is sent
        var claims = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (
            var (task, status) in new[] { ("UI-0002", "claimed"), ("UI-0003", "in_progress"), ("UI-0004", "review") }
        )
        {
            var claim = store.Claim(task, Agent, cancellationToken: Token).Task;
            if (status is not "claimed")
            {
                store.Update(task, Agent with { Token = claim.ClaimToken }, new() { Status = status }, Token);
            }
            claims[task] = claim.ClaimToken;
        }
        foreach (var (task, token) in claims)
        {
            var before = store.Get(task, Token);
            var events = store.Events(task, Token).Count;
            (await RefusedAsync(server.Client, root + task + "/defer", """{"reason":"later"}"""))
                .Should()
                .Be(
                    $"{task}: claude-code has claimed it (status {before.Status.Replace('_', ' ')}), "
                        + "so it cannot be deferred; the claim is kept and nothing changed"
                );
            var after = store.Get(task, Token);
            (after.Status, after.ClaimToken, after.LeaseUntil, after.UpdatedAt)
                .Should()
                .Be((before.Status, token, before.LeaseUntil, before.UpdatedAt));
            store.Events(task, Token).Should().HaveCount(events);
            (await RefusedAsync(server.Client, root + task + "/resume", "{}"))
                .Should()
                .Contain("not deferred any more");
        }

        (await RefusedAsync(server.Client, root + "UI-0005/defer", """{"reason":"later"}"""))
            .Should()
            .Be("UI-0005: status transition not allowed: done -> deferred");
        store.Defer("UI-0001", new("human:x", Privileged: true), "first", Token);
        (await RefusedAsync(server.Client, root + "UI-0001/defer", """{"reason":"again"}"""))
            .Should()
            .Contain("deferred -> deferred");
        store.Get("UI-0001", Token).BlockedReason.Should().Be("first");

        // blocked meanwhile: Bring back is for deferred tasks only, though 'harness tasks ready' unblocks too
        store.Block("UI-0006", new("human:x", Privileged: true), "waits", Token);
        (await RefusedAsync(server.Client, root + "UI-0006/resume", "{}"))
            .Should()
            .Be("UI-0006: not deferred any more (status blocked); nothing changed");
        store.Get("UI-0006", Token).Status.Should().Be("blocked");
        (await RefusedAsync(server.Client, root + "UI-0404/defer", """{"reason":"x"}"""))
            .Should()
            .Contain("task not found");

        // protected as every write of harness ui
        using var request = UiWriteTests.Request(server.Client, root + "UI-0006/defer", """{"reason":"x"}""");
        request.Headers.Remove("X-Harness-UI");
        using var response = await server.Client.SendAsync(request, Token);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task TheAuditTrailReadsAsTheCommandsRecordIt()
    {
        using var fixture = await SyncFixture.CreateAsync();
        using var database = fixture.Database();
        var store = new TaskStore(database);
        Add(store, "UI-0001");
        Add(store, "UI-0002");
        await using var server = await UiFixture.StartAsync(fixture);
        var root = Root(fixture);
        async Task HarnessAsync(params string[] args)
        {
            var (code, _, error) = await fixture.ProcessAsync(
                "dotnet",
                [UiFixture.CliPath, "tasks", .. args, "--project", fixture.Root]
            );
            code.Should().Be(0, error);
        }

        await HarnessAsync("defer", "UI-0001", "--reason", "not this quarter");
        await HarnessAsync("ready", "UI-0001");
        await UiWriteTests.PostAsync(server.Client, root + "UI-0002/defer", """{"reason":"not this quarter"}""");
        await UiWriteTests.PostAsync(server.Client, root + "UI-0002/resume", "{}");

        (string, string, string, string, string)[] Trail(string task) =>
            [.. store.Events(task, Token).Select(e => (e.Event, e.From, e.To, e.Actor, e.Detail))];
        var byCommand = Trail("UI-0001");
        Trail("UI-0002").Should().Equal(byCommand);
        byCommand.Select(e => e.Item1).Should().Equal("created", "unlocked", "status", "resumed", "unlocked");
        byCommand[2].Item4.Should().StartWith("human");
    }

    private static void Add(TaskStore store, string id, params string[] dependencies) =>
        store.Create(
            new TaskDefinition
            {
                Id = id,
                Title = id,
                DependsOn = dependencies,
            },
            "",
            Origin,
            Token
        );

    private static string Root(SyncFixture fixture) => $"/api/projects/{UiWriteTests.ProjectId(fixture)}/tasks/";

    private static async Task<string> RefusedAsync(HttpClient client, string path, string json)
    {
        using var request = UiWriteTests.Request(client, path, json);
        using var response = await client.SendAsync(request, Token);
        var body = await response.Content.ReadAsStringAsync(Token);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, path + " " + body);
        return JsonNode.Parse(body)!["error"]!.GetValue<string>();
    }
}
