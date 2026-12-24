using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Harness.Ui.ViewModels;
using Harness.Ui.Views;
using Xunit;

namespace Harness.Ui.Tests;

/// <summary>
/// The tables that scroll sideways below a minimum width (Architecture › Packages, Change coupling, Health's index
/// freshness) with long content (TASK-0300): the columns keep their widths, the content wraps inside them and the
/// header and every row share the same column edges.
/// </summary>
public sealed class TableLayoutTests
{
    private const string Root = "/api/projects/prj_fixture";
    private const string Many = "many-advisories";
    private const string LongName =
        "@example-corporation/platform-engineering-design-system-react-components-with-a-long-name";
    private const string LongVersion = "19.0.0-experimental-65a56d0e-20241020.0+build.abcdef0123456789";

    [Theory]
    [InlineData(1280)]
    [InlineData(900)]
    public Task PackagesKeepTheirColumnsAndRowHeightsWithManyAdvisories(int width) =>
        Ui.RunAsync(async () =>
        {
            var without = await OpenPackagesAsync(PackagesApi(many: false), width);
            var edges = Edges(Header(without), without);
            var heights = Rows(without).ToDictionary(r => r.Name, r => r.Grid.Bounds.Height);
            without.Close();

            var window = await OpenPackagesAsync(PackagesApi(), width);
            var rows = Rows(window);
            Edges(Header(window), window).Should().Equal(edges, "the header's columns do not depend on the rows");
            foreach (var row in rows)
            {
                Edges(row.Grid, window).Should().Equal(edges, $"the row of {row.Name} shares the header's columns");
            }

            var many = rows.Single(r => r.Name == Many);
            var pills = Pills(many.Grid);
            pills.Should().HaveCount(25);
            foreach (var pill in pills)
            {
                pill.IsEffectivelyVisible.Should().BeTrue();
                var at = At(pill, window);
                at.Left.Should().BeGreaterThanOrEqualTo(edges[3] - 0.5);
                at.Right.Should().BeLessThanOrEqualTo(edges[4] + 0.5);
                at.Bottom.Should().BeLessThanOrEqualTo(At(many.Grid, window).Bottom + 0.5);
            }
            pills
                .Select(p => At(p, window).Top)
                .Distinct()
                .Should()
                .HaveCountGreaterThan(3, "they wrap onto several lines");
            foreach (var other in rows.Where(r => r.Name != Many))
            {
                other.Grid.Bounds.Height.Should().BeApproximately(heights[other.Name], 0.5);
            }
            if (width is 1280)
            {
                var scroll = Scroller(window, "PackageRows");
                scroll
                    .Extent.Width.Should()
                    .BeLessThanOrEqualTo(scroll.Viewport.Width + 0.5, "nothing scrolls sideways");
            }
            window.Close();
        });

    [Theory]
    [InlineData(1280)]
    [InlineData(800)]
    [InlineData(390)]
    public Task PackagesKeepLongNamesVersionsAndMarksInsideTheirColumns(int width) =>
        Ui.RunAsync(async () =>
        {
            var window = await OpenPackagesAsync(PackagesApi(), width);
            var edges = Edges(Header(window), window);
            var row = Rows(window).Single(r => r.Name == LongName);
            row.Grid.GetVisualDescendants()
                .OfType<Border>()
                .Should()
                .Contain(b => b.Name == "PkgDeprecated" && b.IsEffectivelyVisible);
            Edges(row.Grid, window).Should().Equal(edges);
            foreach (var grid in Rows(window).Select(r => r.Grid))
            {
                AssertInsideColumns(grid, edges, window);
            }
            window.Close();
        });

    [Theory]
    [InlineData(800)]
    [InlineData(390)]
    public Task PackagesScrollSidewaysOnlyBelowTheirMinimumWidth(int width) =>
        Ui.RunAsync(async () =>
        {
            var window = await OpenPackagesAsync(PackagesApi(), width);
            var scroll = Scroller(window, "PackageRows");
            scroll.Viewport.Width.Should().BeLessThan(720);
            scroll.Extent.Width.Should().BeApproximately(720, 0.5, "the table is its minimum width and no wider");
            window.Close();
        });

    [Fact]
    public Task PackagesWithManyAdvisoriesAndLongNamesPassTheUiChecks() =>
        Ui.RunAsync(() => UiChecks.AssertAsync((width, height) => OpenPackagesAsync(PackagesApi(), width, height)));

    [Fact]
    public Task PackagesAreLaidOutAgainWhenTheWindowIsResized() =>
        Ui.RunAsync(async () =>
        {
            var narrow = await OpenPackagesAsync(PackagesApi(), 1000);
            var narrowEdges = Edges(Header(narrow), narrow);
            var narrowHeights = Rows(narrow).Select(r => r.Grid.Bounds.Height).ToArray();
            narrow.Close();

            var window = await OpenPackagesAsync(PackagesApi(), 1400);
            var wideEdges = Edges(Header(window), window);
            var wideHeights = Rows(window).Select(r => r.Grid.Bounds.Height).ToArray();
            wideEdges.Should().NotEqual(narrowEdges);

            foreach (
                var (width, edges, heights) in new[]
                {
                    (1000, narrowEdges, narrowHeights),
                    (1400, wideEdges, wideHeights),
                }
            )
            {
                window.Width = width;
                Ui.Settle();
                // within a pixel: Avalonia's Grid may give the odd pixel of two equal star columns to either after a resize
                foreach (var grid in Rows(window).Select(r => r.Grid).Prepend(Header(window)))
                {
                    Edges(grid, window)
                        .Zip(edges, (at, expected) => Math.Abs(at - expected))
                        .Max()
                        .Should()
                        .BeLessThanOrEqualTo(1);
                }
                Rows(window).Select(r => r.Grid.Bounds.Height).Should().Equal(heights);
            }
            window.Close();
        });

    [Theory]
    [InlineData(1280)]
    [InlineData(1100)]
    public Task ChangeCouplingKeepsItsColumnsWithLongContent(int width) =>
        Ui.RunAsync(async () =>
        {
            var path =
                "src/"
                + string.Join('/', Enumerable.Repeat("a-long-folder-name", 6))
                + "/AnExtremelyLongFileNameThatGoesOnAndOn.cs";
            var partners = string.Join(
                ",",
                Enumerable
                    .Range(1, 12)
                    .Select(n => $$"""{"path":"src/Partners/ALongPartnerFileNameNumber{{n}}.cs","commits":{{n}}}""")
            );
            var api = new FixtureApi();
            api.Answers[Root + "/coupling"] = $$"""
                {"hotspots":[{"path":"{{path}}","commits":40,"complexity":12,"partners":[{{partners}}]},
                  {"path":"a.cs","commits":2,"complexity":1,"partners":[]}],
                 "missing":[],"window_days":180}
                """;
            var (window, _, model) = await Ui.OpenMainAsync(
                width,
                800,
                api: api,
                address: "#/p/prj_fixture/architecture/coupling"
            );
            await Ui.UntilAsync(() =>
                model.Page is ProjectPage { Body: ArchitectureViewModel { Coupling.HasContent: true } }
            );
            Ui.Settle();

            var view = window.GetVisualDescendants().OfType<ArchitectureView>().Single();
            var header = view.FindControl<Grid>("CouplingHeader")!;
            AssertTable(
                window,
                header,
                Scroller(window, "CouplingRows"),
                RowGrids(view.FindControl<ItemsControl>("CouplingRows")!),
                2
            );
            window.Close();
        });

    [Fact]
    public Task IndexFreshnessKeepsItsColumnsWithALongFailure() =>
        Ui.RunAsync(async () =>
        {
            var failure = string.Join(' ', Enumerable.Repeat("the graph provider could not read the index", 20));
            var api = new FixtureApi();
            api.Answers[Root + "/health"] = Fixtures
                .Health()
                .Replace("the graph provider timed out after 120 s", failure, StringComparison.Ordinal);
            var (window, _, model) = await Ui.OpenMainAsync(1280, 800, api: api, address: "#/p/prj_fixture/health");
            await Ui.UntilAsync(() =>
                model.Page is ProjectPage { Body: HealthViewModel { HasContent: true, Refreshing: false } }
            );
            Ui.Settle();

            var view = window.GetVisualDescendants().OfType<HealthView>().Single();
            var rows = view.GetVisualDescendants().OfType<ItemsControl>().Single(i => i.Name == "Fresh");
            var header = ((Panel)rows.GetVisualParent()!).GetVisualDescendants().OfType<Grid>().First();
            AssertTable(window, header, Scroller(window, "Fresh"), RowGrids(rows), 2);
            window.Close();
        });

    /// <summary>The header and every row share the columns, hold their content inside them, and nothing scrolls sideways.</summary>
    private static void AssertTable(
        Window window,
        Grid header,
        ScrollViewer scroll,
        IReadOnlyList<Grid> rows,
        int count
    )
    {
        var edges = Edges(header, window);
        rows.Should().HaveCount(count);
        foreach (var row in rows)
        {
            Edges(row, window).Should().Equal(edges);
            AssertInsideColumns(row, edges, window);
        }
        scroll.Extent.Width.Should().BeLessThanOrEqualTo(scroll.Viewport.Width + 0.5, "nothing scrolls sideways");
    }

    /// <summary>Every visible text, pill and button of a row ends inside the column its cell is in.</summary>
    private static void AssertInsideColumns(Grid row, double[] edges, Window window)
    {
        foreach (var cell in row.Children.Where(c => c.IsEffectivelyVisible))
        {
            var column = Grid.GetColumn(cell);
            var shown = cell.GetSelfAndVisualDescendants()
                .OfType<Control>()
                .Where(c => c is TextBlock or Button || c.Classes.Contains("pill"))
                .Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0);
            foreach (var control in shown)
            {
                var at = At(control, window);
                var what = $"{control.GetType().Name} {(control as TextBlock)?.Text} in column {column}";
                at.Left.Should().BeGreaterThanOrEqualTo(edges[column] - 0.5, what);
                at.Right.Should().BeLessThanOrEqualTo(edges[column + 1] + 0.5, what);
                if (control is TextBlock text)
                {
                    text.TextLayout.WidthIncludingTrailingWhitespace.Should()
                        .BeLessThanOrEqualTo(text.Bounds.Width + 1, what);
                }
            }
        }
    }

    private static Rect At(Visual visual, Visual root) =>
        new(visual.TranslatePoint(default, root)!.Value, visual.Bounds.Size);

    /// <summary>Where each column starts and the last one ends, in the window.</summary>
    private static double[] Edges(Grid grid, Visual root)
    {
        var x = At(grid, root).X;
        List<double> edges = [x];
        foreach (var column in grid.ColumnDefinitions)
        {
            x += column.ActualWidth;
            edges.Add(Math.Round(x, 2, MidpointRounding.AwayFromZero));
        }
        return [.. edges];
    }

    private static ScrollViewer Scroller(Window window, string items) =>
        window
            .GetVisualDescendants()
            .OfType<ItemsControl>()
            .Single(i => i.Name == items)
            .GetVisualAncestors()
            .OfType<ScrollViewer>()
            .First();

    private static Grid[] RowGrids(ItemsControl items) =>
        [
            .. items
                .GetVisualDescendants()
                .OfType<Border>()
                .Where(b => b.Classes.Contains("trow"))
                .Select(b => (Grid)b.Child!),
        ];

    private static Grid Header(Window window) =>
        window.GetVisualDescendants().OfType<ArchitectureView>().Single().FindControl<Grid>("PackagesHeader")!;

    private static (string Name, Grid Grid)[] Rows(Window window) =>
        [
            .. RowGrids(window.GetVisualDescendants().OfType<ItemsControl>().Single(i => i.Name == "PackageRows"))
                .Select(grid => (((PackageDependency)grid.DataContext!).Name, grid)),
        ];

    private static Border[] Pills(Grid row) =>
        [.. row.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("advisory"))];

    private static async Task<Window> OpenPackagesAsync(FixtureApi api, int width, int height = 800)
    {
        var (window, _, model) = await Ui.OpenMainAsync(
            width,
            height,
            api: api,
            address: "#/p/prj_fixture/architecture/packages"
        );
        await Ui.UntilAsync(() =>
            model.Page is ProjectPage { Body: ArchitectureViewModel a }
            && a.Structure.Dependencies.Rows.Any(r => r.IsNewer)
        );
        Ui.Settle();
        return window;
    }

    /// <summary>
    /// An npm project: two ordinary packages, one with a long name, long versions and a deprecation, and (with
    /// <paramref name="many"/>) one with 25 advisories.
    /// </summary>
    private static FixtureApi PackagesApi(bool many = true)
    {
        (string Name, string Version)[] packages =
        [
            ("left-pad", "1.0.0"),
            ("lodash", "4.17.21"),
            (LongName, LongVersion),
            .. many ? new[] { (Many, "1.0.0") } : [],
        ];
        var inventory = new JsonArray();
        var marks = new JsonObject();
        foreach (var (name, version) in packages)
        {
            inventory.Add(
                new JsonObject
                {
                    ["name"] = name,
                    ["declared"] = version,
                    ["version"] = version,
                    ["source"] = "registry",
                    ["section"] = "dependencies",
                }
            );
            var advisories = new JsonArray();
            var count = name switch
            {
                Many => 25,
                LongName => 2,
                _ => 0,
            };
            for (var n = 0; n < count; n++)
            {
                advisories.Add(
                    new JsonObject
                    {
                        ["severity"] = n % 3 is 0 ? "high" : "moderate",
                        ["url"] = $"https://github.com/advisories/GHSA-{n:d4}-abcd-efgh",
                        ["versions"] = "< 2.0.0",
                    }
                );
            }
            var mark = new JsonObject
            {
                ["version"] = version,
                ["latest"] = name == LongName ? "20" + LongVersion : "99.0.0",
                ["vulnerabilities"] = advisories,
            };
            if (name == LongName)
            {
                mark["deprecated"] = "no longer supported";
            }
            marks[$"npm:{name}@{version}"] = mark;
        }
        var structure = JsonNode.Parse(
            File.ReadAllText(Path.Combine(Fixtures.Folder, "api", "projects", "{id}", "structure.json"))
        )!;
        structure["inventory"] = new JsonObject
        {
            ["manifests"] = new JsonArray(
                new JsonObject
                {
                    ["path"] = "package.json",
                    ["name"] = "client",
                    ["ecosystem"] = "npm",
                    ["lock"] = "package-lock.json",
                    ["packages"] = inventory,
                }
            ),
        };
        var api = new FixtureApi();
        api.Answers[Root + "/structure"] = structure.ToJsonString();
        api.Answers[Root + "/packages"] = new JsonObject { ["packages"] = marks }.ToJsonString();
        return api;
    }
}
