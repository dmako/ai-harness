using System.Globalization;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The activity feed's days and bursts (TASK-0256): the strip and week summary come from the server's day totals, so a
/// day with more lines than the limit does not hide the days before it; a burst's line counts as its changes; "at least"
/// shows only when lines were left out.
/// </summary>
public sealed class ActivityFeedTests
{
    [Fact]
    public Task TheWeekComesFromTheDayTotalsWhenTheNewestDayFillsTheList() =>
        Ui.RunAsync(async () =>
        {
            // 200 lines, all from the last hour; the earlier days only in the totals
            var items = Enumerable
                .Range(0, 200)
                .Select(i => Fixtures.Item("memory", "decision recorded", i % 50))
                .ToArray();
            var api = new FixtureApi();
            api.Answers["/api/activity"] = Feed(
                items,
                truncated: true,
                Totals((6, 10, 1, 2, 3), (3, 4, 0, 1, 0), (0, 2, 0, 1, 300))
            );
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/p/prj_fixture/overview");
            var activity = ((OverviewViewModel)((ProjectPage)model.Page!).Body!).Activity;
            await Ui.UntilAsync(() => activity.HasContent);

            activity
                .Bars.Select(b => (b.Calls, b.Failed))
                .Should()
                .Equal((10, 1), (0, 0), (0, 0), (4, 0), (0, 0), (0, 0), (2, 0));
            activity.Week.Select(d => d.Changes).Should().Equal(3, 0, 0, 0, 0, 0, 300);
            activity.WeekSummary.Should().Be("16 calls in 4 sessions · 303 changes to tasks and knowledge");
            activity.Rows.Should().HaveCount(8, "the list still shows the newest lines");
        });

    [Fact]
    public Task WithoutTotalsAnOlderServersLinesAreCountedAsBefore() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/activity"] = Fixtures.Activity(
                Fixtures.Item("session", "codex used harness: 4 call(s) over 2 min, 1 failed", 10, actor: "codex"),
                Burst("memory", "145 decisions superseded", 20, 145)
            );
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/p/prj_fixture/overview");
            var activity = ((OverviewViewModel)((ProjectPage)model.Page!).Body!).Activity;
            await Ui.UntilAsync(() => activity.HasContent);

            activity.WeekSummary.Should().Be("4 calls in 1 session · 145 changes to tasks and knowledge");
        });

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "at least ")]
    public Task HomeSaysAtLeastOnlyWhenLinesWereLeftOut(bool truncated, string partial) =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            preferences.Set(
                "seen.home",
                DateTimeOffset.UtcNow.AddHours(-3).ToString("O", CultureInfo.InvariantCulture)
            );
            // a full list of 200 lines: one burst of 5 tasks done, one task claimed, the rest knowledge
            var items = new List<JsonObject>
            {
                Burst("task", "5 tasks done: TASK-0001, TASK-0002, TASK-0003, TASK-0004, TASK-0005", 5, 5),
                Fixtures.Item("task", "TASK-0006 claimed: Next", 6, id: "TASK-0006"),
            };
            items.AddRange(
                Enumerable.Range(0, 198).Select(i => Fixtures.Item("memory", "fact recorded", 10 + i % 100))
            );
            var api = new FixtureApi();
            api.Answers["/api/activity"] = Feed([.. items], truncated, Totals());
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/", preferences: preferences);
            var home = (HomePage)model.Page!;
            await Ui.UntilAsync(() => home.Activity is { HasContent: true });

            home.Activity!.Since.Should().EndWith($": {partial}5 tasks done · 1 other task change");
        });

    [Fact]
    public Task TheProjectsSinceLineCountsABurstAsItsChanges() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            preferences.Set(
                "seen.prj_fixture",
                DateTimeOffset.UtcNow.AddHours(-3).ToString("O", CultureInfo.InvariantCulture)
            );
            var api = new FixtureApi();
            api.Answers["/api/activity"] = Fixtures.Activity(
                Burst("memory", "145 memories superseded", 10, 145),
                Burst("task", "3 tasks done: TASK-0001, TASK-0002, TASK-0003", 20, 3)
            );
            var (_, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/p/prj_fixture/overview",
                preferences: preferences
            );
            var overview = (OverviewViewModel)((ProjectPage)model.Page!).Body!;
            await Ui.UntilAsync(() => overview.HasSince);

            overview.Since.Should().Be("Since your last visit 3 h ago: 3 tasks done · 145 knowledge changes");
        });

    private static JsonObject Burst(string kind, string title, int minutesAgo, int count)
    {
        var item = Fixtures.Item(kind, title, minutesAgo, actor: "human:someone");
        item["count"] = count;
        return item;
    }

    /// <summary>The last 7 local days, oldest first; each given (days ago, calls, failed, sessions, changes) filled in.</summary>
    private static JsonArray Totals(params (int Ago, int Calls, int Failed, int Sessions, int Changes)[] days)
    {
        var all = new JsonArray();
        for (var ago = 6; ago >= 0; ago--)
        {
            var (_, calls, failed, sessions, changes) = days.FirstOrDefault(d => d.Ago == ago);
            all.Add(
                new JsonObject
                {
                    ["day"] = DateTime.Today.AddDays(-ago).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["calls"] = calls,
                    ["failed"] = failed,
                    ["sessions"] = sessions,
                    ["changes"] = changes,
                }
            );
        }
        return all;
    }

    private static string Feed(JsonObject[] items, bool truncated, JsonArray totals) =>
        new JsonObject
        {
            ["days"] = 7,
            ["items"] = new JsonArray([.. items.Cast<JsonNode>()]),
            ["truncated"] = truncated,
            ["totals"] = totals,
        }.ToJsonString();
}
