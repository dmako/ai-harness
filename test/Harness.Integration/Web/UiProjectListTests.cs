using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>GET /api/projects answers without waiting for a program outside harness (TASK-0294).</summary>
[Collection("Provider processes")]
public sealed class UiProjectListTests
{
    private const int Extra = 5;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheListReadsAutoIndexOncePerCommandWithoutWaitingAndShowsItsWarningWhenItArrives()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var shared = new FakeCodebaseMemory(Path.Combine(fixture.Global, "shared"), "false");
        var own = new FakeCodebaseMemory(Path.Combine(fixture.Global, "own"), "true");
        Directory.CreateDirectory(fixture.Global);
        await File.AppendAllTextAsync(Path.Combine(fixture.Global, "config.toml"), "\n" + shared.Table, Token);
        for (var number = 0; number < Extra; number++)
        {
            var root = Path.Combine(fixture.DirectoryRoot, "extra" + number);
            var created = await fixture.ProcessAsync("git", ["init", "-b", "main", root]);
            created.Code.Should().Be(0, created.Error);
            await fixture.Lifecycle.InitAsync(root, cancellationToken: Token);
            if (number is 0)
            {
                // this project runs another executable
                await File.AppendAllTextAsync(Path.Combine(root, ".harness", "config.toml"), "\n" + own.Table, Token);
            }
        }

        shared.Hold();
        own.Hold();
        await using var server = await UiFixture.StartAsync(fixture);

        // Both executables are still held here: no project's state can have waited for them. Should one have, its read
        // would end without the setting, and releasing them would bring no warning below.
        HashSet<string> slow = new(StringComparer.Ordinal);
        var before = await WarnedAsync(server.Client, slow);
        await WarnedAsync(server.Client);
        await UntilAsync(() => Task.FromResult(shared.Gets > 0 && own.Gets > 0));
        shared.Gets.Should().Be(1);
        own.Gets.Should().Be(1);

        // a page that connects now is told when the answers arrive, once
        using var stream = await server.Client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, Token);
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(Token));
        await UiLiveTests.FrameAsync(reader);
        (await UiLiveTests.FrameAsync(reader)).Should().Contain("ready");
        shared.Release();
        own.Release();

        // a project the list did not wait for is told in a change of its own, which may come first
        HashSet<string> named = new(StringComparer.Ordinal);
        Dictionary<string, int> after;
        string[] warned;
        var changes = 0;
        do
        {
            (++changes).Should().BeLessThanOrEqualTo(2 * (Extra + 1), "each project is told a few times at most");
            var change = await UiLiveTests.ChangeAsync(reader);
            named.UnionWith(change["projects"]!.AsArray().Select(p => p!.GetValue<string>()));
            after = await WarnedAsync(server.Client);
            warned = after.Where(p => p.Value == before[p.Key] + 1).Select(p => p.Key).ToArray();
        } while (warned.Length < Extra || !named.IsSupersetOf(warned));

        warned.Should().HaveCount(Extra, "each project but the one whose setting is on");
        after.Values.Sum().Should().Be(before.Values.Sum() + Extra);
        named.Except(warned).Should().BeSubsetOf(slow, "only a slow project is told without a new warning");
        shared.Gets.Should().Be(1);
        own.Gets.Should().Be(1);
    }

    [Fact]
    public async Task AnAutoIndexSettingChangedByHandOrByTheFixShowsWithoutARestart()
    {
        using var fixture = await SyncFixture.CreateAsync();
        var fake = new FakeCodebaseMemory(Path.Combine(fixture.Global, "fake"), "true");
        await File.AppendAllTextAsync(Path.Combine(fixture.Global, "config.toml"), "\n" + fake.Table, Token);
        await using var server = await UiFixture.StartAsync(fixture);
        var id = UiWriteTests.ProjectId(fixture);
        var root = "/api/projects/" + id;
        (await LevelAsync(server.Client, root)).Should().Be("ok");
        var on = (await WarnedAsync(server.Client))[id];

        fake.SetByHand("false");

        (await LevelAsync(server.Client, root)).Should().Be("warn", "Health reads the setting itself");
        var reads = fake.Gets;
        // a list that does not wait for a slow inspection answers the count it had
        await UntilAsync(async () => (await WarnedAsync(server.Client))[id] == on + 1);
        fake.Gets.Should().Be(reads, "what Health read is what the list counts");

        var written = await UiWriteTests.PostAsync(
            server.Client,
            root + "/fix",
            """{"check":"codebase-memory-index"}"""
        );
        written["ok"]!.GetValue<bool>().Should().BeTrue(written.ToJsonString());
        await UntilAsync(async () => (await WarnedAsync(server.Client))[id] == on);
        (await LevelAsync(server.Client, root)).Should().Be("ok");
    }

    private static async Task<string> LevelAsync(HttpClient client, string root) =>
        (await UiTests.ReadAsync(client, root + "/health"))["checks"]!
            .AsArray()
            .Single(c => c!["name"]!.GetValue<string>() == "codebase-memory-index")!["level"]!.GetValue<string>();

    /// <summary>
    /// Each project's count of warnings in the list, once it has read every project: one whose first read takes longer
    /// than the list waits, as on a loaded machine, is "checking" until a later list, and is noted in
    /// <paramref name="slow"/>.
    /// </summary>
    private static async Task<Dictionary<string, int>> WarnedAsync(HttpClient client, HashSet<string>? slow = null)
    {
        JsonObject[] projects = [];
        await UntilAsync(async () =>
        {
            projects =
            [
                .. (await UiTests.ReadAsync(client, "/api/projects"))["projects"]!.AsArray().OfType<JsonObject>(),
            ];
            var checking = projects.Where(p => State(p) == "checking").Select(Id).ToArray();
            slow?.UnionWith(checking);
            return checking.Length is 0;
        });

        return projects.ToDictionary(
            Id,
            p =>
            {
                State(p).Should().Be("ok", p.ToJsonString());
                return p["live"]!["checks_warned"]!.GetValue<int>();
            },
            StringComparer.Ordinal
        );
    }

    private static string Id(JsonObject project) => project["id"]!.GetValue<string>();

    private static string State(JsonObject project) => project["live"]!["state"]!.GetValue<string>();

    private static async Task UntilAsync(Func<Task<bool>> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        while (!await done())
        {
            await Task.Delay(50, limit.Token);
        }
    }
}
