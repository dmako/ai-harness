using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// A shared provider with no running server is listed as stopped with Start (TASK-0264): Start asks the server to
/// start it, and the row follows it (starting, loading, ready) until it is ready or failed, a failure also as a toast.
/// </summary>
public sealed class SharedServerStartTests
{
    private const string Project = "\"project_id\":\"prj_fixture\",\"project_name\":\"fixture\"";

    private const string Stopped =
        "{\"servers\":[{\"id\":\"stopped:prj_fixture:roslyn-backed-mcp\",\"root\":\"C:\\\\repos\\\\fixture\",\"provider\":\"roslyn-backed-mcp\",\"state\":\"stopped\",\"ready\":false,\"summary\":\"stopped, idle: Start loads its workspace now or the first C# question does\",\"startable\":true,"
        + Project
        + "}]}";

    private const string Starting =
        "{\"servers\":[{\"id\":\"stopped:prj_fixture:roslyn-backed-mcp\",\"root\":\"C:\\\\repos\\\\fixture\",\"provider\":\"roslyn-backed-mcp\",\"state\":\"starting\",\"ready\":false,\"summary\":\"starting\",\"startable\":false,"
        + Project
        + "}]}";

    private const string Loading =
        "{\"servers\":[{\"id\":\"0123456789abcdef0123456789abcdef\",\"root\":\"C:\\\\repos\\\\fixture\",\"provider\":\"roslyn-backed-mcp\",\"state\":\"ready\",\"ready\":true,\"summary\":\"ready, 1 session\",\"workspace\":{\"state\":\"loading\",\"level\":\"ok\",\"detail\":\"loading App.slnx since 21:30:00; a question waits for it\"},"
        + Project
        + "}]}";

    private const string Ready =
        "{\"servers\":[{\"id\":\"0123456789abcdef0123456789abcdef\",\"root\":\"C:\\\\repos\\\\fixture\",\"provider\":\"roslyn-backed-mcp\",\"state\":\"ready\",\"ready\":true,\"summary\":\"ready, 1 session\",\"workspace\":{\"state\":\"ready\",\"level\":\"ok\",\"detail\":\"App.slnx loaded in 8.3 s, 21 projects\"},"
        + Project
        + "}]}";

    private const string Failed =
        "{\"servers\":[{\"id\":\"stopped:prj_fixture:roslyn-backed-mcp\",\"root\":\"C:\\\\repos\\\\fixture\",\"provider\":\"roslyn-backed-mcp\",\"state\":\"failed\",\"ready\":false,\"summary\":\"failed to start\",\"startable\":true,\"workspace\":{\"state\":\"failed\",\"level\":\"warn\",\"detail\":\"the server did not start: dnx was not found\"},"
        + Project
        + "}]}";

    private static async Task<(Window Window, MainViewModel Model, MachinePage Page)> MachineAsync(
        FixtureApi api,
        int width = 1280
    )
    {
        var (window, _, model) = await Ui.OpenMainAsync(width, 844, api: api, address: "#/machine");
        var page = model.Page.Should().BeOfType<MachinePage>().Subject;
        await Ui.UntilAsync(() => page.Servers.HasContent && page.Servers.Rows.Count > 0);
        Ui.Settle();
        return (window, model, page);
    }

    private static Button StartButton(Window window) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "StartServer" && b.IsEffectivelyVisible);

    private static string[] Shown(Window window) =>
        [
            .. window
                .GetVisualDescendants()
                .OfType<Button>()
                .Where(b => b.IsEffectivelyVisible)
                .Select(b => b.Content as string)
                .OfType<string>(),
        ];

    [Fact]
    public Task AStoppedSharedProviderIsListedWithStartWhichFollowsItUntilItIsReady() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] = Stopped;
            api.Reply = (path, _) =>
            {
                if (path == "/api/shared-servers/start")
                {
                    api.Answers["/api/shared-servers"] = Starting;
                }
                return """{"started":true,"state":"starting"}""";
            };
            var (window, model, page) = await MachineAsync(api);
            var row = page.Servers.Rows.Single();
            (row.Stopped, row.Idle, row.Startable, row.Running, row.StateWord, row.Icon)
                .Should()
                .Be((true, true, true, false, "stopped", "st-backlog"));
            row.Detail.Should()
                .Be("roslyn-backed-mcp · idle: Start loads its workspace now or the first C# question does");
            page.Servers.IsEmpty.Should().BeFalse();
            Shown(window).Should().Contain("Start").And.NotContain("Restart").And.NotContain("Stop");
            var start = StartButton(window);
            Avalonia.Automation.AutomationProperties.GetName(start).Should().Be("Start roslyn-backed-mcp for fixture");
            start.Bounds.Height.Should().BeGreaterThanOrEqualTo(24);

            // a double click starts one
            var (command, parameter) = (start.Command!, start.CommandParameter);
            command.Execute(parameter);
            command.Execute(parameter);
            await Ui.UntilAsync(() => page.Servers.Rows.Single().Server.State == "starting");
            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Match<(string Path, string Body, string?, string?)>(p =>
                    p.Path == "/api/shared-servers/start"
                    && p.Body == """{"project":"prj_fixture","provider":"roslyn-backed-mcp"}"""
                );
            page.Servers.Rows.Single().Loading.Should().BeTrue();
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<Button>()
                .Should()
                .NotContain(
                    b => b.Name == "StartServer" && b.IsEffectivelyVisible,
                    "a start under way is not started again"
                );

            // the row follows the server without a refresh: loading, then ready
            api.Answers["/api/shared-servers"] = Loading;
            await Ui.UntilAsync(() =>
                page.Servers.Rows.Single().WorkspaceLine.StartsWith("workspace loading", StringComparison.Ordinal)
            );
            Ui.Settle();
            Shown(window).Should().Contain("Restart").And.Contain("Stop").And.NotContain("Start");
            api.Answers["/api/shared-servers"] = Ready;
            await Ui.UntilAsync(() =>
                page.Servers.Rows.Single().WorkspaceLine == "workspace ready: App.slnx loaded in 8.3 s, 21 projects"
            );
            await Task.Delay(300);
            var gets = api.Gets.Count(g => g == "/api/shared-servers");
            await Task.Delay(300);
            api.Gets.Count(g => g == "/api/shared-servers").Should().Be(gets, "a ready server is no longer followed");
            model.Services.Toasts.Items.Should().BeEmpty();
        });

    [Fact]
    public Task AStartThatFailsSaysWhyInTheRowAndAToastAndOffersRetry() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] = Stopped;
            api.Reply = (path, _) =>
            {
                api.Answers["/api/shared-servers"] = Failed;
                return """{"started":true,"state":"starting"}""";
            };
            var (window, model, page) = await MachineAsync(api);
            await page.Servers.StartCommand.ExecuteAsync(page.Servers.Rows.Single());

            var toasts = model.Services.Toasts.Items;
            toasts
                .Should()
                .ContainSingle(t =>
                    t.Bad
                    && t.Text == "Starting roslyn-backed-mcp failed"
                    && t.Detail == "the server did not start: dnx was not found"
                );
            var row = page.Servers.Rows.Single();
            (row.Bad, row.Icon, row.StartLabel, row.WorkspaceWarns).Should().Be((true, "st-fail", "Retry", true));
            row.WorkspaceLine.Should().Be("workspace failed: the server did not start: dnx was not found");
            Ui.Settle();
            StartButton(window).Content.Should().Be("Retry");
        });

    [Fact]
    public Task AStartTheServerRefusesIsAToast() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] = Stopped;
            api.Failures["/api/shared-servers/start"] = System.Net.HttpStatusCode.BadRequest;
            var (_, model, page) = await MachineAsync(api);
            await page.Servers.StartCommand.ExecuteAsync(page.Servers.Rows.Single());

            model
                .Services.Toasts.Items.Should()
                .ContainSingle(t => t.Bad && t.Text == "Starting roslyn-backed-mcp failed");
        });

    [Fact]
    public Task TheProjectsToolsAndProvidersOfferStartBesideItsSharedProvider() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/projects/prj_fixture/providers"] = """
                {"languages":["csharp"],"providers":[{"name":"roslyn-backed-mcp","type":"mcp","command":"dnx","enabled":true,"pack":"roslyn-backed-mcp","shared":true,"capabilities":[]}],"architecture":[]}
                """;
            api.Answers["/api/shared-servers"] = Stopped;
            api.Reply = (_, _) =>
            {
                api.Answers["/api/shared-servers"] = Ready;
                return """{"started":true,"state":"starting"}""";
            };
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                844,
                api: api,
                address: "#/p/prj_fixture/agents/tools"
            );
            await Ui.UntilAsync(() =>
                window
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(b => b.Name == "StartServer" && b.IsEffectivelyVisible)
            );
            api.GetsWithQuery.Should().Contain("/api/shared-servers?project=prj_fixture");
            var start = StartButton(window);
            start.Command!.Execute(start.CommandParameter);

            await Ui.UntilAsync(() =>
                api.Posts.Count > 0
                && window
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(t =>
                        t.Text == "workspace ready: App.slnx loaded in 8.3 s, 21 projects" && t.IsEffectivelyVisible
                    )
            );
            api.Posts.Should()
                .ContainSingle()
                .Which.Body.Should()
                .Be("""{"project":"prj_fixture","provider":"roslyn-backed-mcp"}""");
            model.Services.Toasts.Items.Should().BeEmpty();
        });

    [Theory]
    [InlineData(1280, false)]
    [InlineData(1280, true)]
    [InlineData(390, false)]
    [InlineData(390, true)]
    public Task StoppedAndFailedRowsPassTheUiChecks(int width, bool dark) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] =
                Stopped[..^2]
                + ","
                + Failed["{\"servers\":[".Length..^2].Replace("prj_fixture:", "prj_other:", StringComparison.Ordinal)
                + "]}";
            var (window, _, page) = await MachineAsync(api, width);
            page.Servers.Rows.Should().HaveCount(2);
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var main = window.GetVisualDescendants().OfType<MainView>().Single();
            main.FindControl<ToggleButton>("Menu")!.IsChecked = width < 600;
            Ui.Settle();
            UiChecks.Check(window).Should().BeEmpty();
        });
}
