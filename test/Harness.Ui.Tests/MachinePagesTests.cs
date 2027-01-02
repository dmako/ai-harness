using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using MarkView.Avalonia;
using MarkView.Avalonia.Rendering;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The machine-wide pages against the fixture API: Machine (settings, Board defaults, SCM connections, telemetry,
/// shared servers, state and build), Search (#/search?q=, kinds, links) and Docs (sections, Markdown, read on),
/// with each write's request checked and the UI checks at every size and theme.
/// </summary>
public sealed class MachinePagesTests
{
    [Fact]
    public Task MachineShowsWhereTheStateLivesAndTheBuild() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, page) = await MachineAsync();

            page.Info.Paths.Select(p => (p.Label, p.Value))
                .Should()
                .Equal(
                    ("Global folder", @"C:\Users\dev\AppData\Roaming\harness"),
                    ("Project registry", "projects.json"),
                    ("Workspaces", "workspaces.json"),
                    ("Workspace and user knowledge", "knowledge")
                );
            page.Info.BuildLine.Should()
                .Be("harness 0.13.0-localbuild · 0123456789ab · built 2026-11-13 · windows/amd64 · .NET 11.0.0");
            page.Telemetry.Heading.Should().Be("Not sharing");
        });

    [Fact]
    public Task ANewerReleaseIsShownWithItsNotesAndInstalledByUpdate() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            var update = page.Update;
            update.Heading.Should().Be("0.13 available");
            update.VersionLine.Should().Be("harness 0.13.0-localbuild");
            update.ApplyLabel.Should().Be("Update to 0.13");
            update.IsUpToDate.Should().BeFalse();
            update.Note.Should().Be("This is harness 0.13.0-localbuild; 0.13, published 2026-12-01 is newer.");
            update.Url.Should().Be(new Uri("https://github.com/dmako/ai-harness/releases/tag/v0.13"));
            update.CanApply.Should().BeTrue();
            api.Reply = (path, _) =>
                path == "/api/update/apply"
                    ? """{"ok":true,"version":"0.13","replaced":["harness.exe"],"message":"Updated","restart":true}"""
                    : null;

            var applying = update.ApplyCommand.ExecuteAsync(null);
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.Title.Should().Be("Update harness to 0.13?");
            await confirm.AcceptCommand.ExecuteAsync(null);
            await applying;

            api.Posts.Should().ContainSingle().Which.Should().Be(("/api/update/apply", "{}", api.Posts[0].Origin, "1"));
            update.Heading.Should().Be("Restart to finish the update");
            update
                .Applied.Should()
                .Be(
                    "harness 0.13 is installed. Restart harness ui (and the desktop app) to use it, then run 'harness migrate'."
                );
            update.CanApply.Should().BeFalse("it is installed");
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "Updated to 0.13: restart harness ui");
        });

    [Fact]
    public Task TheReleaseNotesAreRenderedAsMarkdown() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine");
            var page = (MachinePage)model.Page!;
            await Ui.UntilAsync(() => page.Update.HasContent);
            Ui.Settle();
            page.Update.Notes.Should().Be("## What's Changed\n* Self-update");
            var notes = window.GetVisualDescendants().OfType<HarnessMarkdown>().Single(m => m.Name == "UpdateNotes");
            notes.IsEffectivelyVisible.Should().BeTrue();
            notes.Markdown.Should().Be(page.Update.Notes);
            var words = notes
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text ?? string.Concat(t.Inlines?.OfType<Run>().Select(r => r.Text) ?? []))
                .ToArray();
            words
                .Should()
                .Contain(w => w.Contains("What's Changed"))
                .And.NotContain(w => w.Contains("##"), "the heading is rendered, not shown as Markdown source");
        });

    [Fact]
    public Task CheckForUpdatesAsksGithubNowAndShowsItIsChecking() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/update"] =
                """{"current":"0.13","latest":"0.13","newer":false,"check":true,"can_apply":false}""";
            api.Answers["/api/update?refresh=1"] =
                """{"current":"0.13","latest":"0.14","newer":true,"check":true,"can_apply":true,"notes":"* Faster"}""";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/machine");
            var page = (MachinePage)model.Page!;
            await Ui.UntilAsync(() => page.Update.HasContent);
            Ui.Settle();
            var update = page.Update;
            update.Heading.Should().Be("Up to date");
            update.ShowsCheck.Should().BeTrue();

            // the state badge is a button named for its action; focused by keyboard it shows the action
            var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CheckUpdates");
            Avalonia.Automation.AutomationProperties.GetName(button).Should().Be("Check for updates");
            var action = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "CheckAction");
            var state = button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "CheckState");
            action.IsVisible.Should().BeFalse();
            state.IsVisible.Should().BeTrue();
            button.Focus(NavigationMethod.Tab).Should().BeTrue();
            Ui.Settle();
            action.IsVisible.Should().BeTrue("focused, the badge offers Check for updates");
            state.IsVisible.Should().BeFalse();

            // running: Checking…, and a second start sends nothing more
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            api.Gates["/api/update"] = answer.Task;
            var checking = update.CheckCommand.ExecuteAsync(null);
            update.Checking.Should().BeTrue();
            update.Heading.Should().Be("Checking…");
            Ui.Settle();
            state.IsVisible.Should().BeTrue("while it runs the badge says Checking…");
            await update.CheckCommand.ExecuteAsync(null);
            answer.SetResult();
            await checking;
            Ui.Settle();

            api.GetsWithQuery.Count(g => g == "/api/update?refresh=1").Should().Be(1);
            update.Checking.Should().BeFalse();
            update.Heading.Should().Be("0.14 available");
            update.ShowBanner.Should().BeTrue();
            update.Notes.Should().Be("* Faster");
            update.ShowsCheck.Should().BeFalse("a newer release is offered by Update instead");
        });

    [Fact]
    public Task TheSidebarMarksMachineWhileANewerReleaseIsOut() =>
        Ui.RunAsync(async () =>
        {
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/");
            await Ui.UntilAsync(() => model.UpdateAvailable);
            model.UpdateTip.Should().Be("harness 0.13 is available (you have 0.13.0-localbuild)");

            var current = new FixtureApi();
            current.Answers["/api/update"] =
                """{"current":"0.13","latest":"0.13","newer":false,"check":true,"can_apply":false}""";
            var (_, _, upToDate) = await Ui.OpenMainAsync(1280, 800, api: current, address: "#/");
            await Ui.UntilAsync(() => current.Gets.Contains("/api/update"));
            Ui.Settle();
            upToDate.UpdateAvailable.Should().BeFalse();
            upToDate.UpdateTip.Should().BeNull();
        });

    [Theory]
    [InlineData(
        """{"current":"0.13","latest":"0.13","newer":false,"check":true,"can_apply":false,"published":"2026-12-01T14:44:06Z"}""",
        "Up to date",
        "This is harness 0.13; the newest release is 0.13, published 2026-12-01."
    )]
    [InlineData(
        """{"current":"0.13","latest":null,"newer":null,"check":true,"can_apply":false,"error":"cannot reach GitHub (offline?)"}""",
        "Unknown",
        "This is harness 0.13. GitHub could not be asked (cannot reach GitHub (offline?)); harness tries again later."
    )]
    [InlineData(
        """{"current":"0.13","newer":null,"check":false,"can_apply":false}""",
        "Not checked",
        "This is harness 0.13. [update] check = false in the global config keeps GitHub from being asked; 'harness update --check' asks."
    )]
    public Task WithoutANewerReleaseThereIsNoUpdate(string answer, string heading, string note) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/update"] = answer;
            var (_, _, page) = await MachineAsync(api);

            page.Update.Heading.Should().Be(heading);
            page.Update.Note.Should().Be(note);
            page.Update.Available.Should().BeFalse();
            page.Update.CanApply.Should().BeFalse();
            await page.Update.ApplyCommand.ExecuteAsync(null);
            api.Posts.Should().BeEmpty();
        });

    [Fact]
    public Task UpdateIsNotOfferedWhereThisHarnessCannotInstallIt() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/update"] = """
                {"current":"0.12","latest":"0.13","newer":true,"check":true,"can_apply":false,
                 "apply_note":"This harness ui was not started from a release executable: download the release instead."}
                """;
            var (_, _, page) = await MachineAsync(api);

            page.Update.Available.Should().BeTrue();
            page.Update.CanApply.Should().BeFalse();
            page.Update.Note.Should().EndWith("download the release instead.");
        });

    [Fact]
    public Task TheSettingsAreKeptForThisPage() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (_, _, page) = await MachineAsync(preferences: preferences);

            page.Theme = MachinePage.Themes.Single(t => t.Value == "dark");
            page.ProjectView = page.ProjectViews.Single(v => v.Value == "board");

            preferences.Get("theme").Should().Be("dark");
            Avalonia.Application.Current!.RequestedThemeVariant.Should().Be(ThemeVariant.Dark);
            preferences.Get("projectView").Should().Be("board");
            Harness.Ui.Navigation.Route.Parse("#/p/prj_fixture").View.Should().Be("board");
            page.Theme = MachinePage.Themes.Single(t => t.Value == "system");
            page.ProjectView = page.ProjectViews.Single(v => v.Value == "overview");
        });

    [Fact]
    public Task DetectedToolsAreOfferedAndSetUpInOneClick() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            await Ui.UntilAsync(() => page.Tools.HasContent);
            var rows = page.Tools.Rows.ToDictionary(r => r.Entry.Name);

            rows.Keys.Should().Equal("claude-code", "codex", "rg", "fd", "ripwire", "codebase-memory");
            page.Tools.Offer.Should().Be("2 detected and ready to set up");
            rows["claude-code"].StateLabel.Should().Be("Set up");
            rows["claude-code"].CanSetUp.Should().BeFalse();
            rows["codex"].StateLabel.Should().Be("Detected");
            rows["codex"].SetUpLabel.Should().Be("Add harness");
            rows["ripwire"].SetUpLabel.Should().Be("Set up");
            rows["ripwire"].SetUpTip.Should().Be("Add [providers.ripwire] with this command to the global config");
            rows["codebase-memory"].StateLabel.Should().Be("Not installed");
            rows["codebase-memory"].HasHint.Should().BeTrue();
            rows["codebase-memory"].CanSetUp.Should().BeFalse();
            api.Reply = (path, _) =>
                path == "/api/tools/ripwire/setup"
                    ? """{"result":{"name":"ripwire","changed":true,"path":"config.toml","message":"set [providers.ripwire] in config.toml"},"tools":[{"name":"ripwire","title":"ripwire","kind":"provider","state":"configured","detail":"[providers.ripwire] runs C:\\tools\\ripwire.exe","can_set_up":false}]}"""
                    : null;

            await page.Tools.SetUpCommand.ExecuteAsync(rows["ripwire"]);

            api.Posts[^1].Should().Be(("/api/tools/ripwire/setup", "{}", api.Posts[^1].Origin, "1"));
            page.Tools.Rows.Single().StateLabel.Should().Be("Set up");
            page.Tools.HasOffer.Should().BeFalse();
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "set [providers.ripwire] in config.toml");
        });

    [Fact]
    public void ABrokenProviderIsShownAsAProblemWithWhatToDoAndATurnOff()
    {
        var row = new MachineToolRow(
            new Api.ToolEntry
            {
                Name = "graphify-csharp",
                Title = "graphify-csharp",
                Kind = "provider",
                State = "broken",
                Detail = "[providers.graphify-csharp]: the graphify-csharp pack was removed",
                CanSetUp = true,
                Hint =
                    "use the roslyn-backed-mcp pack instead; delete [providers.graphify-csharp] or set enabled = false in it",
            }
        );

        row.StateLabel.Should().Be("Broken");
        row.IsBroken.Should().BeTrue();
        row.IsInfo.Should().BeFalse();
        row.IsConfigured.Should().BeFalse();
        row.HasHint.Should().BeTrue();
        row.IsProvider.Should().BeTrue();
        row.ShowsButton.Should().BeFalse("a provider has a switch instead");
        row.IsOn.Should().BeFalse("this entry does not say it is on");
        row.CanSwitch.Should().BeTrue();
    }

    [Fact]
    public Task EveryInstalledProviderHasASwitchThatTurnsItOnOrOff() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            await Ui.UntilAsync(() => page.Tools.HasContent);
            var rows = page.Tools.Rows.ToDictionary(r => r.Entry.Name);

            rows["ripwire"].IsProvider.Should().BeTrue();
            rows["ripwire"].CanSwitch.Should().BeTrue("it is installed (detected)");
            rows["ripwire"].IsOn.Should().BeFalse();
            rows["ripwire"].ShowsButton.Should().BeFalse();
            rows["codebase-memory"].CanSwitch.Should().BeFalse("it is not installed");
            rows["codex"].IsProvider.Should().BeFalse();
            rows["codex"].ShowsButton.Should().BeTrue("an agent keeps its set-up button");
            api.Reply = (path, _) =>
                path == "/api/tools/ripwire/enabled"
                    ? """{"result":{"name":"ripwire","changed":true,"path":"config.toml","message":"set [providers.ripwire] in config.toml"},"tools":[{"name":"ripwire","title":"ripwire","kind":"provider","state":"configured","detail":"[providers.ripwire] runs C:\\tools\\ripwire.exe","can_set_up":false,"on":true}]}"""
                    : null;

            await page.Tools.SwitchCommand.ExecuteAsync(rows["ripwire"]);

            api.Posts[^1].Path.Should().Be("/api/tools/ripwire/enabled");
            api.Posts[^1].Body.Should().Be("""{"enabled":true}""");
            var row = page.Tools.Rows.Single();
            row.IsOn.Should().BeTrue();
            row.SwitchTip.Should().Contain("Switch it off");
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "set [providers.ripwire] in config.toml");
        });

    [Fact]
    public Task CodebaseMemoryShowsTheVersionItPrintsAndHowToGetANewerRelease() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/tools"] =
                """{"config":"config.toml","tools":[{"name":"codebase-memory","title":"codebase-memory-mcp","kind":"provider","executable":"codebase-memory-mcp","path":"C:\\tools\\codebase-memory-mcp.exe","state":"configured","detail":"[providers.codebase-memory] runs C:\\tools\\codebase-memory-mcp.exe","can_set_up":false,"on":true}]}""";
            api.Answers["/api/tools/versions"] =
                """{"versions":[{"name":"codebase-memory","package":"codebase-memory-mcp","version":"0.12.1","latest":"0.13.0","url":"https://github.com/DeusData/codebase-memory-mcp/releases/tag/v0.13.0","fix":"install codebase-memory-mcp 0.13.0 from https://github.com/DeusData/codebase-memory-mcp/releases/tag/v0.13.0"}],"problems":[]}""";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/machine");
            var page = model.Page.Should().BeOfType<MachinePage>().Subject;
            await Ui.UntilAsync(() => page.Tools.HasContent);
            await page.Tools.Versions;
            var row = page.Tools.Rows.Single();

            row.HasPin.Should().BeFalse();
            row.FollowsReleases.Should().BeTrue();
            row.HasVersionLine.Should().BeTrue();
            row.PinLine.Should().Be("codebase-memory-mcp 0.12.1 · 0.13.0 available");
            row.ShowsUpdate.Should().BeFalse("harness does not install codebase-memory-mcp");
            row.ReleaseFix.Should().Contain("releases/tag/v0.13.0");
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<SelectableTextBlock>()
                .Single(b => b.Name == "ToolRelease")
                .IsEffectivelyVisible.Should()
                .BeTrue();

            api.Answers["/api/tools/versions"] =
                """{"versions":[{"name":"codebase-memory","package":"codebase-memory-mcp","version":"0.13.0"}],"problems":[]}""";
            await page.Tools.LoadAsync();
            await page.Tools.Versions;
            row = page.Tools.Rows.Single();
            row.PinLine.Should().Be("codebase-memory-mcp 0.13.0");
            row.HasReleaseFix.Should().BeFalse("an up-to-date version has no note");
            window.Close();
        });

    [Fact]
    public Task APackageSourceTheVersionsCannotBeReadFromSaysWhyAndHowToFixIt() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers["/api/tools"] =
                        """{"config":"config.toml","tools":[{"name":"roslyn-backed-mcp","title":"roslyn-backed-mcp","kind":"provider","executable":"dnx","state":"configured","detail":"[providers.roslyn-backed-mcp] starts Darylmcd.RoslynMcp 5.3.0 through dnx","can_set_up":false,"on":true,"package":"Darylmcd.RoslynMcp","version":"5.3.0","default_version":"5.6.0"}]}""";
                    api.Answers["/api/tools/versions"] =
                        """{"versions":[{"name":"roslyn-backed-mcp","package":"Darylmcd.RoslynMcp","version":"5.3.0"}],"problems":[{"source":"feed (https://packages.example-corporation.test/v3/index.json)","kind":"tls","reason":"TLS failed, the certificate's issuer is not trusted: packages.example-corporation.test presents a certificate issued by \"Example Root CA\", which is not in this computer's trust store","fix":"if that is your organization's CA, or one you trust, add its root certificate to the Windows trust store: in a terminal run as administrator, certutil -addstore Root <ca.crt> (for your user alone: certutil -user -addstore Root <ca.crt>)"}]}""";
                    var (window, _, model) = await Ui.OpenMainAsync(width, height, api: api, address: "#/machine");
                    var page = model.Page.Should().BeOfType<MachinePage>().Subject;
                    await Ui.UntilAsync(() => page.Tools.HasContent);
                    await page.Tools.Versions;
                    Ui.Settle();
                    var problem = page.Tools.Problems.Should().ContainSingle().Subject;
                    var view = window.GetVisualDescendants().OfType<SourceFailureView>().Single();
                    view.IsEffectivelyVisible.Should().BeTrue();
                    view.GetVisualDescendants()
                        .OfType<SelectableTextBlock>()
                        .Select(t => t.Text)
                        .Should()
                        .Equal(problem.Title, problem.Reason, "Fix: " + problem.Fix);
                    return window;
                }
            )
        );

    [Fact]
    public Task APinnedProviderShowsANewerVersionIsUpdatedAndRestartedSoItsServerStartsIt() =>
        Ui.RunAsync(async () =>
        {
            const string Roslyn =
                """{"name":"roslyn-backed-mcp","title":"roslyn-backed-mcp","kind":"provider","executable":"dnx","state":"configured","detail":"[providers.roslyn-backed-mcp] starts Darylmcd.RoslynMcp {0} through dnx","can_set_up":false,"on":true,"package":"Darylmcd.RoslynMcp","version":"{0}","default_version":"5.6.0"}""";
            var api = new FixtureApi();
            api.Answers["/api/tools"] =
                $$"""{"config":"config.toml","tools":[{{Roslyn.Replace("{0}", "5.3.0", StringComparison.Ordinal)}}]}""";
            api.Answers["/api/tools/versions"] =
                """{"versions":[{"name":"roslyn-backed-mcp","package":"Darylmcd.RoslynMcp","version":"5.3.0","latest":"5.6.0"}],"problems":[]}""";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/machine");
            var page = model.Page.Should().BeOfType<MachinePage>().Subject;
            await Ui.UntilAsync(() => page.Tools.HasContent);
            await page.Tools.Versions;
            var row = page.Tools.Rows.Single();

            row.HasPin.Should().BeTrue();
            row.PinLine.Should().Be("Darylmcd.RoslynMcp 5.3.0 · 5.6.0 available");
            row.ShowsUpdate.Should().BeTrue();
            row.UpdateLabel.Should().Be("Update to 5.6.0");
            row.RestartOffered.Should().BeFalse();
            api.Reply = (path, _) =>
                path switch
                {
                    "/api/tools/roslyn-backed-mcp/update" =>
                        $$"""{"result":{"name":"roslyn-backed-mcp","changed":true,"path":"config.toml","message":"[providers.roslyn-backed-mcp] now starts Darylmcd.RoslynMcp 5.6.0 (was 5.3.0)"},"tools":[{{Roslyn.Replace("{0}", "5.6.0", StringComparison.Ordinal)}}],"running":1}""",
                    "/api/tools/roslyn-backed-mcp/restart" =>
                        $$"""{"result":{"name":"roslyn-backed-mcp","changed":true,"path":"config.toml","message":"Stopped the shared server of roslyn-backed-mcp"},"tools":[{{Roslyn.Replace("{0}", "5.6.0", StringComparison.Ordinal)}}],"running":0}""",
                    _ => null,
                };

            await page.Tools.UpdateCommand.ExecuteAsync(row);

            api.Posts[^1].Path.Should().Be("/api/tools/roslyn-backed-mcp/update");
            api.Posts[^1].Body.Should().Be("""{"version":"5.6.0"}""");
            row = page.Tools.Rows.Single();
            row.PinLine.Should().Be("Darylmcd.RoslynMcp 5.6.0");
            row.ShowsUpdate.Should().BeFalse("5.6.0 is the newest");
            row.RestartOffered.Should().BeTrue("a shared server still runs 5.3.0");
            model
                .Services.Toasts.Items.Should()
                .Contain(t => t.Text.Contains("now starts Darylmcd.RoslynMcp 5.6.0", StringComparison.Ordinal));
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ToolRestart");
            view.IsVisible.Should().BeTrue();

            await page.Tools.RestartCommand.ExecuteAsync(row);

            api.Posts[^1].Path.Should().Be("/api/tools/roslyn-backed-mcp/restart");
            page.Tools.Rows.Single().RestartOffered.Should().BeFalse();
            model
                .Services.Toasts.Items.Should()
                .Contain(t => t.Text == "Stopped the shared server of roslyn-backed-mcp");
        });

    [Fact]
    public Task EverySettingShowsItsChoicesAtOnceAndKeepsOneChosen() =>
        Ui.RunAsync(async () =>
        {
            var preferences = new InMemoryPreferences();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine", preferences: preferences);
            var page = model.Page.Should().BeOfType<MachinePage>().Subject;
            await Ui.UntilAsync(() => page.Board.HasContent);
            Ui.Settle();
            ListBox Picker(string name) => window.GetVisualDescendants().OfType<ListBox>().Single(l => l.Name == name);

            // the JavaScript UI's .seg radiogroups: every option in view, the chosen one lit, no dropdowns left
            window
                .GetVisualDescendants()
                .OfType<MachineView>()
                .Single()
                .GetVisualDescendants()
                .OfType<ComboBox>()
                .Should()
                .BeEmpty();
            foreach (
                var (name, label, count) in new[]
                {
                    ("ThemePicker", "Theme", 3),
                    ("ViewPicker", "Default project view", 7),
                    ("SortDefault", "Sort cards by", page.Board.Sorts.Count),
                    ("AgeDefault", "Hide done tasks older than", 4),
                }
            )
            {
                var picker = Picker(name);
                picker.Classes.Should().Contain("seg");
                Avalonia.Automation.AutomationProperties.GetName(picker).Should().Be(label);
                picker.GetRealizedContainers().Count().Should().Be(count, $"{label} shows every option");
                picker.GetRealizedContainers().All(c => c.IsEffectivelyVisible).Should().BeTrue();
                picker.SelectedItem.Should().NotBeNull($"{label} always has one chosen");
            }

            // picked by keyboard: the arrow keys move the choice, and it is kept as the dropdown kept it
            var theme = Picker("ThemePicker");
            theme.ContainerFromIndex(theme.SelectedIndex)!.Focus(NavigationMethod.Tab);
            window.KeyPressQwerty(Avalonia.Input.PhysicalKey.ArrowRight, RawInputModifiers.None);
            Ui.Settle();
            page.Theme.Value.Should().Be("light");
            preferences.Get("theme").Should().Be("light");

            // a click on another view chooses it; ctrl-click on the chosen one cannot leave none chosen
            var views = Picker("ViewPicker");
            var board = views.ContainerFromIndex(page.ProjectViews.ToList().FindIndex(v => v.Value == "board"))!;
            window.MouseDown(board.TranslatePoint(new Point(4, 4), window)!.Value, Avalonia.Input.MouseButton.Left);
            window.MouseUp(board.TranslatePoint(new Point(4, 4), window)!.Value, Avalonia.Input.MouseButton.Left);
            Ui.Settle();
            preferences.Get("projectView").Should().Be("board");
            window.MouseDown(
                board.TranslatePoint(new Point(4, 4), window)!.Value,
                Avalonia.Input.MouseButton.Left,
                RawInputModifiers.Control
            );
            window.MouseUp(
                board.TranslatePoint(new Point(4, 4), window)!.Value,
                Avalonia.Input.MouseButton.Left,
                RawInputModifiers.Control
            );
            Ui.Settle();
            views.SelectedItem.Should().NotBeNull();

            page.Theme = MachinePage.Themes.Single(t => t.Value == "system");
            page.ProjectView = page.ProjectViews.Single(v => v.Value == "overview");
            window.Close();
        });

    [Fact]
    public Task ABoardDefaultIsSavedAtOnce() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            api.Reply = (_, _) => """{"defaults":{"sort":"id","hide_done_days":7}}""";
            page.Board.Sort!.Value.Should().Be("priority");

            page.Board.Sort = page.Board.Sorts.Single(s => s.Value == "id");
            await Ui.UntilAsync(() => api.Posts.Count > 0);

            api.Posts.Should()
                .ContainSingle()
                .Which.Should()
                .Be(("/api/board-defaults", """{"sort":"id"}""", api.Posts[0].Origin, "1"));
            await Ui.UntilAsync(() => model.Services.Toasts.Items.Any(t => t.Text == "Board default saved"));
        });

    [Fact]
    public Task AnScmConnectionIsTestedEditedAndRemoved() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            var row = page.Scm.Rows.Single();
            row.TokenLine.Should().Be("token ****oken");
            row.Aliases.Should().Be("Also cloned from ssh-gitlab");
            row.TestLine.Should().Be("Not tested yet.");
            api.Reply = (path, _) =>
                path.EndsWith("/test", StringComparison.Ordinal)
                    ? """{"test":{"ok":false,"failure":"unauthorized","message":"401","hint":"Create a new token"}}"""
                    : null;

            await page.Scm.TestCommand.ExecuteAsync(row);
            api.Posts[^1]
                .Should()
                .Be(("/api/scm/test", """{"name":"work","type":"","url":"","token":""}""", api.Posts[^1].Origin, "1"));
            row.TestLine.Should().Be("Token rejected: 401");
            row.TestHint.Should().Be("Create a new token");
            (row.ExpiryLine, row.ExpiryWarns).Should().Be(("Token: expires 2027-03-01 (61 days left)", false));

            _ = page.Scm.EditCommand.ExecuteAsync(row);
            var edit = await DialogAsync<ScmFormDialog>(model);
            edit.TokenPlaceholder.Should().Be("(unchanged)");
            edit.Aliases.Single().Text.Should().Be("ssh-gitlab");
            edit.Address = "https://gitlab.example.org";
            await edit.AcceptCommand.ExecuteAsync(null);
            var saved = api.Posts.Single(post => post.Path == "/api/scm/work/edit");
            saved
                .Body.Should()
                .Be(
                    """{"name":"work","type":"gitlab","url":"https://gitlab.example.org","token":"","aliases":["ssh-gitlab"]}"""
                );
            // what was saved is tested at once, which stores its token's expiry date
            await Ui.UntilAsync(() => api.Posts[^1].Path == "/api/scm/test" && !page.Scm.Rows.Single().Testing);

            var removing = page.Scm.RemoveCommand.ExecuteAsync(page.Scm.Rows.Single());
            var confirm = await DialogAsync<ConfirmDialog>(model);
            confirm.Danger.Should().BeTrue();
            await confirm.AcceptCommand.ExecuteAsync(null);
            await removing;
            api.Posts[^1].Should().Be(("/api/scm/work/remove", "{}", api.Posts[^1].Origin, "1"));
        });

    private const string ReadOnlyTest = """
        {"test":{"ok":true,"version":"17.2","user":"dev","note":"The user's role in a project can still limit what works.",
          "access":{"level":"read_only","read":"yes","write":"no","missing_read":[],"missing_write":["api"],
            "summary":"Read only: works for reading. Cannot comment or create merge requests: `api` is missing."},
          "expiry":{"state":"expires","date":"2027-01-05","days_left":5,"warn":true,"text":"expires 2027-01-05 (5 days left)"}}}
        """;

    [Fact]
    public Task ATestSaysWhatTheTokenCanDoAndWarnsBeforeItExpires() =>
        Ui.RunAsync(async () =>
        {
            const string Line =
                "Connected to version 17.2 as dev. Read only: works for reading. Cannot comment or create merge "
                + "requests: `api` is missing. The user's role in a project can still limit what works.";
            var (api, model, page) = await MachineAsync();
            api.Reply = (_, _) => ReadOnlyTest;
            var row = page.Scm.Rows.Single();

            await page.Scm.TestCommand.ExecuteAsync(row);

            row.TestLine.Should().Be(Line);
            (row.ExpiryLine, row.ExpiryWarns).Should().Be(("Token: expires 2027-01-05 (5 days left)", true));

            _ = page.Scm.EditCommand.ExecuteAsync(row);
            var edit = await DialogAsync<ScmFormDialog>(model);
            await edit.TestCommand.ExecuteAsync(null);
            edit.TestLine.Should().Be(Line);
            (edit.TestExpiry, edit.TestExpiryWarns).Should().Be(("Token: expires 2027-01-05 (5 days left)", true));

            // a test that cannot tell the date keeps the stored one
            api.Reply = (_, _) =>
                """{"test":{"ok":false,"failure":"unreachable","message":"down","expiry":{"state":"unknown","warn":false,"text":"expiry date unknown"}}}""";
            await page.Scm.TestCommand.ExecuteAsync(row);
            row.ExpiryLine.Should().Be("Token: expires 2027-01-05 (5 days left)");
        });

    [Fact]
    public Task AnScmsTestAndExpiryPassTheUiChecksInTheListAndTheDialog() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi { Reply = (_, _) => ReadOnlyTest };
                    var (window, _, model) = await Ui.OpenMainAsync(width, height, api: api, address: "#/machine");
                    var page = (MachinePage)model.Page!;
                    await Ui.UntilAsync(() => page.Scm.Rows.Count > 0);
                    var row = page.Scm.Rows.Single();
                    await page.Scm.TestCommand.ExecuteAsync(row);
                    _ = page.Scm.EditCommand.ExecuteAsync(row);
                    var edit = await DialogAsync<ScmFormDialog>(model);
                    await Ui.UntilAsync(() => edit.CanCreate);
                    await edit.TestCommand.ExecuteAsync(null);
                    edit.ReadWriteLevel = true;
                    edit.LacksRights.Should().BeTrue();
                    Ui.Settle();
                    return window;
                }
            )
        );

    private static string RenewalAnswer(string state, string message, bool page = true) =>
        $$"""{"state":"{{state}}","message":"{{message}}","page":{{(page ? $"\"{TokenPage}\"" : "null")}}}""";

    private const string TokenPage = "https://gitlab.example.com/-/user_settings/personal_access_tokens";
    private const string RenewPath = "/api/scm/work/renew";

    [Fact]
    public Task ATokenIsRenewedOnceItsDateIsChosenAndTheWarningConfirmed() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            api.Reply = (_, _) => RenewalAnswer("renewed", "Renewed.", page: false);
            var renewing = page.Scm.RenewCommand.ExecuteAsync(page.Scm.Rows.Single());
            var renew = await DialogAsync<ScmRenewDialog>(model);
            renew
                .Expires.Should()
                .Be(new DateTime(2027, 12, 30, 0, 0, 0, DateTimeKind.Unspecified), "the server's default is offered");

            renew.Expires = null;
            await renew.AcceptCommand.ExecuteAsync(null);
            renew.Error.Should().Be("Choose the date the new token expires on.");
            renew.Expires = DateTime.UtcNow.Date;
            await renew.AcceptCommand.ExecuteAsync(null);
            renew.Error.Should().Be("The new token must expire after today.");
            renew.Expires = new DateTime(2099, 3, 1, 0, 0, 0, DateTimeKind.Unspecified);
            await renew.AcceptCommand.ExecuteAsync(null);

            renew.Reviewing.Should().BeTrue();
            renew
                .ReviewText.Should()
                .Contain("The old token stops working at once, everywhere it is used")
                .And.Contain("expires on 2099-03-01");
            api.Posts.Should().BeEmpty("nothing is sent before it is confirmed");
            var answered = new TaskCompletionSource();
            api.Gates[RenewPath] = answered.Task;
            var sending = renew.AcceptCommand.ExecuteAsync(null);
            renew.Busy.Should().BeTrue();
            renew.ReviewText.Should().Contain("Leave this open until GitLab has answered");
            renew.CancelCommand.Execute(null);
            model.Services.Dialogs.Current.Should().BeSameAs(renew, "how a renewal ends must be seen");
            answered.SetResult();
            await sending;
            await renewing;

            api.Posts.Should().ContainSingle().Which.Path.Should().Be(RenewPath);
            api.Posts[0].Body.Should().Be("""{"expires_at":"2099-03-01"}""");
            model.Services.Dialogs.IsOpen.Should().BeFalse();
        });

    [Fact]
    public Task ADateTypedForTheRenewalIsTheOneConfirmed() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, address: "#/machine");
            var page = (MachinePage)model.Page!;
            await Ui.UntilAsync(() => page.Scm.Rows.Count > 0);
            _ = page.Scm.RenewCommand.ExecuteAsync(page.Scm.Rows.Single());
            var renew = await DialogAsync<ScmRenewDialog>(model);
            var picker = Named<CalendarDatePicker>(window, "ScmRenewDate");
            var typed = picker.GetVisualDescendants().OfType<TextBox>().Single();
            typed.Focus(NavigationMethod.Tab).Should().BeTrue();
            typed.SelectAll();
            window.KeyTextInput("2099-04-05");
            Ui.Settle();

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Ui.Settle();
            renew.Reviewing.Should().BeFalse("Enter takes the typed date first");
            renew.Expires.Should().Be(new DateTime(2099, 4, 5, 0, 0, 0, DateTimeKind.Unspecified));

            picker.IsDropDownOpen = true;
            Ui.Settle();
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Ui.Settle();
            (picker.IsDropDownOpen, model.Services.Dialogs.IsOpen).Should().Be((false, true));
            await renew.AcceptCommand.ExecuteAsync(null);
            renew.ReviewText.Should().Contain("expires on 2099-04-05");
            window.Close();
        });

    [Fact]
    public Task RenewIsOfferedOnlyWhereTheTokenCanBeRenewed() =>
        Ui.RunAsync(async () =>
        {
            foreach (var (until, offered) in new[] { ("\"2027-12-30\"", true), ("null", false) })
            {
                var api = new FixtureApi();
                api.Answers["/api/scm"] = (
                    await File.ReadAllTextAsync(
                        Path.Combine(Fixtures.Folder, "api", "scm.json"),
                        TestContext.Current.CancellationToken
                    )
                ).Replace("\"2027-12-30\"", until, StringComparison.Ordinal);
                var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/machine");
                await Ui.UntilAsync(() => ((MachinePage)model.Page!).Scm.Rows.Count > 0);
                Ui.Settle();
                window
                    .GetVisualDescendants()
                    .OfType<Button>()
                    .Any(b => b.Content is "Renew" && b.IsEffectivelyVisible)
                    .Should()
                    .Be(offered);
                window.Close();
            }
        });

    [Fact]
    public Task ARefusedRenewalStaysInItsFormWithTheReason() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            api.Reply = (_, _) => RenewalAnswer("refused", "GitLab refused the renewal: too far away.");
            _ = page.Scm.RenewCommand.ExecuteAsync(page.Scm.Rows.Single());
            var renew = await DialogAsync<ScmRenewDialog>(model);

            await renew.AcceptCommand.ExecuteAsync(null);
            await renew.AcceptCommand.ExecuteAsync(null);

            model.Services.Dialogs.Current.Should().BeSameAs(renew);
            renew.Error.Should().Be("GitLab refused the renewal: too far away.");
            renew.Reviewing.Should().BeFalse("another date can be chosen, and is confirmed again");
            renew.Page.Should().Be(new Uri(TokenPage));
            renew.CancelCommand.Execute(null);
            await Ui.UntilAsync(() => !model.Services.Dialogs.IsOpen);
        });

    [Theory]
    [InlineData("token_lost")]
    [InlineData("timeout")]
    [InlineData("failure")]
    public Task ARenewalWithoutANewTokenIsExplainedAndNotSentAgain(string how) =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            if (how is "timeout")
            {
                api.Timeouts.Add(RenewPath);
            }
            else if (how is "failure")
            {
                api.Failures[RenewPath] = System.Net.HttpStatusCode.InternalServerError;
            }
            api.Reply = (path, _) =>
                path == RenewPath ? RenewalAnswer("token_lost", "The connection needs a new token now.") : ReadOnlyTest;
            var renewing = page.Scm.RenewCommand.ExecuteAsync(page.Scm.Rows.Single());
            var renew = await DialogAsync<ScmRenewDialog>(model);
            await renew.AcceptCommand.ExecuteAsync(null);
            await renew.AcceptCommand.ExecuteAsync(null);

            var ended = await DialogAsync<ScmRenewalDialog>(model);
            var lost = how is "token_lost";
            ended.Title.Should().Be(lost ? "SCM work needs a new token" : "SCM work: test the connection");
            ended.Message.Should().Contain(lost ? "needs a new token now" : "did not say how the renewal ended");
            ended.Page.Should().Be(lost ? new Uri(TokenPage) : null);
            await ended.AcceptCommand.ExecuteAsync(null);
            await renewing;

            api.Posts.Count(p => p.Path == RenewPath).Should().Be(1);
            await Ui.UntilAsync(() => api.Posts[^1].Path == "/api/scm/test");
        });

    [Theory]
    [InlineData("form", 0)]
    [InlineData("review", 1)]
    [InlineData("refused", 2)]
    [InlineData("lost", 2)]
    public Task TheRenewalDialogsPassTheUiChecks(string step, int accepts) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi
                    {
                        Reply = (_, _) =>
                            RenewalAnswer(
                                step is "lost" ? "token_lost" : "refused",
                                "GitLab replaced the token, but the new one could not be saved. Create a new token on GitLab's token page, then store it with Edit."
                            ),
                    };
                    var (window, _, model) = await Ui.OpenMainAsync(width, height, api: api, address: "#/machine");
                    var page = (MachinePage)model.Page!;
                    await Ui.UntilAsync(() => page.Scm.Rows.Count > 0);
                    _ = page.Scm.RenewCommand.ExecuteAsync(page.Scm.Rows.Single());
                    var renew = await DialogAsync<ScmRenewDialog>(model);
                    for (var i = 0; i < accepts; i++)
                    {
                        await renew.AcceptCommand.ExecuteAsync(null);
                    }
                    if (step is "lost")
                    {
                        await DialogAsync<ScmRenewalDialog>(model);
                    }
                    Ui.Settle();
                    return window;
                }
            )
        );

    private const string ReadWriteTest = """
        {"test":{"ok":true,"version":"17.2","user":"dev",
          "access":{"level":"read_write","read":"yes","write":"yes","missing_read":[],"missing_write":[],
            "summary":"Read and write: works for reading, commenting and creating merge requests."},
          "expiry":{"state":"never","warn":false,"text":"no expiry date"}}}
        """;

    /// <summary>The SCM dialog in its window, with the links it opened recorded instead.</summary>
    private static async Task WithScmDialogAsync(
        bool editing,
        Func<Window, FixtureApi, ScmFormDialog, List<Uri>, Task> test
    )
    {
        var opened = new List<Uri>();
        var previous = Links.Opener;
        Links.Opener = (_, uri) =>
        {
            opened.Add(uri);
            return Task.CompletedTask;
        };
        try
        {
            var (window, api, model) = await Ui.OpenMainAsync(1280, 1000, address: "#/machine");
            var page = (MachinePage)model.Page!;
            await Ui.UntilAsync(() => page.Scm.Rows.Count > 0);
            _ = editing
                ? page.Scm.EditCommand.ExecuteAsync(page.Scm.Rows.Single())
                : page.Scm.AddCommand.ExecuteAsync(null);
            await test(window, api, await DialogAsync<ScmFormDialog>(model), opened);
        }
        finally
        {
            Links.Opener = previous;
        }
    }

    private static T Named<T>(Window window, string name)
        where T : Control => window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static void Press(Window window, Control control, Key key, PhysicalKey physical)
    {
        control.Focus(NavigationMethod.Tab).Should().BeTrue();
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        window.KeyRelease(key, RawInputModifiers.None, physical, null);
        Ui.Settle();
    }

    [Fact]
    public Task CreateTokenOpensTheServersFormForTheChosenLevelByKeyboard() =>
        Ui.RunAsync(() => WithScmDialogAsync(editing: false, async (window, api, add, opened) =>
            {
                Named<StackPanel>(window, "ScmNewToken").IsEffectivelyVisible.Should().BeFalse("no type is chosen");
                add.Type = ScmFormDialog.Types.Single(t => t.Value == "gitlab");
                Ui.Settle();
                var create = Named<Button>(window, "ScmCreateToken");
                create.IsEffectivelyVisible.Should().BeTrue();
                create.IsEffectivelyEnabled.Should().BeFalse("the URL is missing");
                add.LinkProblem.Should().Be("Enter the server's URL first.");
                add.Address = "https://gitlab.example.com";
                await Ui.UntilAsync(() => add.CanCreate);
                Ui.Settle();
                api.GetsWithQuery.Should()
                    .Contain("/api/scm/new-token?type=gitlab&url=https%3A%2F%2Fgitlab.example.com");

                add.ReadWriteLevel.Should().BeTrue();
                add.Scopes.Should().Be("Scopes to select, if the page does not: api");
                Press(window, create, Key.Enter, PhysicalKey.Enter);
                Press(window, Named<RadioButton>(window, "ScmReadOnly"), Key.Space, PhysicalKey.Space);
                add.ReadOnlyLevel.Should().BeTrue();
                add.Scopes.Should().Be("Scopes to select, if the page does not: read_api, self_rotate");
                add.ScopesNote.Should().StartWith("self_rotate only lets the token renew itself");
                Press(window, create, Key.Space, PhysicalKey.Space);

                opened.Select(u => u.Query.Split('&')[^1]).Should().Equal("scopes=api", "scopes=read_api,self_rotate");
                Named<HyperlinkButton>(window, "ScmTokenPage")
                    .NavigateUri.Should()
                    .Be(new Uri("https://gitlab.example.com/-/user_settings/personal_access_tokens"));

                // links are only ever offered for the address in the form
                api.Failures["/api/scm/new-token"] = System.Net.HttpStatusCode.BadRequest;
                add.Address = "https://other.example.com";
                (add.CanCreate, add.TokenPage).Should().Be((false, null));
                await Ui.UntilAsync(() => add.LinkProblem is not null);
                add.LinkProblem.Should().Contain("fixture failure");
                add.Scopes.Should().NotBeNull("the scopes do not depend on the address");
            }));

    [Fact]
    public Task APastedTokenIsTestedAtOnceAndAnotherIsOfferedWhenRightsAreMissing() =>
        Ui.RunAsync(() => WithScmDialogAsync(editing: true, async (window, api, edit, opened) =>
            {
                await Ui.UntilAsync(() => edit.CanCreate);
                api.Reply = (_, _) => ReadOnlyTest;

                edit.Token = "g";
                edit.Token = "gl";
                api.Posts.Should().BeEmpty("a token being typed is not sent");
                edit.Token = "glpat-read-only-0001";
                await Ui.UntilAsync(() => edit.LacksRights);
                Ui.Settle();

                api.Posts.Should().ContainSingle().Which.Body.Should().Contain("glpat-read-only-0001");
                edit.TestLine.Should().Contain("Read only: works for reading.");
                edit.LacksRightsLine.Should().Contain("cannot do all you chose (Read and write)");
                var again = Named<Button>(window, "ScmCreateAgain");
                again.IsEffectivelyVisible.Should().BeTrue();
                Press(window, again, Key.Enter, PhysicalKey.Enter);
                opened.Should().ContainSingle().Which.Query.Should().EndWith("scopes=api").And.NotContain("glpat");

                edit.ReadOnlyLevel = true;
                edit.LacksRights.Should().BeFalse("reading is all that was chosen");
                edit.ReadOnlyLevel = false;
                api.Reply = (_, _) => ReadWriteTest;
                edit.Token = "glpat-full-token-0002"; // over the first one
                await Ui.UntilAsync(() => edit.TestOk && edit.TestLine is not "Testing…");
                edit.TestLine.Should().Contain("Read and write: works");
                edit.LacksRights.Should().BeFalse();
            }));

    [Fact]
    public Task TheResultOfAnEarlierTokensTestIsNotShownForTheNextOne() =>
        Ui.RunAsync(() => WithScmDialogAsync(editing: true, async (_, api, edit, _) =>
            {
                await Ui.UntilAsync(() => edit.CanCreate);
                var gate = new TaskCompletionSource();
                api.Gates["/api/scm/test"] = gate.Task;
                api.Reply = (_, body) =>
                    body.Contains("first", StringComparison.Ordinal) ? ReadOnlyTest : ReadWriteTest;

                edit.Token = "glpat-first";
                edit.Token = "";
                edit.TestLine.Should().BeNull();
                edit.Token = "glpat-second";
                gate.SetResult();
                await Ui.UntilAsync(() => api.Posts.Count is 2 && edit.TestLine is not "Testing…");

                edit.TestLine.Should().Contain("Read and write: works");
            }));

    [Fact]
    public Task GithubGetsNoCreateToken() =>
        Ui.RunAsync(() => WithScmDialogAsync(editing: false, (window, api, add, _) =>
            {
                add.Type = ScmFormDialog.Types.Single(t => t.Value == "github");
                add.Address = "https://github.com";
                add.Token = "ghp_secret";
                Ui.Settle();

                Named<StackPanel>(window, "ScmNewToken").IsEffectivelyVisible.Should().BeFalse();
                add.TokenHint.Should().Contain("GitHub: pull requests read and write");
                api.Gets.Should().NotContain("/api/scm/new-token");
                api.Posts.Should().BeEmpty();
                return Task.CompletedTask;
            }));

    [Fact]
    public Task AnScmIsAddedOnceItsFormIsComplete() =>
        Ui.RunAsync(async () =>
        {
            var (api, model, page) = await MachineAsync();
            api.Reply = (path, _) =>
                path.EndsWith("/test", StringComparison.Ordinal)
                    ? """{"test":{"ok":true,"version":"17.2","user":"dev"}}"""
                    : null;

            _ = page.Scm.AddCommand.ExecuteAsync(null);
            var add = await DialogAsync<ScmFormDialog>(model);
            await add.AcceptCommand.ExecuteAsync(null);
            add.Error.Should().StartWith("Name");
            add.Name = "home";
            add.Type = ScmFormDialog.Types.Single(t => t.Value == "github");
            add.Address = "https://github.com";
            add.Token = "ghp_secret";
            await add.TestCommand.ExecuteAsync(null);
            add.TestLine.Should().Be("Connected to version 17.2 as dev.");
            add.AddAliasCommand.Execute(null);
            add.Aliases[0].Text = "git@github.com";
            await add.AcceptCommand.ExecuteAsync(null);

            api.Posts.Select(p => (p.Path, p.Body))
                .Should()
                .Equal(
                    (
                        "/api/scm/test",
                        """{"name":"home","type":"github","url":"https://github.com","token":"ghp_secret"}"""
                    ),
                    (
                        "/api/scm",
                        """{"name":"home","type":"github","url":"https://github.com","token":"ghp_secret","aliases":["git@github.com"]}"""
                    )
                );
            model.Services.Toasts.Items.Should().Contain(t => t.Text == "SCM home added");
        });

    [Fact]
    public Task TelemetryIsTurnedOnWithItsCollectorAndOff() =>
        Ui.RunAsync(async () =>
        {
            var (api, _, page) = await MachineAsync();
            var telemetry = page.Telemetry;
            api.Reply = (_, body) =>
                body.Contains("true", StringComparison.Ordinal)
                    ? """{"telemetry":{"enabled":true,"endpoint":"http://collector:8766/v1/report","last_sent":null}}"""
                    : """{"telemetry":{"enabled":false,"endpoint":"","last_sent":null}}""";

            await telemetry.ToggleCommand.ExecuteAsync(null);
            telemetry.Editing.Should().BeTrue("on asks for the collector first");
            telemetry.Endpoint = "http://collector:8766/v1/report";
            telemetry.Token = "secret";
            await telemetry.SaveCommand.ExecuteAsync(null);
            api.Posts[^1]
                .Should()
                .Be(
                    (
                        "/api/telemetry",
                        """{"enabled":true,"endpoint":"http://collector:8766/v1/report","token":"secret"}""",
                        api.Posts[^1].Origin,
                        "1"
                    )
                );
            telemetry.Heading.Should().Be("Sharing");
            telemetry
                .Note.Should()
                .Be("To http://collector:8766/v1/report; nothing sent yet, at most daily after a sync.");

            await telemetry.ToggleCommand.ExecuteAsync(null);
            api.Posts[^1].Body.Should().Be("""{"enabled":false}""");
            telemetry.Enabled.Should().BeFalse();
        });

    [Fact]
    public Task SharedServersRestartAndStopByTheirKey() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] = """
                {"servers":[{"id":"0123456789abcdef0123456789abcdef","root":"C:\\repos\\fixture","provider":"roslyn-backed-mcp","state":"ready","ready":true,"summary":"ready, 2 sessions, 1.2 GB","project_id":"prj_fixture","project_name":"fixture"},
                            {"id":"fedcba9876543210fedcba9876543210","root":"C:\\repos\\other","provider":"roslyn-backed-mcp","state":"waiting for its first session","summary":"waiting for its first session, 0 sessions"}]}
                """;
            var (_, _, page) = await MachineAsync(api);
            var rows = page.Servers.Rows;

            rows.Select(r => (r.Solution, r.StateWord, r.Detail))
                .Should()
                .Equal(
                    ("fixture", "ready", "roslyn-backed-mcp · 2 sessions · 1.2 GB"),
                    ("other", "waiting for its first session", "roslyn-backed-mcp · 0 sessions")
                );
            rows[0].Href.Should().Be("#/p/prj_fixture/agents/tools");
            rows[1].HasProject.Should().BeFalse();
            (rows[0].Ready, rows[1].Loading).Should().Be((true, true));

            await page.Servers.RestartCommand.ExecuteAsync(rows[0]);
            await page.Servers.StopCommand.ExecuteAsync(page.Servers.Rows[1]);

            api.Posts.Select(p => (p.Path, p.Body))
                .Should()
                .Equal(
                    ("/api/shared-servers/restart", """{"server":"0123456789abcdef0123456789abcdef"}"""),
                    ("/api/shared-servers/stop", """{"server":"fedcba9876543210fedcba9876543210"}""")
                );
        });

    [Fact]
    public Task ASharedServerRowSaysWhetherItsWorkspaceIsReadyLoadingOrFailed() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/shared-servers"] = """
                {"servers":[{"id":"0123456789abcdef0123456789abcdef","root":"C:\\repos\\fixture","provider":"roslyn-backed-mcp","state":"ready","ready":true,"summary":"ready, 1 session","workspace":{"state":"ready","level":"ok","detail":"Harness.slnx loaded in 8.3 s, 21 projects"}},
                            {"id":"1123456789abcdef0123456789abcdef","root":"C:\\repos\\loading","provider":"roslyn-backed-mcp","state":"ready","ready":true,"summary":"ready, 1 session","workspace":{"state":"loading","level":"ok","detail":"loading App.slnx since 21:30:00; a question waits for it"}},
                            {"id":"2123456789abcdef0123456789abcdef","root":"C:\\repos\\broken","provider":"roslyn-backed-mcp","state":"ready","ready":true,"summary":"ready, 1 session","workspace":{"state":"failed","level":"warn","detail":"loading App.slnx failed in 2.1 s: The Request timer expired"}},
                            {"id":"3123456789abcdef0123456789abcdef","root":"C:\\repos\\other","provider":"other-mcp","state":"ready","ready":true,"summary":"ready, 1 session"}]}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/machine");
            var page = model.Page.Should().BeOfType<MachinePage>().Subject;
            await Ui.UntilAsync(() => page.Servers.HasContent);
            Ui.Settle();
            var rows = page.Servers.Rows;

            rows.Select(r => (r.HasWorkspace, r.WorkspaceWarns, r.WorkspaceLine))
                .Should()
                .Equal(
                    (true, false, "workspace ready: Harness.slnx loaded in 8.3 s, 21 projects"),
                    (true, false, "workspace loading: loading App.slnx since 21:30:00; a question waits for it"),
                    (true, true, "workspace failed: loading App.slnx failed in 2.1 s: The Request timer expired"),
                    (false, false, "")
                );
            var shown = window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible)
                .Select(t => t.Text)
                .ToArray();
            shown.Should().Contain("workspace failed: loading App.slnx failed in 2.1 s: The Request timer expired");
            shown.Should().Contain("workspace ready: Harness.slnx loaded in 8.3 s, 21 projects");
            window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Text == "workspace failed: loading App.slnx failed in 2.1 s: The Request timer expired")
                .Classes.Should()
                .Contain("error");
        });

    [Fact]
    public Task SearchWithoutAQueryShowsWhatEachKindIsSearchedBy() =>
        Ui.RunAsync(async () =>
        {
            var (_, api, model) = await Ui.OpenMainAsync(1280, 800, address: "#/search");
            var page = model.Page.Should().BeOfType<SearchPage>().Subject;

            page.ShowsKinds.Should().BeTrue();
            page.Kinds.Select(k => k.Label).Should().Equal("Projects", "Workspaces", "Memories", "Tasks", "Blueprints");
            api.Gets.Should().NotContain("/api/search");

            page.Query = "fixture";
            page.SubmitCommand.Execute(null);
            model.Navigation.Current.Href.Should().Be("#/search?q=fixture");
            await Ui.UntilAsync(() => page.Groups.Count > 0);
            model.Page.Should().BeSameAs(page, "a new query keeps the page");
        });

    [Fact]
    public Task SearchResultsAreGroupedByKindAndLinkToTheirPages() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/search"] = """
                {"query":"live","per_kind":2,"hits":[
                  {"kind":"project","title":"Fixture project","detail":"C:\\repos\\fixture","project_id":"prj_fixture","project":"Fixture project"},
                  {"kind":"memory","title":"Live updates use SSE","detail":"decision","project_id":"prj_fixture","project":"Fixture project"},
                  {"kind":"memory","title":"Write one-line commits","detail":"convention"},
                  {"kind":"task","title":"TASK-0002 Port the Board","detail":"in_progress","project_id":"prj_fixture","project":"Fixture project","ref":"TASK-0002"},
                  {"kind":"workspace","title":"Main workspace","workspace":"main"}]}
                """;
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/search?q=live");
            var page = (SearchPage)model.Page!;
            await Ui.UntilAsync(() => page.Groups.Count > 0);

            api.GetsWithQuery.Should().Contain("/api/search?q=live");
            page.Groups.Select(g => (g.Label, g.Count))
                .Should()
                .Equal(("Projects", "1"), ("Workspaces", "1"), ("Memories", "2+"), ("Tasks", "1"));
            var hrefs = page.Groups.SelectMany(g => g.Hits).Select(h => (h.Hit.Title, h.Href, h.Where)).ToArray();
            hrefs.Should().Contain(("Fixture project", "#/p/prj_fixture/overview", @"C:\repos\fixture"));
            hrefs.Should().Contain(("Main workspace", "#/w/main/overview", ""));
            hrefs.Should().Contain(("Live updates use SSE", "#/p/prj_fixture/knowledge", "Fixture project"));
            hrefs.Should().Contain(("Write one-line commits", "#/knowledge", "you · all your projects"));
            hrefs.Should().Contain(("TASK-0002 Port the Board", "#/p/prj_fixture/work/TASK-0002", "Fixture project"));

            page.Present.Single(k => k.Kind == "memory").On = false;
            page.Groups.Select(g => g.Label).Should().Equal("Projects", "Workspaces", "Tasks");
        });

    [Fact]
    public Task NothingFoundSaysSo() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/search"] = """{"query":"zz","per_kind":20,"hits":[]}""";
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/search?q=zz");
            var page = (SearchPage)model.Page!;

            await Ui.UntilAsync(() => page.Nothing is not null);
            page.Nothing.Should().Be("Nothing matches “zz”");
        });

    [Fact]
    public Task DocsListTheSectionsAndRenderTheMarkdown() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/docs/{slug}"] = Doc;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: api,
                address: "#/docs/guide-what-harness-is-for"
            );
            var page = model.Page.Should().BeOfType<DocsPage>().Subject;
            await Ui.UntilAsync(() => page.Doc is not null);
            Ui.Settle();

            page.Groups.Select(g => (g.Title, g.Intro?.Slug, g.Items.Count))
                .Should()
                .Equal(("Using harness", "guide", 3), ("Reference", "reference", 2));
            page.Groups[0].Items[0].Current.Should().BeTrue();
            (page.Previous?.Slug, page.Next?.Slug).Should().Be(("guide", "guide-how-knowledge-gets-into-memory"));

            var text = window.GetVisualDescendants().OfType<DocsMarkdown>().Single();
            text.Markdown.Should().Be(page.Doc!.Body);
            var document = Markdown.Parse(text.Markdown, text.Pipeline);
            document.Descendants<LinkInline>().Select(link => link.Url).Should().Contain("harness-doc:commands");
            document.Descendants<LinkInline>().Select(link => link.Url).Should().Contain("https://example.com/x");
            var linkEvent = new LinkClickedEventArgs("harness-doc:commands")
            {
                RoutedEvent = MarkdownViewer.LinkClickedEvent,
            };
            text.RaiseEvent(linkEvent);
            linkEvent.Handled.Should().BeTrue();
            model.Route.Item.Should().Be("commands");
        });

    [Theory]
    [InlineData(390)]
    [InlineData(1280)]
    public Task DocsHaveReadableArticleAndOutlinedNavigation(int width) =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/docs/{slug}"] = Doc;
            var (window, _, model) = await Ui.OpenMainAsync(
                width,
                800,
                api: api,
                address: "#/docs/guide-what-harness-is-for"
            );
            var page = (DocsPage)model.Page!;
            await Ui.UntilAsync(() => page.Doc is not null);
            Ui.Settle();
            var view = window.GetVisualDescendants().OfType<DocsView>().Single();
            var article = view.FindControl<StackPanel>("Article")!;
            article.Bounds.Width.Should().BeLessThanOrEqualTo(660);
            view.FindControl<Border>("HeaderSeparator")!.Bounds.Width.Should().BeApproximately(130, 1);
            view.FindControl<Border>("NavigationSeparator")!.Bounds.Height.Should().BeApproximately(1, 0.1);
            var previous = view.FindControl<AppLink>("PreviousDoc")!;
            var next = view.FindControl<AppLink>("NextDoc")!;
            previous.GetVisualDescendants().OfType<TextBlock>().Should().Contain(text => text.Text == "Previous");
            next.GetVisualDescendants().OfType<TextBlock>().Should().Contain(text => text.Text == "Next");
            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                Application.Current!.RequestedThemeVariant = theme;
                Ui.Settle();
                view.TryFindResource("Border", theme, out var border).Should().BeTrue();
                previous.BorderBrush.Should().Be(border);
                next.BorderBrush.Should().Be(border);
                previous.BorderThickness.Left.Should().BeGreaterThan(0);
                next.BorderThickness.Left.Should().BeGreaterThan(0);
                UiChecks.Check(window).Should().BeEmpty();
            }
            next.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            model.Route.Item.Should().Be("guide-how-knowledge-gets-into-memory");
            window.Close();
            Application.Current!.RequestedThemeVariant = ThemeVariant.Default;
        });

    [Fact]
    public Task FollowingADocsLinkShowsThatSection() =>
        Ui.RunAsync(async () =>
        {
            var api = new FixtureApi();
            api.Answers["/api/docs/{slug}"] = Doc;
            var (_, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/docs/guide");
            var page = (DocsPage)model.Page!;
            await Ui.UntilAsync(() => page.Doc is not null);

            model.Navigation.Go("#/docs/commands");

            await Ui.UntilAsync(() => page.Groups.Any(g => g.Items.Any(i => i.Slug == "commands" && i.Current)));
            model.Page.Should().BeSameAs(page);
            api.Gets.Should().Contain("/api/docs/commands");
        });

    [Theory]
    [InlineData("#/machine")]
    [InlineData("#/search")]
    [InlineData("#/search?q=fixture")]
    [InlineData("#/docs/guide")]
    public Task TheMachinePagesPassTheUiChecks(string address) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = new FixtureApi();
                    api.Answers["/api/docs/{slug}"] = Doc;
                    var (window, _, _) = await Ui.OpenMainAsync(width, height, api: api, address: address);
                    await Task.Delay(150);
                    Ui.Settle();
                    return window;
                }
            )
        );

    private const string Doc = """
        {"doc":"guide","slug":"guide-what-harness-is-for","title":"What harness is for",
         "body":"# What harness is for\r\n\r\nIt keeps **bold** memory; `harness docs` lists [the commands](#commands) and [more](https://example.com/x).\r\n\r\n## Steps\r\n\r\n- one\r\n- two\r\n  continued\r\n\r\n| Command | What |\r\n|---|---|\r\n| `harness sync` | indexes |\r\n\r\n```\r\nharness init\r\n```\r\n"}
        """;

    private static async Task<(FixtureApi Api, MainViewModel Model, MachinePage Page)> MachineAsync(
        FixtureApi? api = null,
        IPreferences? preferences = null
    )
    {
        var (_, fixture, model) = await Ui.OpenMainAsync(
            1280,
            800,
            api: api,
            address: "#/machine",
            preferences: preferences
        );
        var page = model.Page.Should().BeOfType<MachinePage>().Subject;
        await Ui.UntilAsync(() =>
            page.Info.HasContent
            && page.Update.HasContent
            && page.Board.HasContent
            && page.Scm.HasContent
            && page.Servers.HasContent
        );
        Ui.Settle();
        return (fixture, model, page);
    }

    private static async Task<T> DialogAsync<T>(MainViewModel model)
        where T : DialogViewModel
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is T);
        Ui.Settle();
        return (T)model.Services.Dialogs.Current!;
    }
}
