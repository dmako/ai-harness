using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.ViewModels;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// Architecture › Packages' last check and Check now (TASK-0327): the time of the oldest answer, the check that
/// updates the marks in place, and what the page keeps while it runs, when it fails and when it is reloaded meanwhile.
/// </summary>
public sealed class PackagesCheckTests
{
    private const string Root = "/api/projects/prj_fixture";
    private const string Marks = Root + "/packages";
    private const string Check = Marks + "?refresh=1";

    private const string Unreadable = """
        [{"source":"feed (https://packages.example-corporation.test/v3/index.json)","kind":"unreachable","reason":"no answer within 20 s","fix":"check the address, or disable the source: dotnet nuget disable source feed"}]
        """;

    // between two full hours, so the words do not depend on how long the test takes
    private static readonly DateTimeOffset SixHoursAgo = DateTimeOffset.UtcNow.AddHours(-6.5);

    private static string Answer(
        DateTimeOffset? at,
        string latest = "13.0.3",
        string problems = "[]",
        string? error = null,
        bool canCheck = true,
        string notes = "[]"
    )
    {
        var answer = JsonNode.Parse(
            $$$"""
            {"packages":{"newtonsoft.json@13.0.1":{"version":"13.0.1","latest":"{{{latest}}}","vulnerabilities":[]}},
             "problems":{{{problems}}},"notes":{{{notes}}}}
            """
        )!;
        answer["checked_at"] = at?.ToString("O", CultureInfo.InvariantCulture);
        answer["can_check"] = canCheck;
        if (error is not null)
        {
            answer["check_error"] = error;
        }
        return answer.ToJsonString();
    }

    private static async Task<(Window Window, FixtureApi Api, StructureSection Section)> OpenAsync(
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var (window, _, model) = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            address: "#/p/prj_fixture/architecture/packages"
        );
        await Ui.UntilAsync(() =>
            model.Page is ProjectPage { Body: ArchitectureViewModel { Structure.HasContent: true } a }
            && a.Structure.Dependencies.Rows.All(row => row.State is not "pending")
        );
        Ui.Settle();
        return (window, api, ((ArchitectureViewModel)((ProjectPage)model.Page!).Body!).Structure);
    }

    private static FixtureApi Api(string marks)
    {
        var api = new FixtureApi();
        api.Answers[Marks] = marks;
        return api;
    }

    private static T? Shown<T>(Window window, string name)
        where T : Control =>
        window.GetVisualDescendants().OfType<T>().SingleOrDefault(c => c.Name == name && c.IsEffectivelyVisible);

    private static string? Text(Window window, string name) => Shown<TextBlock>(window, name)?.Text;

    private static Button CheckButton(Window window) => Shown<Button>(window, "PkgCheck")!;

    private static void Click(Window window)
    {
        var button = CheckButton(window);
        button.Command!.Execute(button.CommandParameter);
    }

    private static int Checks(FixtureApi api) =>
        api.GetsWithQuery.Count(g => g.StartsWith(Check, StringComparison.Ordinal));

    private static string? Latest(StructureSection section) => section.Dependencies.Rows.Single().Latest;

    [Fact]
    public Task ThePageSaysWhenThePackagesWereLastChecked() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, _) = await OpenAsync(Api(Answer(SixHoursAgo)));

            Text(window, "PackagesChecked").Should().Be("Last checked 6 h ago");
            ToolTip
                .GetTip(Shown<TextBlock>(window, "PackagesChecked")!)
                .Should()
                .Be(
                    "The oldest answer shown is of "
                        + SixHoursAgo.ToLocalTime().ToString("d MMM yyyy HH:mm:ss", CultureInfo.InvariantCulture)
                );
            CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();
            AutomationProperties.GetName(CheckButton(window)).Should().Be("Check now");
            Checks(api).Should().Be(0, "opening the page asks for no check");
            window.Close();
        });

    [Fact]
    public Task WithoutASuccessfulCheckThePageSaysSo() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, _) = await OpenAsync(
                Api(
                    """{"packages":{},"problems":UNREADABLE,"notes":[],"checked_at":null,"can_check":true}""".Replace(
                        "UNREADABLE",
                        Unreadable,
                        StringComparison.Ordinal
                    )
                )
            );

            Text(window, "PackagesChecked").Should().Be("No successful check yet");
            ToolTip.GetTip(Shown<TextBlock>(window, "PackagesChecked")!).Should().BeNull();
            CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();
            window.Close();
        });

    /// <summary>Lookups turned off, or an older server that knows neither the time nor the check.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WhereNothingCanBeCheckedThereIsNoButton(bool older) =>
        Ui.RunAsync(async () =>
        {
            var answer = JsonNode.Parse(Answer(null, canCheck: false))!.AsObject();
            if (older)
            {
                answer.Remove("checked_at");
                answer.Remove("can_check");
            }
            var (window, _, section) = await OpenAsync(Api(answer.ToJsonString()));

            Shown<Button>(window, "PkgCheck").Should().BeNull();
            Shown<TextBlock>(window, "PackagesChecked").Should().BeNull();
            Latest(section).Should().Be("13.0.3", "the marks are there all the same");
            window.Close();
        });

    [Fact]
    public Task CheckNowRunsOnceKeepsTheMarksMeanwhileAndUpdatesThemInPlace() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, section) = await OpenAsync(Api(Answer(SixHoursAgo)));
            api.Answers[Check] = Answer(DateTimeOffset.UtcNow, "14.0.0");
            var gate = new TaskCompletionSource();
            api.Gates[Marks] = gate.Task;
            var structures = api.Gets.Count(g => g == Root + "/structure");

            Click(window);
            Click(window);
            _ = section.Dependencies.CheckCommand.ExecuteAsync(null);
            Ui.Settle();

            CheckButton(window).IsEffectivelyEnabled.Should().BeFalse();
            AutomationProperties.GetName(CheckButton(window)).Should().Be("Checking…");
            CheckButton(window)
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text)
                .Should()
                .Equal("Checking…");
            Latest(section).Should().Be("13.0.3");
            Text(window, "PackagesChecked").Should().Be("Last checked 6 h ago");

            gate.SetResult();
            await Ui.UntilAsync(() => !section.Dependencies.Checking);
            Ui.Settle();

            Checks(api).Should().Be(1);
            api.UiGets.Should().Contain(g => g.StartsWith(Check, StringComparison.Ordinal), "it is a trusted request");
            Latest(section).Should().Be("14.0.0");
            Text(window, "PackagesChecked").Should().Be("Last checked just now");
            CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();
            api.Gets.Count(g => g == Root + "/structure").Should().Be(structures, "the page was not reloaded");
            window.Close();
        });

    /// <summary>A source of several fails: its reason stays to be read over a reload, until a check succeeds.</summary>
    [Fact]
    public Task ACheckASourceFailedKeepsTheMarksTheirTimeAndTheReason() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, section) = await OpenAsync(Api(Answer(SixHoursAgo)));
            api.Answers[Check] = Answer(
                SixHoursAgo,
                problems: Unreadable,
                error: "The package sources did not answer."
            );

            Click(window);
            await Ui.UntilAsync(() => section.Dependencies.HasProblems);
            Ui.Settle();
            Asserted();

            // a live reload reads the cache, which knows of no failure
            await section.LoadAsync();
            await Ui.UntilAsync(() =>
                api.GetsWithQuery.Count(g => g.StartsWith(Marks + "?packages", StringComparison.Ordinal)) == 2
            );
            Ui.Settle();
            Asserted();

            api.Answers[Check] = Answer(DateTimeOffset.UtcNow);
            Click(window);
            await Ui.UntilAsync(() => !section.Dependencies.HasProblems);
            Ui.Settle();
            Shown<TextBlock>(window, "PackagesCheckError").Should().BeNull();
            Text(window, "PackagesChecked").Should().Be("Last checked just now");
            window.Close();

            void Asserted()
            {
                Latest(section).Should().Be("13.0.3");
                Text(window, "PackagesChecked").Should().Be("Last checked 6 h ago");
                Text(window, "PackagesCheckError").Should().Be("The package sources did not answer.");
                section.Dependencies.Problems.Should().ContainSingle().Which.Kind.Should().Be("unreachable");
                CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();
            }
        });

    /// <summary>The server itself fails, or answers with nothing at all: what the page showed stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ACheckWithoutAnyAnswerChangesNothingButTheReason(bool refused) =>
        Ui.RunAsync(async () =>
        {
            var (window, api, section) = await OpenAsync(Api(Answer(SixHoursAgo)));
            if (refused)
            {
                api.Failures[Marks] = System.Net.HttpStatusCode.InternalServerError;
            }
            else
            {
                api.Answers[Check] =
                    """{"packages":{},"problems":[],"notes":[],"checked_at":null,"can_check":true,"check_error":"no answer in time"}""";
            }

            Click(window);
            await Ui.UntilAsync(() => section.Dependencies.CheckError is not null);
            Ui.Settle();

            Text(window, "PackagesCheckError")
                .Should()
                .Be(refused ? "The packages could not be checked: 500: fixture failure 500" : "no answer in time");
            Latest(section).Should().Be("13.0.3");
            Text(window, "PackagesChecked").Should().Be("Last checked 6 h ago");
            CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();

            // a reload that fails too leaves the marks and the button
            api.Failures[Marks] = System.Net.HttpStatusCode.InternalServerError;
            await section.LoadAsync();
            await Ui.UntilAsync(() => section.Dependencies.Notes is not null);
            Ui.Settle();
            Latest(section).Should().Be("13.0.3");
            CheckButton(window).IsEffectivelyEnabled.Should().BeTrue();
            window.Close();
        });

    /// <summary>
    /// A reload while a check runs starts nothing and leaves it running; the marks a reload asked for before the check
    /// are dropped when they arrive after it, and the package it found is read once the check has ended.
    /// </summary>
    [Fact]
    public Task AReloadDuringACheckNeitherEndsItNorBringsOldMarksBack() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, section) = await OpenAsync(Api(Answer(SixHoursAgo)));
            api.Answers[Check] = Answer(DateTimeOffset.UtcNow, "14.0.0");
            var held = new List<TaskCompletionSource>();
            api.Hold = path =>
            {
                if (path != Marks)
                {
                    return Task.CompletedTask;
                }
                held.Add(new TaskCompletionSource());
                return held[^1].Task;
            };
            await section.LoadAsync();
            await Ui.UntilAsync(() => held.Count == 1);
            Click(window);
            await Ui.UntilAsync(() => held.Count == 2);

            await section.LoadAsync();
            Ui.Settle();
            held.Should().HaveCount(2, "a reload asks nothing while the check runs");
            section.Dependencies.Checking.Should().BeTrue();
            CheckButton(window).IsEffectivelyEnabled.Should().BeFalse();
            Text(window, "PackagesChecked").Should().Be("Last checked 6 h ago");

            held[1].SetResult();
            await Ui.UntilAsync(() => Latest(section) == "14.0.0");
            await Ui.UntilAsync(() => held.Count == 3);
            section.Dependencies.Checking.Should().BeFalse();
            held[0].SetResult();
            Ui.Settle();
            Latest(section).Should().Be("14.0.0", "the older answer came too late");

            api.Answers[Marks] = api.Answers[Check];
            held[2].SetResult();
            Ui.Settle();
            Checks(api).Should().Be(1);
            window.Close();
        });

    [Theory]
    [InlineData("idle")]
    [InlineData("checking")]
    [InlineData("failed")]
    [InlineData("never")]
    public Task TheCheckPassesTheUiChecks(string state) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                (width, height) =>
                    InStateAsync(Api(Answer(state is "never" ? null : SixHoursAgo)), state, width, height)
            )
        );

    private static async Task<Window> InStateAsync(FixtureApi api, string state, int width, int height)
    {
        var (window, _, section) = await OpenAsync(api, width, height);
        switch (state)
        {
            case "checking":
                api.Gates[Marks] = new TaskCompletionSource().Task;
                Click(window);
                section.Dependencies.Checking.Should().BeTrue();
                break;
            case "failed":
                api.Answers[Check] = Answer(
                    SixHoursAgo,
                    problems: Unreadable,
                    error: "The package sources did not answer within 30 s. What they did not answer is shown as it was known before."
                );
                Click(window);
                await Ui.UntilAsync(() => section.Dependencies.CheckError is not null);
                break;
            default:
                break;
        }
        Ui.Settle();
        CheckButton(window).Bounds.Height.Should().BeGreaterThanOrEqualTo(24);
        return window;
    }
}
