using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The report window picker (TASK-0258): the Overview and Agents show the window their rates and graphs cover, a new
/// choice is kept under the "days" preference and reloads what shows the report, and a value the picker does not offer
/// is 30 days.
/// </summary>
public sealed class ReportWindowTests
{
    private const string Root = "/api/projects/prj_fixture";

    [Theory]
    [InlineData(null, 30)]
    [InlineData("7", 7)]
    [InlineData("30", 30)]
    [InlineData("90", 90)]
    [InlineData("14", 30)]
    [InlineData("0", 30)]
    [InlineData("-7", 30)]
    [InlineData("seven", 30)]
    [InlineData(" 7", 30)]
    public void OnlyAWindowThePickerOffersIsKept(string? stored, int days) =>
        ReportWindow.Days(stored).Should().Be(days);

    [Theory]
    [InlineData(null)]
    [InlineData("14")]
    [InlineData("abc")]
    public Task WithoutAnOfferedWindowTheOverviewShowsAndAsks30Days(string? stored) =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            if (stored is not null)
            {
                preferences.Set("days", stored);
            }
            var (window, api, model) = await OpenOverviewAsync(preferences);
            var overview = Overview(model);

            overview.Window.Selected.Value.Should().Be("30");
            api.GetsWithQuery.Should().Contain(Root + "/report?days=30").And.Contain(Root + "/trends?days=30");
            overview.Summary.Rings[1].Text.Should().Be("65% per answer over 30 days");
            overview.Summary.Rings[2].Text.Should().Be("7 of 10 files over 30 days");
            var picker = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "WindowPicker");
            picker.IsEffectivelyVisible.Should().BeTrue();
            ((Choice)picker.SelectedItem!).Label.Should().Be("30 days");
        });

    [Fact]
    public Task ChoosingAWindowKeepsItAndReloadsTheRings() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (window, api, model) = await OpenOverviewAsync(preferences);
            var overview = Overview(model);
            var picker = window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == "WindowPicker");

            picker.SelectedItem = ReportWindow.Choices[0];
            await Ui.UntilAsync(() => overview.Summary.Rings[1].Text.EndsWith("over 7 days", StringComparison.Ordinal));

            preferences.Get("days").Should().Be("7");
            overview.Window.Selected.Value.Should().Be("7");
            api.GetsWithQuery.Should().Contain(Root + "/report?days=7").And.Contain(Root + "/trends?days=7");
            overview.Summary.Rings[2].Text.Should().Be("7 of 10 files over 7 days");

            // the next page (a reload, or the next launch on the desktop) opens on the kept window
            var (_, again, next) = await OpenOverviewAsync(preferences);
            Overview(next).Window.Selected.Value.Should().Be("7");
            again.GetsWithQuery.Should().Contain(Root + "/report?days=7").And.NotContain(Root + "/report?days=30");
        });

    [Fact]
    public Task TheSameWindowChosenAgainAsksNothing() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (_, api, model) = await OpenOverviewAsync(preferences);
            var reports = api.GetsWithQuery.Count(g => g.StartsWith(Root + "/report", StringComparison.Ordinal));

            Overview(model).Window.Selected = ReportWindow.Choice(30);
            Ui.Settle();

            api.GetsWithQuery.Count(g => g.StartsWith(Root + "/report", StringComparison.Ordinal)).Should().Be(reports);
            preferences.Get("days").Should().BeNull("nothing changed, nothing is written");
        });

    [Fact]
    public Task AgentsChooseTheWindowForTheirFiguresAndTheOverviewFollows() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (window, api, model) = await Ui.OpenMainAsync(
                1280,
                800,
                address: "#/p/prj_fixture/agents",
                preferences: preferences
            );
            var agents = (AgentsViewModel)((ProjectPage)model.Page!).Body!;
            await Ui.UntilAsync(() => agents.Serving.HasContent);
            api.GetsWithQuery.Should().Contain(Root + "/report?days=30");
            var picker = window
                .GetVisualDescendants()
                .OfType<AgentsView>()
                .Single()
                .GetVisualDescendants()
                .OfType<ListBox>()
                .Single(l => l.Name == "WindowPicker");
            picker.IsEffectivelyVisible.Should().BeTrue();

            picker.SelectedItem = ReportWindow.Choices[2];
            // the fixture's report answers 30 days whatever is asked: the request says what the page asked for
            await Ui.UntilAsync(() => api.GetsWithQuery.Contains(Root + "/report?days=90"));

            preferences.Get("days").Should().Be("90");
            agents.Window.Selected.Value.Should().Be("90");
            // the Tools & providers and SCM sections reload with it too
            await Ui.UntilAsync(() =>
                api.GetsWithQuery.Any(g =>
                    g.StartsWith(Root + "/providers", StringComparison.Ordinal)
                    && g.Contains("days=90", StringComparison.Ordinal)
                )
            );
            await Ui.UntilAsync(() =>
                api.GetsWithQuery.Any(g =>
                    g.StartsWith(Root + "/scm", StringComparison.Ordinal)
                    && g.Contains("days=90", StringComparison.Ordinal)
                )
            );

            var (_, overviewApi, next) = await OpenOverviewAsync(preferences);
            Overview(next).Window.Selected.Value.Should().Be("90");
            overviewApi.GetsWithQuery.Should().Contain(Root + "/report?days=90");
        });

    private static async Task<(Window Window, FixtureApi Api, MainViewModel Model)> OpenOverviewAsync(
        IPreferences preferences
    )
    {
        var api = new FixtureApi();
        api.Answers[Root + "/report"] = Fixtures.Report(scored: true);
        var opened = await Ui.OpenMainAsync(
            1280,
            800,
            api: api,
            address: "#/p/prj_fixture/overview",
            preferences: preferences
        );
        await Ui.UntilAsync(() =>
            opened.Model.Page is ProjectPage { Body: OverviewViewModel { Summary.HasContent: true } }
        );
        return opened;
    }

    private static OverviewViewModel Overview(MainViewModel model) =>
        (OverviewViewModel)((ProjectPage)model.Page!).Body!;
}
