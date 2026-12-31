using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Core.Telemetry;
using Harness.Infrastructure.Scm;
using Harness.Infrastructure.Telemetry;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>A project's SCM card endpoints (TASK-0132): read, choose and test, with the scm_ call statistics.</summary>
public sealed class UiScmProjectTests
{
    private const string Good = "glpat-good-token-0123456789";
    private const string Renewed = "glpat-renewed-token-1357924680";
    private const string Bad = "glpat-wrong-token-9876543210";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A project whose origin is on the fake GitLab, served there by 'work' (good token) and 'bot' (bad).</summary>
    internal static async Task<(SyncFixture Fixture, FakeGitlabServer Gitlab)> TwoConnectionsAsync()
    {
        var fixture = await SyncFixture.CreateAsync();
        var gitlab = new FakeGitlabServer(
            Good,
            new Dictionary<string, string>
            {
                ["GET /api/v4/projects/group%2Frepo"] =
                    """{"id":5,"path_with_namespace":"group/repo","name":"repo","visibility":"private"}""",
            }
        );
        await fixture.GitAsync("remote", "add", "origin", gitlab.Url + "/group/repo.git");
        var store = ScmConfigurationFile.ForGlobal(Path.Combine(fixture.Global, "config.toml"));
        await store.AddAsync(new("work", "gitlab", gitlab.Url, Good, null), Token);
        await store.AddAsync(new("bot", "gitlab", gitlab.Url, Bad, null), Token);
        using var database = fixture.Database();
        var telemetry = new TelemetryStore(database);
        var now = DateTimeOffset.UtcNow;
        telemetry.RecordTool(
            new ToolObservation(now.AddHours(-2), "scm_get_merge_request_diff", "", "claude-code", 120, 900, false),
            Token
        );
        telemetry.RecordTool(
            new ToolObservation(now.AddHours(-1), "scm_get_merge_request_diff", "", "claude-code", 90, 800, false),
            Token
        );
        telemetry.RecordTool(
            new ToolObservation(
                now.AddMinutes(-30),
                "scm_add_merge_request_comment",
                "",
                "claude-code",
                300,
                100,
                false,
                "forbidden"
            ),
            Token
        );
        telemetry.RecordTool(
            new ToolObservation(now.AddMinutes(-20), "get_context", "", "claude-code", 40, 5000, false),
            Token
        );
        return (fixture, gitlab);
    }

    [Fact]
    public async Task TheCardChoosesAmongConnectionsForOneServerTestsItAndCountsTheScmCalls()
    {
        var (fixture, gitlab) = await TwoConnectionsAsync();
        using var _ = fixture;
        await using var __ = gitlab;
        await using var server = await UiFixture.StartAsync(fixture);
        var id = UiWriteTests.ProjectId(fixture);
        var path = $"/api/projects/{id}/scm";

        var card = JsonNode.Parse(await server.Client.GetStringAsync(path + "?days=7", Token))!;
        card["configured"]!.GetValue<bool>().Should().BeTrue();
        card["scm"]!["status"]!.GetValue<string>().Should().Be("ambiguous");
        card["candidates"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).Should().Equal("work", "bot");
        card["candidates"]![0]!["token"]!.GetValue<string>().Should().StartWith("token ****");
        card.ToJsonString().Should().NotContain(Good).And.NotContain(Bad);
        var stats = card["stats"]!;
        stats["days"]!.GetValue<int>().Should().Be(7);
        stats["tools"]!
            .AsArray()
            .Select(t => (t!["tool"]!.GetValue<string>(), t["calls"]!.GetValue<int>(), t["errors"]!.GetValue<int>()))
            .Should()
            .Equal(("scm_get_merge_request_diff", 2, 0), ("scm_add_merge_request_comment", 1, 1));
        stats["trend"]!["days"]!.AsArray().Sum(d => d!["calls"]!.GetValue<int>()).Should().Be(3);

        var chosen = await UiWriteTests.PostAsync(server.Client, path + "/choice", """{"name":"work"}""");
        chosen["scm"]!["status"]!.GetValue<string>().Should().Be("matched");
        chosen["scm"]!["source"]!.GetValue<string>().Should().Be("machine");
        chosen["choice"]!.GetValue<string>().Should().Be("work");
        chosen["chosen"]!.GetValue<string>().Should().Be("chosen on this machine");
        ScmConfigurationFile
            .ForGlobal(Path.Combine(fixture.Global, "config.toml"))
            .ChoiceFor(Path.Combine(fixture.Root, ".git"))
            .Should()
            .Be("work");

        var tested = (await UiWriteTests.PostAsync(server.Client, path + "/test", "{}"))["test"]!;
        tested["test"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        tested["test"]!["user"]!.GetValue<string>().Should().Be("reviewer");
        tested["project"]!["level"]!.GetValue<string>().Should().Be("ok");
        tested["project"]!["detail"]!.GetValue<string>().Should().Contain("reachable (group/repo)");
        JsonNode.Parse(await server.Client.GetStringAsync(path, Token))!["last_test"]!["name"]!
            .GetValue<string>()
            .Should()
            .Be("work");

        await UiWriteTests.PostAsync(server.Client, path + "/choice", """{"name":"bot"}""");
        var rejected = (await UiWriteTests.PostAsync(server.Client, path + "/test", "{}"))["test"]!;
        rejected["test"]!["failure"]!.GetValue<string>().Should().Be("unauthorized");
        rejected.ToJsonString().Should().NotContain(Bad);

        var automatic = await UiWriteTests.PostAsync(server.Client, path + "/choice", """{"name":""}""");
        automatic["scm"]!["status"]!.GetValue<string>().Should().Be("ambiguous");
        automatic["choice"].Should().BeNull();

        using (var unknown = UiWriteTests.Request(server.Client, path + "/choice", """{"name":"nope"}"""))
        using (var response = await server.Client.SendAsync(unknown, Token))
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!["error"]!
                .GetValue<string>()
                .Should()
                .Contain("No SCM is named 'nope'");
        }

        using (var noTest = UiWriteTests.Request(server.Client, path + "/test", "{}"))
        using (var response = await server.Client.SendAsync(noTest, Token))
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!["error"]!
                .GetValue<string>()
                .Should()
                .Contain("matches several SCMs");
        }

        // the write protection of every harness ui write applies
        using (var foreign = UiWriteTests.Request(server.Client, path + "/choice", """{"name":"work"}"""))
        {
            foreign.Headers.Remove("X-Harness-UI");
            using var response = await server.Client.SendAsync(foreign, Token);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        // [scm] name in the project's configuration decides, and the card says so
        Directory.CreateDirectory(Path.Combine(fixture.Root, ".harness"));
        await File.WriteAllTextAsync(
            Path.Combine(fixture.Root, ".harness", "config.toml"),
            "[scm]\nname = \"bot\"\n",
            Token
        );
        var configured = JsonNode.Parse(await server.Client.GetStringAsync(path, Token))!;
        configured["config_name"]!.GetValue<string>().Should().Be("bot");
        configured["scm"]!["source"]!.GetValue<string>().Should().Be("config");
        configured["scm"]!["name"]!.GetValue<string>().Should().Be("bot");
    }

    [Fact]
    public async Task ATestStoresTheTokensExpiryForTheListAndTheCard()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var date = DateTimeOffset.UtcNow.AddDays(5).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var gitlab = new FakeGitlabServer(
            Good,
            new Dictionary<string, string>
            {
                ["GET /api/v4/personal_access_tokens/self"] = $$"""{"scopes":["read_api"],"expires_at":"{{date}}"}""",
            }
        );
        await fixture.GitAsync("remote", "add", "origin", gitlab.Url + "/group/repo.git");
        await using var server = await UiFixture.StartAsync(fixture);
        var form = $$"""{"name":"expiring","type":"gitlab","url":"{{gitlab.Url}}","token":"{{Good}}"}""";
        async Task<JsonNode> StoredAsync() =>
            JsonNode.Parse(await server.Client.GetStringAsync("/api/scm", Token))!["scm"]![0]!["expiry"]!;

        // tested before it is saved: there is nothing to keep the date with
        var typed = (await UiWriteTests.PostAsync(server.Client, "/api/scm/test", form))["test"]!;
        typed["access"]!["level"]!.GetValue<string>().Should().Be("read_only");
        typed["access"]!["summary"]!.GetValue<string>().Should().Contain("`api` is missing");
        typed["note"]!.GetValue<string>().Should().Contain("role");
        await UiWriteTests.PostAsync(server.Client, "/api/scm", form);
        (await StoredAsync())["state"]!.GetValue<string>().Should().Be("unknown");

        await UiWriteTests.PostAsync(server.Client, "/api/scm/test", """{"name":"expiring"}""");
        var stored = await StoredAsync();
        (stored["state"]!.GetValue<string>(), stored["date"]!.GetValue<string>(), stored["warn"]!.GetValue<bool>())
            .Should()
            .Be(("expires", date, true));
        var card = JsonNode.Parse(
            await server.Client.GetStringAsync($"/api/projects/{UiWriteTests.ProjectId(fixture)}/scm", Token)
        )!;
        card["expiry"]!["date"]!.GetValue<string>().Should().Be(date);
        (stored.ToJsonString() + typed.ToJsonString() + card.ToJsonString()).Should().NotContain(Good);
        gitlab.Requests.Should().OnlyContain(request => request.Method == "GET");
    }

    /// <summary>harness ui with 'work', a tested GitLab connection whose token expires in five days.</summary>
    private static async Task<UiFixture> ExpiringAsync(SyncFixture fixture, FakeGitlabServer gitlab)
    {
        await StoreOf(fixture).AddAsync(new("work", "gitlab", gitlab.Url, Good, null), Token);
        var server = await UiFixture.StartAsync(fixture);
        await UiWriteTests.PostAsync(server.Client, "/api/scm/test", """{"name":"work"}""");
        return server;
    }

    private static ScmConfigurationFile StoreOf(SyncFixture fixture) =>
        ScmConfigurationFile.ForGlobal(Path.Combine(fixture.Global, "config.toml"));

    private static string Day(int days) =>
        DateTimeOffset.UtcNow.AddDays(days).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static Dictionary<string, string> Expiring() =>
        new() { ["GET /api/v4/personal_access_tokens/self"] = $$"""{"scopes":["api"],"expires_at":"{{Day(5)}}"}""" };

    private static int Rotations(FakeGitlabServer gitlab) => gitlab.Requests.Count(r => r.Method == "POST");

    [Fact]
    public async Task ARenewalStoresAndTestsTheNewTokenAndNeverAnswersIt()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var gitlab = new FakeGitlabServer(Good, Expiring()) { NextToken = Renewed };
        await using var server = await ExpiringAsync(fixture, gitlab);
        var before = await server.Client.GetStringAsync("/api/scm", Token);
        JsonNode.Parse(before)!["scm"]![0]!["renew_until"]!.GetValue<string>().Should().Be(Day(364));

        var answer = await UiWriteTests.PostAsync(
            server.Client,
            "/api/scm/work/renew",
            $$"""{"expires_at":"{{Day(90)}}"}"""
        );

        answer["state"]!.GetValue<string>().Should().Be("renewed");
        gitlab.Requests.Single(r => r.Method == "POST").Body.Should().Be($$"""{"expires_at":"{{Day(90)}}"}""");
        StoreOf(fixture).Resolve("work").Token.Should().Be(Renewed);
        var after = await server.Client.GetStringAsync("/api/scm", Token);
        JsonNode.Parse(after)!["scm"]![0]!["last_test"]!["ok"]!.GetValue<bool>().Should().BeTrue();
        gitlab.Requests.Last().Token.Should().Be(Renewed, "the new token is what was tested");
        var printed = await server.StopAsync();
        var file = await File.ReadAllTextAsync(Path.Combine(fixture.Global, "scm.toml"), Token);
        (before + answer.ToJsonString() + after + printed).Should().NotContain(Good).And.NotContain(Renewed);
        file.Should().NotContain(Good).And.NotContain(Renewed);
    }

    [Fact]
    public async Task ARefusedDateIsAnsweredWithGitlabsReasonAndTheTokenStays()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var gitlab = new FakeGitlabServer(Good, Expiring());
        await using var server = await ExpiringAsync(fixture, gitlab);

        var answer = await UiWriteTests.PostAsync(
            server.Client,
            "/api/scm/work/renew",
            $$"""{"expires_at":"{{Day(900)}}"}"""
        );

        answer["state"]!.GetValue<string>().Should().Be("refused");
        answer["message"]!.GetValue<string>().Should().Contain("Expiration date must be before 2027-12-31");
        StoreOf(fixture).Resolve("work").Token.Should().Be(Good);
        Rotations(gitlab).Should().Be(1);
    }

    private static async Task RenewAsync(HttpClient client, CancellationToken token)
    {
        using var request = UiWriteTests.Request(client, "/api/scm/work/renew", $$"""{"expires_at":"{{Day(90)}}"}""");
        using var response = await client.SendAsync(request, token);
    }

    [Fact]
    public async Task ARenewalWhosePageIsClosedStillSavesTheNewToken()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var gitlab = new FakeGitlabServer(Good, Expiring())
        {
            NextToken = Renewed,
            Replaced = () =>
            {
                replaced.SetResult();
                return gone.Task;
            },
        };
        await using var server = await ExpiringAsync(fixture, gitlab);
        using var tab = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var renewing = RenewAsync(server.Client, tab.Token);
        await Task.WhenAny(replaced.Task, renewing);

        await tab.CancelAsync();
        await FluentActions.Awaiting(() => renewing).Should().ThrowAsync<OperationCanceledException>();
        // the server has seen the connection close once it answers another one
        await server.Client.GetStringAsync("/api/scm", Token);
        gone.SetResult();

        // the renewal holds the lock until the new token is saved
        await StoreOf(fixture).UnlockedAsync(TimeSpan.FromSeconds(30));
        StoreOf(fixture).Resolve("work").Token.Should().Be(Renewed);
        Rotations(gitlab).Should().Be(1);
    }

    [Fact]
    public async Task ANewTokensLinksComeForEachLevelOnTheTypedServer()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(fixture);

        async Task<(HttpStatusCode Status, JsonNode Body)> AskAsync(string type, string url)
        {
            using var response = await server.Client.GetAsync(
                $"/api/scm/new-token?type={type}&url={Uri.EscapeDataString(url)}",
                Token
            );
            return (response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync(Token))!);
        }

        var levels = (await AskAsync("forgejo", "https://git.example.com/sub/")).Body["levels"]!.AsArray();
        levels.Select(l => (string)l!["level"]!).Should().Equal("read_only", "read_write");
        ((string)levels[1]!["link"]!)
            .Should()
            .Be(
                "https://git.example.com/sub/user/settings/applications/tokens/new?name=harness&resource=all"
                    + "&scope=read:user&scope=write:repository&scope=write:issue"
            );
        ((string)levels[1]!["page"]!).Should().Be("https://git.example.com/sub/user/settings/applications");

        (await AskAsync("github", "https://github.com")).Body["levels"]!.AsArray().Should().BeEmpty();
        foreach (var url in new[] { "", "nope", "ftp://h", "javascript:alert(1)", "https://me:glpat-x@h" })
        {
            (await AskAsync("gitlab", url)).Status.Should().Be(HttpStatusCode.BadRequest, url);
        }
    }

    [Fact]
    public async Task WithoutAnyScmTheCardSaysSo()
    {
        using var fixture = await SyncFixture.CreateAsync();
        await using var server = await UiFixture.StartAsync(fixture);

        var card = JsonNode.Parse(
            await server.Client.GetStringAsync($"/api/projects/{UiWriteTests.ProjectId(fixture)}/scm", Token)
        )!;

        card["configured"]!.GetValue<bool>().Should().BeFalse();
        card["scm"]!["status"]!.GetValue<string>().Should().Be("no_scm");
        card["stats"]!["tools"]!.AsArray().Should().BeEmpty();
    }
}
