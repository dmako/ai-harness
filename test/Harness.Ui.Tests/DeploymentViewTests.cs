using System.Net;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;
using static Harness.Ui.Tests.DeploymentFixture;

namespace Harness.Ui.Tests;

/// <summary>
/// Architecture › Helm Chart (TASK-0306): when it is listed, its environments and their address, the graph with facts
/// and YAML, comparing, missing charts and their download, failed templates, hundreds of resources, and the UI checks.
/// </summary>
public sealed class DeploymentViewTests
{
    private const string Plain = "#/p/prj_fixture/architecture";
    private const string Web = "Deployment.apps/web";

    [Theory]
    [InlineData(false, "helm", "Helm Chart", "Helm Chart,Structure")]
    [InlineData(
        true,
        "helm",
        "Structure",
        "Structure,Layers,Packages,Complexity,Change coupling,Side effects,Helm Chart"
    )]
    [InlineData(true, "", "Structure", "Structure,Layers,Packages,Complexity,Change coupling,Side effects")]
    [InlineData(null, null, "Structure", "Structure,Layers,Packages,Complexity,Change coupling,Side effects")] // an older server
    public Task WhatIsDeployedAndTheCodeDecideTheSections(
        bool? code,
        string? deployment,
        string shown,
        string listed
    ) =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi(code, deployment);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Plain);
            await Ui.UntilAsync(() => Shown(model) is { Structure.HasContent: true });
            Ui.Settle();

            Architecture(model).Sections.Select(s => s.Label).Should().Equal(listed.Split(','));
            Architecture(model).Sections.Single(s => s.Selected).Label.Should().Be(shown);
            if (shown is "Helm Chart")
            {
                await DrawnAsync(model);
                Href(model).Should().Be(Address + "?chart=deploy%2Fshop&environment=default");
                // Structure has an address of its own there, for the smells
                model.Navigate(Architecture(model).Sections[1].Href);
                await Ui.UntilAsync(() => Architecture(model).ShowsStructure);
                Href(model).Should().Be(Plain + "/structure");
            }
            else
            {
                api.Gets.Should().NotContain(path => path.StartsWith(Root + "/helm", StringComparison.Ordinal));
            }
            window.Close();
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task TheAddressWaitsToLearnOfTheChart(bool chart) =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi(code: true, chart ? "helm" : "");
            var held = new TaskCompletionSource();
            api.Hold = path => path is Root + "/structure" ? held.Task : Task.CompletedTask;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Address + "?environment=dev");
            await Ui.UntilAsync(() => Shown(model) is { Complexity.HasContent: true });
            Ui.Settle();
            var architecture = Architecture(model);

            architecture
                .ShowsDeployment.Should()
                .BeTrue("the address names it, and nothing says yet that there is none");
            architecture.Sections.Single(s => s.Selected).Label.Should().Be("Helm Chart");
            architecture.Deployment.Loading.Should().BeTrue();
            api.Gets.Should().NotContain(Root + "/helm");
            Href(model).Should().Be(Address + "?environment=dev");

            held.SetResult();
            await Ui.UntilAsync(() => architecture.Structure.HasContent);
            if (chart)
            {
                await DrawnAsync(model, "dev");
                architecture.Deployment.Environment!.Id.Should().Be("dev");
            }
            else
            {
                await Ui.UntilAsync(() => Href(model) is Plain);
                architecture.ShowsStructure.Should().BeTrue();
                architecture.Sections.Should().NotContain(s => s.Label == "Helm Chart");
                api.Gets.Should().NotContain(Root + "/helm");
            }
            window.Close();
        });

    [Fact]
    public Task ASectionAboutCodeLeadsToTheChartWhereThereIsNoCode() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                800,
                api: ShopApi(code: false),
                address: Plain + "/layers"
            );
            await DrawnAsync(model);

            Architecture(model).ShowsDeployment.Should().BeTrue();
            Href(model).Should().StartWith(Address);
            window.Close();
        });

    [Fact]
    public Task TheEnvironmentIsInTheAddressAndRememberedForTheProject() =>
        Ui.RunAsync(async () =>
        {
            var kept = new InMemoryPreferences();
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Address, preferences: kept);
            var section = await DrawnAsync(model);
            section.Environment!.Id.Should().Be("default", "the chart's own values come first");
            section
                .Environments.Select(e => e.Label)
                .Should()
                .Equal("default, the chart's own values", "dev", "prod", "preview, a layer over dev");
            section.Picks.Select(c => c.Label).Should().Equal("shop, deploy/shop", "common, deploy/common, a library");

            // chosen in the combo itself
            View(window).FindControl<ComboBox>("EnvironmentPicker")!.SelectedIndex = 3;
            await DrawnAsync(model, "preview");
            Href(model).Should().Be(Address + "?chart=deploy%2Fshop&environment=preview");
            api.GetsWithQuery.Should()
                .ContainSingle(g => g == Root + "/helm/deployment?chart=deploy%2Fshop&environment=preview");
            window.Close();

            // opened again without a choice in the address: the last one
            (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: ShopApi(), address: Address, preferences: kept);
            section = await DrawnAsync(model, "preview");
            section.HasNotice.Should().BeFalse();
            Href(model).Should().EndWith("environment=preview");

            // the address wins, and Back and Forward go through it
            model.Navigate(Address + "?chart=deploy%2Fshop&environment=dev&compare=prod");
            await DrawnAsync(model, "dev");
            section.Compare!.Id.Should().Be("prod");
            window.Close();
        });

    [Fact]
    public Task AnEnvironmentThatIsGoneGivesWayWithAWord() =>
        Ui.RunAsync(async () =>
        {
            var kept = new InMemoryPreferences();
            kept.Set(DeploymentSection.Preference("prj_fixture"), "chart=deploy%2Fshop&environment=old");
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Address, preferences: kept);
            var section = await DrawnAsync(model);
            section.Notice.Should().Be("There is no environment “old” any more, so this is default.");
            View(window).FindControl<Border>("Notice")!.IsEffectivelyVisible.Should().BeTrue();
            Href(model).Should().EndWith("environment=default");

            section.Environment = section.Environments[1];
            await DrawnAsync(model, "dev");
            section.HasNotice.Should().BeFalse("a choice of one's own needs no word");

            model.Navigate(Address + "?chart=gone&environment=dev");
            await Ui.UntilAsync(() => section.HasNotice);
            section.Notice.Should().Be("There is no chart in “gone” any more, so this is shop.");
            window.Close();
        });

    [Fact]
    public Task AnOlderAnswerNeverReplacesANewerChoice() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Address);
            var section = await DrawnAsync(model);
            api.Answers[Root + "/helm/deployment?environment=dev"] = Deployment("dev", "[]", "[]");
            var slow = new TaskCompletionSource();
            var first = true;
            api.Hold = path =>
            {
                var wait = first && path == Root + "/helm/deployment";
                first &= !wait;
                return wait ? slow.Task : Task.CompletedTask;
            };

            section.Environment = section.Environments[1]; // dev, slow
            await Ui.UntilAsync(() => !first);
            section.Stale.Should().BeTrue("the graph is still the earlier one's");
            section.Environment = section.Environments[2]; // prod
            await DrawnAsync(model, "prod");
            slow.SetResult();
            Ui.Settle();
            await Task.Delay(50, TestContext.Current.CancellationToken);
            Ui.Settle();

            section.Environment.Id.Should().Be("prod");
            section.HasRows.Should().BeTrue("dev, which came late, has none");
            section.Stale.Should().BeFalse();
            window.Close();
        });

    [Theory]
    [InlineData(Plain + "/layers")] // another section
    [InlineData("#/p/prj_fixture/work")] // another view, the page kept hidden
    public Task LeavingEndsTheRequestsAndComingBackTakesThemUpAgain(string elsewhere) =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var asked = 0;
            var cancelled = false;
            var never = new TaskCompletionSource();
            api.Hold = path => path == Root + "/helm/deployment" && asked++ is 0 ? never.Task : Task.CompletedTask;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Address + "?environment=dev");
            await Ui.UntilAsync(() => asked is 1);
            var section = Architecture(model).Deployment;
            section.PropertyChanged += (_, e) =>
                cancelled |= e.PropertyName is nameof(DeploymentSection.Drawing) && !section.Drawing;

            model.Navigate(elsewhere);
            await Ui.UntilAsync(() => cancelled);
            section.HasRows.Should().BeFalse();
            section.HasDrawError.Should().BeFalse("leaving is no failure");
            Ui.Settle();
            asked.Should().Be(1);

            model.Navigate(Address);
            await DrawnAsync(model, "dev");
            section.HasRows.Should().BeTrue();
            asked.Should().Be(2);
            window.Close();
        });

    [Fact]
    public Task SelectingAResourceLightsItsLinksAndShowsItsFactsAndYaml() =>
        Ui.RunAsync(async () =>
        {
            var (window, api, model) = await Ui.OpenMainAsync(1280, 1000, api: ShopApi(), address: Address);
            var section = await DrawnAsync(model);
            section
                .Rows.Select(row => row.Label)
                .Should()
                .Equal("Entry", "Services", "Workloads", "Configuration", "Storage");
            section
                .Chips.Select(chip => (chip.Label, chip.On))
                .Should()
                .Equal(
                    ("Ingress 1", true),
                    ("Service 1", true),
                    ("Deployment 1", true),
                    ("ConfigMap 1", true),
                    ("Secret 2", true),
                    ("PersistentVolumeClaim 1", true),
                    ("ServiceAccount 1", false),
                    ("Gadget 1", false)
                );
            section
                .Summary.Should()
                .StartWith("8 resources, rendered as release “shop” in namespace “default”: harness assumes these two");

            var graph = Graph(window);
            Click(graph.NodeFor(Web)!);
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            Ui.Settle();
            graph.NodeFor(Web)!.Classes.Should().Contain("sel");
            graph.NodeFor("ConfigMap/web")!.Classes.Should().Contain("rel-out");
            graph.NodeFor("Service/web")!.Classes.Should().Contain("rel-in");
            graph.NodeFor("Secret/tls")!.Classes.Should().Contain("dim");
            var panel = section.Panel;
            panel.Line.Should().Be("Deployment · apps/v1");
            panel
                .Facts.Select(f => (f.Label, f.Value))
                .Should()
                .Equal(
                    ("Replicas", "2"),
                    ("Images", "registry.example.com/shop/web:1.4.0 (web)\nbusybox:1.37 (wait, runs first)"),
                    ("Port", "8080 (http)")
                );
            panel
                .Uses.Rows.Select(r => r.AccessibleName)
                .Should()
                .Equal(
                    "uses ConfigMap web",
                    "uses, if there Secret login",
                    "uses PersistentVolumeClaim files",
                    "uses ServiceAccount web"
                );
            panel.UsedBy.Rows.Single().AccessibleName.Should().Be("selected by Service web");
            panel.Place.Should().Be("deploy/shop/templates/web.yaml:1");
            panel.Yaml.Single().Text.Should().Contain("replicas: 2");
            api.GetsWithQuery.Should()
                .Contain(Root + "/helm/resource?chart=deploy%2Fshop&environment=default&id=Deployment.apps%2Fweb");

            // a link leads on, and switches on the kind the filter hides
            section.PickCommand.Execute(panel.Uses.Rows[3]);
            Ui.Settle();
            section.Selected.Should().Be("ServiceAccount/web");
            section.Chips.Single(chip => chip.Key == "ServiceAccount").On.Should().BeTrue();
            graph.NodeFor("ServiceAccount/web").Should().NotBeNull();
            window.Close();
        });

    [Fact]
    public Task ASecretShowsItsKeysOnly() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/resource"] = """
                {"resource":{"id":"Secret/login","kind":"Secret","name":"login","group":"configuration"},
                 "yaml":"kind: Secret\ndata:\n  password: (hidden)\n","cut":false}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);

            section.Selected = "Secret/login";
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            Ui.Settle();
            section.Panel.Keys.Should().Be("user\npassword");
            section.Panel.HasPacked.Should().BeTrue("its template is in a packed chart, so there is no file to open");
            View(window)
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Single(t => t.Name == "SecretNote")
                .IsEffectivelyVisible.Should()
                .BeTrue();

            // one the chart only names: no YAML is asked for
            var reads = api.Gets.Count(g => g == Root + "/helm/resource");
            section.Selected = "Secret/tls";
            Ui.Settle();
            section.Panel.Origin.Should().StartWith("The chart names it but does not declare it");
            section.Panel.HasYaml.Should().BeFalse();
            api.Gets.Count(g => g == Root + "/helm/resource").Should().Be(reads);
            window.Close();
        });

    [Fact]
    public Task ALongYamlIsShownInPartsAndCopiedWhole() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var yaml =
                string.Join('\n', Enumerable.Range(1, 450).Select(i => $"line{i}: 1"))
                + "\nlong: "
                + new string('x', 5000);
            api.Answers[Root + "/helm/resource"] =
                $$"""{"resource":{"id":"{{Web}}","kind":"Deployment","name":"web","group":"workload"},"yaml":{{Quote(yaml)}},"cut":true}""";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);
            section.Selected = Web;
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            var panel = section.Panel;

            panel.Yaml.Should().ContainSingle().Which.Text.Should().EndWith("line200: 1");
            panel.MoreYamlLabel.Should().Be("Show 200 of 251 more lines");
            panel.YamlNote.Should().Contain("the end is missing");
            panel.MoreYamlCommand.Execute(null);
            panel.MoreYamlLabel.Should().Be("Show 51 more lines");
            panel.MoreYamlCommand.Execute(null);
            panel.HasMoreYaml.Should().BeFalse();
            panel.Yaml[^1].Text.Length.Should().BeLessThan(1500, "a very long line is cut where it is shown");
            panel.YamlText.Should().Be(yaml);

            // the parts are what they were without colours, the long line cut
            string.Join('\n', panel.Yaml.Select(part => part.Text)).Should().Be(yaml[..^4606] + "…");
            Ui.Settle();
            window
                .GetVisualDescendants()
                .OfType<CodeView>()
                .Select(view => view.Text)
                .Should()
                .Equal(panel.Yaml.Select(part => part.Text));
            window.Close();
        });

    [Fact]
    public Task ComparingMarksWhatDiffersAndShowsTheFields() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                1600,
                api: api,
                address: Address + "?chart=deploy%2Fshop&environment=prod"
            );
            var section = await DrawnAsync(model, "prod");
            section.Comparisons.Select(c => c.Id).Should().Equal("", "default", "dev", "preview");

            View(window).FindControl<ComboBox>("ComparePicker")!.SelectedIndex = 2;
            await Ui.UntilAsync(() => section.HasDifferences && !section.Drawing);
            Ui.Settle();
            Href(model).Should().Be(Address + "?chart=deploy%2Fshop&environment=prod&compare=dev");
            api.GetsWithQuery.Should().Contain(Root + "/helm/compare?chart=deploy%2Fshop&from=dev&to=prod");
            section
                .Differences.Should()
                .Be("Against dev: 1 added (only here), 1 removed (only in dev), 1 changed, 5 the same.");
            section.Incomplete.Should().StartWith("Some of this may be no real difference");
            section.Uncompared.Should().Be("Not compared are the values of 1 Secret, only the keys: login.");
            var graph = Graph(window);
            graph.NodeFor(Web)!.Classes.Should().Contain("is-changed");
            graph
                .NodeFor("ServiceAccount/web")!
                .Classes.Should()
                .Contain("is-added", "a kind that is off by default shows when it differs");
            graph.NodeFor("removed:CronJob.batch/seed")!.Classes.Should().Contain("is-removed");
            AutomationProperties.GetName(graph.NodeFor(Web)!).Should().Be("Deployment web changed");

            section.Selected = Web;
            section.Panel.Change.Should().Be("Changed against dev.");
            section
                .Panel.Fields.Rows.Select(f => (f.Path, f.From, f.To))
                .Should()
                .Equal(
                    ("spec.replicas", "1", "2"),
                    ("spec.template.spec.containers[web].resources.limits.memory", "not set", "512Mi")
                );

            // what only the other one has is read from there
            section.Selected = "removed:CronJob.batch/seed";
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            api.GetsWithQuery.Should()
                .Contain(Root + "/helm/resource?chart=deploy%2Fshop&environment=dev&id=CronJob.batch%2Fseed");

            section.OnlyDifferences = true;
            section
                .Rows.SelectMany(row => row.Nodes)
                .Select(node => node.State)
                .Should()
                .BeEquivalentTo("changed", "added", "removed");

            // choosing the one compared with turns it round
            section.Environment = section.Environments.Single(e => e.Id == "dev");
            await DrawnAsync(model, "dev");
            section.Compare!.Id.Should().Be("prod");
            window.Close();
        });

    [Fact]
    public Task AFailedComparisonLeavesTheGraph() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Failures[Root + "/helm/compare"] = HttpStatusCode.InternalServerError;
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                1000,
                api: api,
                address: Address + "?environment=prod&compare=dev"
            );
            var section = await DrawnAsync(model, "prod");

            section.HasRows.Should().BeTrue();
            section.CompareError.Should().Be("Could not compare them: 500: fixture failure 500");
            window.Close();
        });

    [Fact]
    public Task MissingChartsAndFailedTemplatesAreNamedBesideWhatRendered() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Deployment("default", more: Troubles);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);

            section.HasRows.Should().BeTrue();
            section.DependenciesHead.Should().StartWith("2 charts this one needs are not here");
            section
                .Dependencies.Rows.Select(r => (r.Name, r.State))
                .Should()
                .Equal(("cache ^18.0.0", "missing, from charts.example.com"), ("base 2.x", "missing, needed by auth"));
            section.Dependencies.Rows[1].FixLine.Should().Be("Fix: Write the repository's address in Chart.yaml.");
            section.FailuresHead.Should().StartWith("3 files could not be rendered");
            section
                .Failures.Rows.Select(r => (r.Lead, r.File))
                .Should()
                .Equal(
                    ("The chart stops here", "templates/queue.yaml"),
                    ("Needs a chart that is not here", "templates/cache.yaml"),
                    ("Harness's renderer cannot do this yet; the chart may be fine", "templates/worker.yaml")
                );
            api.Posts.Should().BeEmpty("opening the page downloads nothing");
            window.Close();
        });

    [Theory]
    [InlineData(
        Troubles,
        "Nothing to draw yet: a chart this one needs is missing, and its templates failed without it."
    )]
    [InlineData(
        ",\"failures\":[{\"file\":\"values.yaml\",\"kind\":\"chart\",\"reason\":\"url is required\"}]",
        "Nothing to draw: the templates failed, as listed above."
    )]
    [InlineData("", "The chart renders no resource with these values. A tool that deploys it may switch more on.")]
    public Task AnEmptyGraphSaysWhy(string more, string why) =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Deployment("default", "[]", "[]", more);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);

            section.Empty.Should().Be(why);
            View(window).FindControl<TextBlock>("Empty")!.IsEffectivelyVisible.Should().BeTrue();
            window.Close();
        });

    [Fact]
    public Task ALibraryChartSaysThatItDeploysNothing() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers.Remove(Root + "/helm/deployment?environment=default");
            api.Answers[Root + "/helm/deployment"] = Deployment("default", "[]", "[]");
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                1000,
                api: api,
                address: Address + "?chart=deploy%2Fcommon"
            );
            var section = await DrawnAsync(model);

            section
                .Empty.Should()
                .Be("This is a library chart: it offers templates to other charts and deploys nothing itself.");
            window.Close();
        });

    [Fact]
    public Task DownloadAsksFirstAsksAgainForNewHostsAndDrawsAgain() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Deployment("default", more: Troubles);
            api.Answers[Root + "/helm/dependencies"] = """
                {"dependencies":[],"downloads":[{"host":"charts.example.com","charts":["cache ^18.0.0"]},{"host":"mirror.example.org","charts":["base 2.x"]}],"failures":[]}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);

            // no is no
            var asking = section.DownloadCommand.ExecuteAsync(null);
            var question = await QuestionAsync(model);
            question.Title.Should().Be("Download the missing charts?");
            question
                .Message.Should()
                .Contain("• charts.example.com: cache ^18.0.0")
                .And.Contain("the repository stays as it is");
            question.CancelCommand.Execute(null);
            await asking;
            api.Posts.Should().BeEmpty();

            // the server knows of another host by now: asked again, naming it
            api.Failures[Root + "/helm/download"] = HttpStatusCode.Conflict;
            asking = section.DownloadCommand.ExecuteAsync(null);
            question = await QuestionAsync(model);
            question.AcceptCommand.Execute(null);
            await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog again && again != question);
            question = await QuestionAsync(model);
            question.Title.Should().Be("Ask other hosts too?");
            question.Message.Should().Contain("• mirror.example.org (new): base 2.x");
            api.Failures.Clear();
            api.Reply = (_, _) => """
                {"report":{"dependencies":[
                    {"name":"cache","range":"^18.0.0","state":"missing","parent":"","problem":{"kind":"auth","reason":"it asks for a login.","fix":"Put the chart into charts/."}}],
                  "downloads":[],"failures":[]},
                 "downloaded":["base 2.1.0"],"contacted":["charts.example.com","files.example.net"],"notes":[]}
                """;
            var draws = Draws(api);
            question.AcceptCommand.Execute(null);
            await asking;

            JsonNode
                .Parse(api.Posts[^1].Body)!
                .ToJsonString()
                .Should()
                .Be("""{"chart":"deploy/shop","values":[],"hosts":["charts.example.com","mirror.example.org"]}""");
            Draws(api).Should().Be(draws + 1, "the graph is drawn again");
            section.DownloadNote.Should().Be("Downloaded 1 chart. They led on to files.example.net.");
            section.Dependencies.Rows[0].Reason.Should().Be("The download failed: it asks for a login.");
            section.Dependencies.Rows[0].FixLine.Should().Be("Fix: Put the chart into charts/.");
            window.Close();
        });

    [Fact]
    public Task ARunningDownloadShowsAndCanBeCancelled() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Deployment("default", more: Troubles);
            api.Delays[Root + "/helm/download"] = TimeSpan.FromMinutes(5);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);
            var asking = section.DownloadCommand.ExecuteAsync(null);
            (await QuestionAsync(model)).AcceptCommand.Execute(null);
            await Ui.UntilAsync(() => section.Downloading);
            Ui.Settle();
            section.DownloadLine.Should().Be("Downloading 1 chart from charts.example.com…");
            section.CanDownload.Should().BeFalse();
            var stop = View(window).FindControl<Button>("DownloadStop")!;
            stop.IsEffectivelyVisible.Should().BeTrue();

            Click(stop);
            await asking;
            section.Downloading.Should().BeFalse();
            section.DownloadNote.Should().Be("The download was cancelled.");
            section.CanDownload.Should().BeTrue();

            // one that fails says so
            api.Delays.Clear();
            api.Failures[Root + "/helm/download"] = HttpStatusCode.BadRequest;
            asking = section.DownloadCommand.ExecuteAsync(null);
            (await QuestionAsync(model)).AcceptCommand.Execute(null);
            await asking;
            section.DownloadError.Should().Be("Could not download: 400: fixture failure 400");
            window.Close();
        });

    [Fact]
    public Task AFailedRenderSaysSoAndLeavesNoGraphOfAnotherEnvironment() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, address: Address);
            var section = await DrawnAsync(model);
            api.Failures[Root + "/helm/deployment"] = HttpStatusCode.InternalServerError;
            section.Environment = section.Environments[1];
            await Ui.UntilAsync(() => section.HasDrawError);

            section.DrawError.Should().Be("Could not draw it: 500: fixture failure 500");
            section.HasRows.Should().BeFalse();
            section.HasSelection.Should().BeFalse();
            api.Failures.Clear();
            section.DrawAgainCommand.Execute(null);
            await DrawnAsync(model, "dev");
            section.HasDrawError.Should().BeFalse();
            section.HasRows.Should().BeTrue();
            window.Close();
        });

    [Fact]
    public Task ASyncDrawsAgainAndKeepsTheSelectionAndTheFilter() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: api, fastLive: true, address: Address);
            var section = await DrawnAsync(model);
            section.Selected = Web;
            section.Chips.Single(chip => chip.Key == "ConfigMap").On = false;
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            var node = Graph(window).NodeFor(Web);
            var draws = Draws(api);

            api.Change("""{"projects":["prj_fixture"],"kinds":{"prj_fixture":["sync"]}}""");
            await Ui.UntilAsync(() => Draws(api) > draws && !section.Drawing);
            Ui.Settle();

            section.Selected.Should().Be(Web);
            section.Chips.Single(chip => chip.Key == "ConfigMap").On.Should().BeFalse();
            Graph(window).NodeFor(Web).Should().BeSameAs(node);
            window.Close();
        });

    [Fact]
    public Task HundredsOfResourcesAreBuiltOnlyWhereTheyAreInView() =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Large(80);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1100, api: api, address: Address);
            var section = await DrawnAsync(model);
            var graph = Graph(window);
            for (var i = 0; i < 10; i++)
            {
                Ui.Settle();
            }
            section.Rows.Sum(row => row.Nodes.Count).Should().Be(400);
            section.Big.Should().BeTrue("lines of hundreds show only for the one in focus");
            graph.BuiltNodes.Should().BeInRange(8, 60);
            window.GetVisualDescendants().Count().Should().BeLessThan(1500);
            graph.NodeFor("PersistentVolumeClaim/part-079").Should().BeNull();

            var scroll = View(window).FindControl<ScrollViewer>("GraphScroll")!;
            scroll.Bounds.Height.Should().BeLessThan(800, "the panel stays beside the graph");
            scroll.ScrollToEnd();
            await Ui.UntilAsync(() => graph.NodeFor("PersistentVolumeClaim/part-079") is { IsVisible: true });
            graph.BuiltNodes.Should().BeInRange(8, 60);

            // a resource far away is brought into view from the panel
            section.Selected = "PersistentVolumeClaim/part-079";
            section.PickCommand.Execute(section.Panel.UsedBy.Rows.Single());
            await Ui.UntilAsync(() => graph.NodeFor("Deployment/part-079") is { } node && InView(node, scroll));

            // and one application alone is read as one
            section.ShowLinkedCommand.Execute(null);
            section
                .Rows.SelectMany(row => row.Nodes)
                .Select(node => node.Label)
                .Should()
                .Equal(Enumerable.Repeat("part-079", 5));
            section.LinkedLine.Should().Be("Only what is linked with Deployment part-079 is shown.");
            section.ShowWholeCommand.Execute(null);
            section.Rows.Sum(row => row.Nodes.Count).Should().Be(400);
            window.Close();
        });

    [Fact]
    public Task TheWayBackToTheWholeGraphHasTheAccentOnlyWhileTheGraphIsFiltered() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(1280, 1000, api: ShopApi(), address: Address);
            var section = await DrawnAsync(model);
            var view = View(window);
            var line = view.FindControl<WrapPanel>("LinkedPart")!;
            var back = view.FindControl<Button>("ShowWhole")!;
            var all = section.Rows.Sum(row => row.Nodes.Count);
            line.IsEffectivelyVisible.Should().BeFalse();

            section.Selected = Web;
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            var only = view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ShowLinked");
            Click(only);
            Ui.Settle();

            line.IsEffectivelyVisible.Should().BeTrue();
            section.Rows.Sum(row => row.Nodes.Count).Should().BeLessThan(all);
            back.Classes.Should().Contain("primary").And.NotContain("ghost");
            back.TryFindResource("Fill", back.ActualThemeVariant, out var fill).Should().BeTrue();
            back.Background.Should().BeSameAs(fill);
            foreach (var other in new[] { only, view.FindControl<Button>("AllKinds")! })
            {
                other.Classes.Should().Contain("ghost").And.NotContain("primary");
            }

            Click(back);
            Ui.Settle();

            line.IsEffectivelyVisible.Should().BeFalse();
            section.Rows.Sum(row => row.Nodes.Count).Should().Be(all);
            section.Selected.Should().Be(Web);
            window.Close();
        });

    [Theory]
    [InlineData(1280)]
    [InlineData(390)]
    public Task TheKeyboardReachesCombosFiltersAndEveryResource(int width) =>
        Ui.RunAsync(async () =>
        {
            var api = ShopApi();
            api.Answers[Root + "/helm/deployment?environment=default"] = Large(30);
            var (window, _, model) = await Ui.OpenMainAsync(width, 844, api: api, address: Address);
            var section = await DrawnAsync(model);
            Ui.Settle();
            var stops = new List<string?>();
            for (var i = 0; i < 80 && Focused(window)?.Classes.Contains("anode") is not true; i++)
            {
                Press(window, Key.Tab);
                stops.Add(Focused(window) is { } control ? AutomationProperties.GetName(control) : null);
            }
            stops
                .Should()
                .ContainInOrder(
                    "Chart",
                    "Environment",
                    "Compare with",
                    "Show all kinds",
                    "Ingress 30",
                    "Service 30",
                    "Ingress part-000"
                );

            // the graph is one stop, whose arrow keys reach every resource, built or not
            HashSet<string?> reached = [AutomationProperties.GetName(Focused(window)!)];
            for (var i = 1; i < 150; i++)
            {
                Press(window, Key.Right);
                reached.Add(AutomationProperties.GetName(Focused(window)!));
            }
            reached.Should().HaveCount(150);
            InView(Focused(window)!, View(window).FindControl<ScrollViewer>("GraphScroll")!).Should().BeTrue();
            Press(window, Key.Home);
            Press(window, Key.Down);
            AutomationProperties.GetName(Focused(window)!).Should().StartWith("Ingress part-0");
            Press(window, Key.End);
            Press(window, Key.Up);
            Press(window, Key.Enter);
            section.Selected.Should().StartWith("PersistentVolumeClaim/part-0");
            Press(window, Key.Tab);
            AutomationProperties.GetName(Focused(window)!).Should().Be("Close the resource");
            window.Close();
        });

    [Theory]
    [InlineData("plain")]
    [InlineData("compared")]
    [InlineData("troubles")]
    [InlineData("large")]
    [InlineData("long")]
    [InlineData("linked")]
    public Task PassesTheUiChecks(string what) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = ShopApi(code: what is not "plain");
                    var word = string.Concat(Enumerable.Repeat("a-long-name-", 12)) + new string('x', 80);
                    api.Answers[Root + "/helm/deployment?environment=prod"] = what switch
                    {
                        "troubles" => Deployment("prod", more: Troubles),
                        "large" => Large(60),
                        "long" => Deployment(
                            "prod",
                            Resources
                                .Replace("\"web\"", Quote(word), StringComparison.Ordinal)
                                .Replace("shop.example.com", word + ".example.com", StringComparison.Ordinal)
                                .Replace("Gadget", "Gadget" + new string('y', 60), StringComparison.Ordinal),
                            more: Troubles
                                .Replace("charts.example.com", word, StringComparison.Ordinal)
                                .Replace("queue.url", word, StringComparison.Ordinal)
                        ),
                        _ => Deployment("prod"),
                    };
                    var compare = what is "compared" ? "&compare=dev" : "";
                    var (window, _, model) = await Ui.OpenMainAsync(
                        width,
                        height,
                        api: api,
                        address: $"{Address}?environment=prod{compare}"
                    );
                    var section = await DrawnAsync(model, "prod");
                    if (what is not "troubles")
                    {
                        section.AllKindsCommand.Execute(null);
                        section.Selected = section.Rows[what is "long" ? 0 : 2].Nodes[^1].Id;
                        await Ui.UntilAsync(() => section.Panel.HasYaml);
                    }
                    if (what is "linked")
                    {
                        section.ShowLinkedCommand.Execute(null);
                        section.HasLinkedOf.Should().BeTrue();
                    }
                    for (var i = 0; i < 6; i++)
                    {
                        Ui.Settle();
                    }
                    return window;
                }
            )
        );

    /// <summary>The project's Architecture, once it is what the page shows.</summary>
    private static ArchitectureViewModel? Shown(MainViewModel model) =>
        (model.Page as ProjectPage)?.Body as ArchitectureViewModel;

    private static ArchitectureViewModel Architecture(MainViewModel model) =>
        (ArchitectureViewModel)((ProjectPage)model.Page!).Body!;

    /// <summary>Waits until the graph shows <paramref name="environment"/>, or the first one.</summary>
    private static async Task<DeploymentSection> DrawnAsync(MainViewModel model, string environment = "default")
    {
        await Ui.UntilAsync(() =>
            Shown(model)?.Deployment is { HasContent: true, Drawing: false } section
            && section.Environment?.Id == environment
            && Href(model).Contains("environment=", StringComparison.Ordinal)
        );
        Ui.Settle();
        return Architecture(model).Deployment;
    }

    private static async Task<ConfirmDialog> QuestionAsync(MainViewModel model)
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog);
        return (ConfirmDialog)model.Services.Dialogs.Current!;
    }

    private static int Draws(FixtureApi api) => api.Gets.Count(g => g == Root + "/helm/deployment");

    private static string Href(MainViewModel model) => model.Services.Host.Navigation.Current.Href;

    private static DeploymentView View(Window window) =>
        window.GetVisualDescendants().OfType<DeploymentView>().Single();

    private static LayerGraph Graph(Window window) => View(window).FindControl<LayerGraph>("Graph")!;

    private static void Click(Button button)
    {
        if (button.Command is { } command)
        {
            command.Execute(button.CommandParameter);
            return;
        }
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
    }

    private static Control? Focused(Window window) => window.FocusManager?.GetFocusedElement() as Control;

    private static bool InView(Control control, Control box) =>
        control.TranslatePoint(default, box) is { } at
        && at.Y >= -1
        && at.Y + control.Bounds.Height <= box.Bounds.Height + 1;

    private static void Press(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        window.KeyRelease(key, RawInputModifiers.None, PhysicalKey.None, null);
        Ui.Settle();
    }
}
