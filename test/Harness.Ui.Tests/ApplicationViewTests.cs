using System.Net;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.Controls;
using Harness.Ui.Services;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;
using static Harness.Ui.Tests.ApplicationFixture;
using static Harness.Ui.Tests.DeploymentFixture;

namespace Harness.Ui.Tests;

/// <summary>
/// Argo CD applications and plain manifests in Architecture (TASK-0308): the section's title, the overview in the order
/// of the sync waves, an application with its sources, its download and its link to another project, folders of
/// manifests, their addresses, and the UI checks.
/// </summary>
public sealed class ApplicationViewTests
{
    private const string Plain = "#/p/prj_fixture/architecture";

    [Theory]
    [InlineData("kubernetes", "Deployment")]
    [InlineData("helm", "Helm Chart")]
    public Task TheSectionIsCalledByWhatThereIs(string deployment, string title) =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi(deployment, charts: deployment is "helm");
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: Plain);
            var section = await DrawnAsync(model);

            Architecture(model).Sections.Select(s => s.Label).Should().Equal(title, "Structure");
            section.IsOverview.Should().BeTrue("there are more applications than charts");
            Href(model).Should().Be(Address + "?show=overview");
            window.Close();
        });

    [Fact]
    public Task TheOverviewHasTheApplicationsInTheOrderTheyAreSynced() =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 900, api: api, address: Address);
            var section = await DrawnAsync(model);
            await Ui.UntilAsync(() => section.Rows.SelectMany(row => row.Nodes).Any(n => Has(n, "project web-shop")));
            Ui.Settle();

            section.Rows.Select(row => row.Label).Should().Equal("Wave -1", "Wave 0", "Wave 5", "Charts", "Manifests");
            section.Rows.Take(3).SelectMany(row => row.Nodes).Select(node => node.Label).Should().Equal(Names);
            section
                .Rows.Take(3)
                .SelectMany(row => row.Nodes)
                .Select(node => $"{node.Meta} {node.Detail}")
                .Should()
                .Equal(
                    "chart certs 1.17.2 to namespace certs",
                    "chart ingress 33.*, and 1 more to namespace ingress",
                    "in this repository: platform/vault to namespace vault",
                    "in this repository: platform/argo to namespace argo",
                    "from elsewhere: https://git.example.org/tools/monitoring.git, deploy/overlays/north to the namespaces its resources name on production-north",
                    "chart web-shop 1.4.0 to namespace shop · project web-shop",
                    "ApplicationSet, chart tenant 0.3.0 to the namespaces its resources name"
                );
            section
                .Rows[4]
                .Nodes.Select(node => node.Label)
                .Should()
                .Equal(Folder, "platform/vault", "the repository's root");
            section.Edges.Should().HaveCount(3, "ingress, vault and argo deploy what is in this repository");
            section.Summary.Should().StartWith("7 applications of Argo CD, in the order it syncs them");
            (section.HasEnvironments, section.HasChips, section.CanGoUp).Should().Be((false, false, false));
            section
                .Picks.Select(pick => pick.Label)
                .Should()
                .StartWith(["Overview, all of it", "certs, an application"])
                .And.Contain("tenants, an ApplicationSet")
                .And.EndWith([
                    "argo, the chart in platform/argo",
                    "platform/ingress-config, 4 manifests",
                    "platform/vault, 1 manifest",
                    "the repository's root, 1 manifest",
                ]);
            View(window).FindControl<Border>("Side")!.IsEffectivelyVisible.Should().BeFalse();
            api.Gets.Should().NotContain(Root + "/helm/deployment", "an overview renders nothing");
            window.Close();
        });

    [Fact]
    public Task SelectingAnApplicationOfThisRepositoryDrawsItsResources() =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi();
            var (window, _, model) = await Ui.OpenMainAsync(1280, 900, api: api, address: Address);
            var section = await DrawnAsync(model);

            section.Selected = NodeOf(section, "argo").Id;
            await DrawnAsync(model, "argo");
            Href(model).Should().Be(Address + "?application=argo");
            section.Rows.Select(row => row.Label).Should().Contain(["Entry", "Workloads", "Configuration"]);
            section.Rows.Select(row => row.Label).Should().Contain(["Access", "Other"], "there are few of them");
            section.Selected.Should().BeNull();
            var facts = section.Application!;
            facts.Facts.Should().Contain(new FactRow("Order", "sync wave 0"));
            facts.Facts.Should().Contain(new FactRow("Deploys to", "namespace argo, the cluster Argo CD runs in"));
            facts
                .Facts.Should()
                .Contain(new FactRow("Sync", "automated, removes what is gone and undoes changes made in the cluster"));
            facts.Sources.Should().ContainSingle().Which.Where.Should().Be("in this repository; a chart");
            section.Picked!.Name.Should().Be("argo");

            // a resource shows beside the graph as a chart's does
            section.Selected = "Deployment.apps/web";
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            section.Panel.FileHead.Should().Be("File");
            api.GetsWithQuery.Should().Contain(Root + "/helm/resource?application=argo&id=Deployment.apps%2Fweb");

            // back, by the button and in the history
            section.ShowOverviewCommand.Execute(null);
            await DrawnAsync(model);
            section.HasApplication.Should().BeFalse();
            model.Services.Host.Navigation.Back();
            await DrawnAsync(model, "argo");
            window.Close();
        });

    [Fact]
    public Task AnApplicationOfARegistryOffersTheDownloadAndIsDrawnAfterIt() =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi();
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                900,
                api: api,
                address: Address + "?application=certs"
            );
            var section = await DrawnAsync(model, "certs");
            section
                .DependenciesHead.Should()
                .Be("A chart this application needs is not here, so what it would add is not drawn");
            section
                .Empty.Should()
                .Be("Nothing to draw yet: the chart this application installs is not on this machine.");
            section
                .Application!.Sources.Should()
                .ContainSingle()
                .Which.Should()
                .Be(
                    new SourceRow(
                        "certs 1.17.2",
                        "a chart from https://charts.example.com/stable",
                        "It gives values of its own, which harness uses and does not show.",
                        null,
                        null
                    )
                );
            api.Posts.Should().BeEmpty("nothing is fetched unasked");

            api.Failures[Root + "/helm/download"] = HttpStatusCode.Conflict;
            api.Answers[Root + "/helm/dependencies"] =
                """{"dependencies":[],"downloads":[{"host":"mirror.example.org","charts":["certs 1.17.2"]}],"failures":[]}""";
            var asking = section.DownloadCommand.ExecuteAsync(null);
            var question = await QuestionAsync(model, null);
            question.Message.Should().StartWith("Harness asks these hosts for the charts this application needs:");
            question.AcceptCommand.Execute(null);
            question = await QuestionAsync(model, question);
            question.Message.Should().Contain("• mirror.example.org (new): certs 1.17.2");
            api.GetsWithQuery.Should().Contain(Root + "/helm/dependencies?application=certs");

            api.Failures.Clear();
            api.Reply = (_, _) =>
                """{"report":{"dependencies":[],"downloads":[],"failures":[]},"downloaded":["certs 1.17.2"],"contacted":["mirror.example.org"],"notes":[]}""";
            api.Answers[Root + "/helm/deployment?application=certs"] = Deployed("application", "certs");
            question.AcceptCommand.Execute(null);
            await asking;
            api.Posts[^1].Body.Should().Be("""{"application":"certs","hosts":["mirror.example.org"]}""");
            section.Rows.Should().NotBeEmpty();
            section.DownloadNote.Should().Be("Downloaded 1 chart.");
            window.Close();
        });

    [Fact]
    public Task AChartOfAnotherProjectLeadsToItsHelmChart() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                900,
                api: PlatformApi(),
                address: Address + "?application=shop"
            );
            var section = await DrawnAsync(model, "shop");
            await Ui.UntilAsync(() => section.Application!.Sources[0].HasLink);
            Ui.Settle();
            section
                .Application!.Sources[0]
                .Href.Should()
                .Be("#/p/prj_shop/architecture/deployment?chart=deploy%2Fweb-shop");
            var button = View(window)
                .GetVisualDescendants()
                .OfType<Button>()
                .Single(one => one is { Name: "OpenProject", IsEffectivelyVisible: true });
            button.Command!.Execute(button.CommandParameter);
            Href(model).Should().StartWith("#/p/prj_shop/architecture/deployment?chart=");
            window.Close();
        });

    [Fact]
    public Task WhatIsElsewhereOrGeneratedIsNamedAndNotDrawn() =>
        Ui.RunAsync(async () =>
        {
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                900,
                api: PlatformApi(),
                address: Address + "?application=monitoring"
            );
            var section = await DrawnAsync(model, "monitoring");
            section
                .Empty.Should()
                .Be("Nothing to draw: what it deploys is not in this repository, and harness does not fetch it.");
            section.Application!.Sources[0].Where.Should().Be("not in this repository, so it is not drawn; v2.1.0");
            section.HasDownload.Should().BeFalse();

            model.Navigate(Address + "?application=vault");
            await DrawnAsync(model, "vault");
            section
                .Application.Sources[0]
                .Where.Should()
                .Contain("taken from this repository")
                .And.Contain("https://git.example.com/shop/mirror.git")
                .And.EndWith("a kustomization");
            window.Close();
        });

    [Fact]
    public Task AnApplicationsOwnYamlIsReadWhenAskedFor() =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi();
            var (window, _, model) = await Ui.OpenMainAsync(
                1280,
                900,
                api: api,
                address: Address + "?application=certs"
            );
            var section = await DrawnAsync(model, "certs");
            api.Gets.Should().NotContain(Root + "/helm/resource");
            section.ToggleDocumentCommand.Execute(null);
            await Ui.UntilAsync(() => section.Document.HasYaml);
            section.Document.YamlText.Should().Contain("kind: Application");
            api.GetsWithQuery.Should().Contain(Root + "/helm/resource?application=certs");

            model.Navigate(Address + "?application=argo");
            await DrawnAsync(model, "argo");
            (section.HasDocument, section.Document.HasYaml).Should().Be((false, false));
            window.Close();
        });

    [Fact]
    public Task ManifestsAreChosenByTheirFolder() =>
        Ui.RunAsync(async () =>
        {
            var kept = new InMemoryPreferences();
            var api = PlatformApi("kubernetes", charts: false, applications: false);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 900, api: api, address: Plain, preferences: kept);
            var section = await DrawnAsync(model);
            section.Rows.Should().ContainSingle().Which.Label.Should().Be("Manifests");
            section.Summary.Should().StartWith("6 manifests outside of charts, in 3 folders.");
            api.Gets.Should().NotContain(Root + "/helm/links", "there is no application to link");

            View(window).FindControl<ComboBox>("ChartPicker")!.SelectedIndex = 3;
            await Ui.UntilAsync(() => section is { Drawing: false, IsOverview: false });
            Href(model).Should().Be(Address + "?manifests=.", "the root has a name in an address");
            section.Summary.Should().Be("8 resources, as the files declare them.");
            section.HasApplication.Should().BeFalse();
            section.HasEnvironments.Should().BeFalse();
            section.Selected = "Secret/login";
            await Ui.UntilAsync(() => section.Panel.HasYaml);
            section.Panel.IsSecret.Should().BeTrue();
            section.Panel.Keys.Should().Be("user\npassword");
            window.Close();

            // remembered, and what is gone gives way with a word
            (window, _, model) = await Ui.OpenMainAsync(1280, 900, api: api, address: Address, preferences: kept);
            await Ui.UntilAsync(() => Href(model).EndsWith("?manifests=.", StringComparison.Ordinal));
            model.Navigate(Address + "?manifests=gone");
            section = await DrawnAsync(model);
            section.Notice.Should().Be("There is no manifest in “gone” any more, so this is the overview.");
            window.Close();
        });

    [Fact]
    public Task ASingleFolderIsShownAtOnce() =>
        Ui.RunAsync(async () =>
        {
            var api = PlatformApi("kubernetes", charts: false, applications: false);
            api.Answers[Root + "/helm"] =
                $$"""{"charts":[],"applications":[],"manifests":[{"path":"{{Folder}}","files":3,"resources":4}]}""";
            var (window, _, model) = await Ui.OpenMainAsync(1280, 900, api: api, address: Plain);
            await Ui.UntilAsync(() => Architecture(model)?.Deployment is { HasRows: true, Drawing: false });
            var section = Architecture(model).Deployment;
            (section.HasPicks, section.CanGoUp, section.IsOverview).Should().Be((false, false, false));
            await Ui.UntilAsync(() => Href(model) == Address + "?manifests=platform%2Fingress-config");
            window.Close();
        });

    [Theory]
    [InlineData("?show=overview")]
    [InlineData("?application=ingress")]
    [InlineData("?application=certs")]
    [InlineData("?manifests=.")]
    [InlineData("long")]
    public Task PassesTheUiChecks(string what) =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var api = PlatformApi();
                    if (what is "long")
                    {
                        var word = string.Concat(Enumerable.Repeat("a-long-name-", 12)) + new string('x', 80);
                        api.Answers[Root + "/helm"] = api.Answers[Root + "/helm"]
                            .Replace("registry.example.com", word, StringComparison.Ordinal)
                            .Replace("\"name\":\"ingress\"", $"\"name\":\"{word}\"", StringComparison.Ordinal)
                            .Replace("33.*", word, StringComparison.Ordinal);
                    }
                    var (window, _, model) = await Ui.OpenMainAsync(
                        width,
                        height,
                        api: api,
                        address: Address + (what is "long" ? "?application=ingress" : what)
                    );
                    await Ui.UntilAsync(() =>
                        Architecture(model)?.Deployment is { HasContent: true, Drawing: false } one
                        && (one.HasRows || one.HasEmpty)
                    );
                    if (what is "?application=certs")
                    {
                        Architecture(model).Deployment.ToggleDocumentCommand.Execute(null);
                        await Ui.UntilAsync(() => Architecture(model).Deployment.Document.HasYaml);
                    }
                    for (var i = 0; i < 6; i++)
                    {
                        Ui.Settle();
                    }
                    return window;
                }
            )
        );

    private static bool Has(GraphNode node, string text) =>
        node.Detail?.Contains(text, StringComparison.Ordinal) is true;

    private static GraphNode NodeOf(DeploymentSection section, string name) =>
        section.Rows.SelectMany(row => row.Nodes).First(node => node.Label == name);

    private static ArchitectureViewModel Architecture(MainViewModel model) =>
        ((model.Page as ProjectPage)?.Body as ArchitectureViewModel)!;

    /// <summary>Waits until the application is drawn, or the overview without one.</summary>
    private static async Task<DeploymentSection> DrawnAsync(MainViewModel model, string? application = null)
    {
        await Ui.UntilAsync(() =>
            Architecture(model)?.Deployment is { HasContent: true, Drawing: false } section
            && (application is null ? section.IsOverview : section.Application?.Name == application)
            && Href(model).Contains('?', StringComparison.Ordinal)
        );
        Ui.Settle();
        return Architecture(model).Deployment;
    }

    private static async Task<ConfirmDialog> QuestionAsync(MainViewModel model, ConfirmDialog? before)
    {
        await Ui.UntilAsync(() => model.Services.Dialogs.Current is ConfirmDialog now && now != before);
        return (ConfirmDialog)model.Services.Dialogs.Current!;
    }

    private static string Href(MainViewModel model) => model.Services.Host.Navigation.Current.Href;

    private static DeploymentView View(Window window) =>
        window.GetVisualDescendants().OfType<DeploymentView>().Single();
}
