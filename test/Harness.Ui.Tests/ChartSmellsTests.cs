using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.ViewModels;
using Xunit;
using static Harness.Ui.Tests.DeploymentFixture;

namespace Harness.Ui.Tests;

/// <summary>
/// Architecture › Structure of a repository with a chart (TASK-0307): its smells, also where nothing else is known,
/// without the parts about code.
/// </summary>
public sealed class ChartSmellsTests
{
    private const string Page = "#/p/prj_fixture/architecture/structure";

    internal static JsonObject Smell(string kind, string level, string title, string evidence, string file = "web") =>
        new()
        {
            ["kind"] = kind,
            ["level"] = level,
            ["title"] = title,
            ["why"] = "Why it matters.",
            ["fix"] = "How to fix it.",
            ["key"] = $"{kind}:deploy/shop/templates/{file}.yaml#Deployment",
            ["status"] = "new",
            ["project"] = "deploy/shop",
            ["evidence"] = new JsonArray(evidence),
            ["source"] = new JsonObject { ["provider"] = "harness", ["tool"] = "internal/charts" },
            ["basis"] = "fact",
        };

    internal static FixtureApi SmellsApi(bool code = false, bool synced = true, params JsonObject[] smells)
    {
        var api = ShopApi(code);
        var data = JsonNode.Parse(Structure(code, "helm"))!.AsObject();
        data["findings"] = new JsonArray([.. smells]);
        data["snapshot"] = synced
            ? new JsonObject
            {
                ["id"] = 1,
                ["taken_at"] = "2026-07-01T10:00:00Z",
                ["found"] = smells.Length,
                ["added"] = smells.Length,
                ["changed"] = 0,
                ["gone"] = 0,
            }
            : null;
        api.Answers[Root + "/structure"] = data.ToJsonString();
        if (!code)
        {
            api.Answers[Root + "/stack"] = """{"stack":null,"uses":[]}""";
        }
        return api;
    }

    private static async Task<(Window Window, StructureSection Section)> OpenAsync(
        FixtureApi api,
        int width = 1280,
        int height = 800
    )
    {
        var (window, _, model) = await Ui.OpenMainAsync(width, height, api: api, address: Page);
        ArchitectureViewModel? Shown() => (model.Page as ProjectPage)?.Body as ArchitectureViewModel;
        await Ui.UntilAsync(() => Shown() is { Structure.HasContent: true, ShowsStructure: true });
        Ui.Settle();
        return (window, Shown()!.Structure);
    }

    private static IReadOnlyList<string> Texts(Window window) =>
        [
            .. window
                .GetVisualDescendants()
                .OfType<TextBlock>()
                .Where(text => text.IsEffectivelyVisible)
                .Select(text => text.Text ?? ""),
        ];

    [Fact]
    public Task ARepositoryWithOnlyAChartShowsItsSmellsAndNoEmptyParts() =>
        Ui.RunAsync(async () =>
        {
            var api = SmellsApi(
                smells: Smell(
                    "container-image",
                    "warn",
                    "Deployment web: example/web has no tag in dev and prod",
                    "deploy/shop/templates/web.yaml (Deployment web, container web: example/web has no tag, in dev, prod)"
                )
            );
            var (window, section) = await OpenAsync(api);

            (section.Known, section.ShowSmells, section.ShowUnknown, section.ShowBuiltOn)
                .Should()
                .Be((false, true, false, false));
            var row = section.Board.Groups.Should().ContainSingle().Subject.Shown.Should().ContainSingle().Subject;
            (row.CanMark, row.CanTask).Should().Be((true, true));
            var texts = Texts(window);
            texts.Should().Contain("Smells").And.Contain("Deployment web: example/web has no tag in dev and prod");
            texts.Should().NotContain(text => text.StartsWith("No .NET", StringComparison.Ordinal));
            texts.Should().NotContain("Built on");
            window.Close();
        });

    [Theory]
    [InlineData(true, "✓ No problems found in the charts*")]
    [InlineData(false, "The problems of charts are found by a sync.")]
    public Task WithoutSmellsItSaysWhetherAnyoneLooked(bool synced, string text) =>
        Ui.RunAsync(async () =>
        {
            var (window, section) = await OpenAsync(SmellsApi(synced: synced));
            section.Board.Okay.Should().Match(text);
            section.Board.HasFindings.Should().BeFalse();
            window.Close();
        });

    [Fact]
    public Task BesideCodeTheyAreSmellsLikeTheOthers() =>
        Ui.RunAsync(async () =>
        {
            var api = SmellsApi(code: true, smells: Smell("chart-package", "warn", "Chart shop: x", "Chart.yaml"));
            var (window, section) = await OpenAsync(api);
            section.Known.Should().BeTrue();
            section.Board.Groups.Should().ContainSingle();
            section.Board.Okay.Should().StartWith("✓ No structural smells");
            window.Close();
        });

    [Theory]
    [InlineData("chart-template")]
    [InlineData("chart-dependency")]
    [InlineData("chart-package")]
    [InlineData("chart-credential")]
    [InlineData("resource-reference")]
    [InlineData("container-resources")]
    [InlineData("container-probe")]
    [InlineData("container-image")]
    [InlineData("application-revision")]
    public void EveryKindHasItsWords(string kind)
    {
        Findings.Kind(kind).Should().NotBe(kind);
        Findings.Risk(kind).Should().NotBeNullOrEmpty();
    }

    [Fact]
    public Task PassesTheUiChecks() =>
        Ui.RunAsync(() =>
            UiChecks.AssertAsync(
                async (width, height) =>
                {
                    var path = "deploy/shop/templates/" + new string('x', 90) + ".yaml";
                    var api = SmellsApi(
                        smells:
                        [
                            Smell(
                                "chart-template",
                                "problem",
                                path + ": does not render in prod",
                                path + ":4 (it fails)"
                            ),
                            .. Enumerable
                                .Range(1, 4)
                                .Select(i =>
                                    Smell(
                                        "container-resources",
                                        "info",
                                        $"Deployment w{i}: no resource limits",
                                        path,
                                        "w" + i
                                    )
                                ),
                        ]
                    );
                    var (window, section) = await OpenAsync(api, width, height);
                    section.Board.Groups[1].IsOpen = true;
                    Ui.Settle();
                    return window;
                }
            )
        );
}
