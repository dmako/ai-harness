using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Harness.Integration.Sync;
using Xunit;

namespace Harness.Integration.Web;

/// <summary>
/// Per-page timing of the Avalonia UI in a real browser (TASK-0226), opt-in: set HARNESS_UI_PAGE_TIMING to the Markdown
/// file it writes. Every page is opened twice in a fresh browser context: first as the page the browser opens (navigation
/// to runtimeReady, runtimeReady to the page's settled mark), then by changing the address from a settled Home (the
/// address change to the page's settled mark, and the longest main-thread stall meanwhile), then back to Home and to the
/// page again (a page kept built for a quick return, TASK-0018: the address change to its settled mark and the longest
/// stall). Both also report the stalls
/// over 100 ms in the 2.5 s after the page settled and the visuals the UI held then. The settled mark is the shell's
/// (UiHostContext.PageSettled: the page's sections finished their first load) in harnessTimings.pages.
/// With HARNESS_UI_PAGE_TIMING_URL it measures that running harness ui (its own data, its own bundle), else a seeded
/// fixture served with the published bundle (HARNESS_UI_TEST_BUNDLE, else artifacts/ui/wwwroot). The browser is
/// HARNESS_UI_BROWSER. HARNESS_UI_PAGE_TIMING_PROJECT and _WORKSPACE choose the project and workspace (else the first);
/// HARNESS_UI_PAGE_TIMING_ROUTES keeps only the routes containing one of its comma-separated words.
/// </summary>
[Collection("Provider processes")]
public sealed class UiPageTimingTests(SharedBrowser browser)
{
    /// <summary>Records every gap over 100 ms between two animation frames: the main thread was busy.</summary>
    private const string StallLog = """
        window.__stalls = [];
        let last = performance.now();
        const tick = () => {
          const now = performance.now();
          if (now - last > 100) window.__stalls.push({ end: now, ms: now - last });
          last = now;
          requestAnimationFrame(tick);
        };
        requestAnimationFrame(tick);
        """;

    /// <summary>How long after a page settled its stalls still count as its own.</summary>
    private static readonly TimeSpan After = TimeSpan.FromSeconds(2.5);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryPageIsTimedOpenedFirstAndFromHome()
    {
        var output = Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING") is { Length: > 0 } file
            ? Path.GetFullPath(file)
            : throw Xunit.Sdk.SkipException.ForSkip("Set HARNESS_UI_PAGE_TIMING to the Markdown file the per-page timing writes.");
        var executable = Environment.GetEnvironmentVariable("HARNESS_UI_BROWSER") is { Length: > 0 } edge && File.Exists(edge)
            ? edge
            : throw Xunit.Sdk.SkipException.ForSkip("Set HARNESS_UI_BROWSER to a Chrome or Edge executable.");
        if (Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_URL") is { Length: > 0 } url)
        {
            await MeasureAsync(executable, new Uri(url.EndsWith('/', StringComparison.Ordinal) ? url : url + "/"), output);
            return;
        }
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await using var server = await UiFixture.StartAsync(fixture, uiBundle: Bundle());
        await MeasureAsync(executable, server.Client.BaseAddress!, output);
    }

    /// <summary>Times every page of the harness ui at <paramref name="address"/> and writes the table.</summary>
    private async Task MeasureAsync(string executable, Uri address, string output)
    {
        var routes = await RoutesAsync(address);
        var rows = new List<string>();
        foreach (var route in routes)
        {
            var first = await TimedAsync(() => FirstAsync(executable, address, route));
            // Home from Home is no navigation
            var fromHome = route is "#/" ? Timing.None : await TimedAsync(() => FromHomeAsync(executable, address, route));
            rows.Add(
                $"| `{route}` | {Ms(first.Runtime)} | {Ms(first.Loaded)} | {Stalls(first.Later)} | {first.Visuals} "
                + (route is "#/"
                    ? "| – | – | – | – | – | – |"
                    : $"| {Ms(fromHome.Loaded)} | {Ms(fromHome.Longest)} | {Stalls(fromHome.Later)} | {fromHome.Visuals} | {Ms(fromHome.Back)} | {Ms(fromHome.BackLongest)} |")
            );
        }
        var report = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Per-page timing of {address} on {Environment.MachineName}, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC.")
            .AppendLine()
            .AppendLine("| Page | Opened first: navigation → runtime | runtime → loaded | stalls after | visuals | From Home: address → loaded | longest stall | stalls after | visuals | Back again: address → loaded | longest stall |")
            .AppendLine("| --- | ---: | ---: | --- | ---: | ---: | ---: | --- | ---: | ---: | ---: |");
        rows.ForEach(row => report.AppendLine(row));
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(output, report.ToString(), Token);
        TestContext.Current.SendDiagnosticMessage(report.ToString());
        rows.Should().HaveCount(routes.Count);
    }

    /// <summary>Home, the project's and the workspace's views, Machine, Search and Docs.</summary>
    private static async Task<IReadOnlyList<string>> RoutesAsync(Uri address)
    {
        using var http = new HttpClient { BaseAddress = address };
        var projects = await http.GetFromJsonAsync<JsonElement>("api/projects", Token);
        var workspaces = await http.GetFromJsonAsync<JsonElement>("api/workspaces", Token);
        var project = Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_PROJECT") is { Length: > 0 } p
            ? p
            : projects.GetProperty("projects").EnumerateArray().First(x => x.GetProperty("live").GetProperty("state").GetString() == "ok").GetProperty("id").GetString();
        var workspace = Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_WORKSPACE") is { Length: > 0 } w
            ? w
            : workspaces.GetProperty("workspaces").EnumerateArray().Select(x => x.GetProperty("name").GetString()).FirstOrDefault();
        var routes = new List<string> { "#/" };
        routes.AddRange(new[] { "overview", "architecture", "knowledge", "work", "board", "agents", "health" }.Select(v => $"#/p/{project}/{v}"));
        if (workspace is not null)
        {
            routes.AddRange(new[] { "overview", "architecture", "knowledge", "issues", "members" }.Select(v => $"#/w/{Uri.EscapeDataString(workspace)}/{v}"));
        }
        routes.AddRange(["#/machine", "#/search", "#/docs/guide"]);
        // HARNESS_UI_PAGE_TIMING_ROUTES: only the routes containing one of these comma-separated words
        return Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_ROUTES") is { Length: > 0 } only
            ? [.. routes.Where(r => only.Split(',').Any(word => r.Contains(word.Trim(), StringComparison.Ordinal)))]
            : routes;
    }

    private async Task<Timing> FirstAsync(string executable, Uri address, string route)
    {
        await using var isolated = await browser.OpenAsync(executable, Token);
        var page = isolated.Page;
        await page.CommandAsync("Page.enable", new { });
        await page.CommandAsync("Page.addScriptToEvaluateOnNewDocument", new { source = StallLog });
        await page.CommandAsync("Page.navigate", new { url = address + route });
        await page.WaitAsync("Object.keys(globalThis.harnessTimings?.pages || {}).length > 0");
        var loaded = await NumberAsync(page, "Object.values(harnessTimings.pages)[0].at");
        await Task.Delay(After, Token);
        return new Timing(
            await NumberAsync(page, "harnessTimings.runtimeReady"),
            loaded - await NumberAsync(page, "harnessTimings.runtimeReady"),
            0,
            await StallsAsync(page, loaded),
            (int)await NumberAsync(page, "Object.values(harnessTimings.pages)[0].visuals")
        );
    }

    private async Task<Timing> FromHomeAsync(string executable, Uri address, string route)
    {
        await using var isolated = await browser.OpenAsync(executable, Token);
        var page = isolated.Page;
        await page.CommandAsync("Page.enable", new { });
        await page.CommandAsync("Page.addScriptToEvaluateOnNewDocument", new { source = StallLog });
        await page.CommandAsync("Page.navigate", new { url = address + "#/" });
        await page.WaitAsync("Object.keys(globalThis.harnessTimings?.pages || {}).length > 0");
        // Home quiet first: its late frames are not the page's
        await Task.Delay(After, Token);
        var start = await NumberAsync(
            page,
            $"(() => {{ harnessTimings.pages = {{}}; const t = performance.now(); location.hash = {JsonSerializer.Serialize(route)}; return t; }})()"
        );
        await page.WaitAsync("Object.keys(harnessTimings.pages).some(k => k !== '#/')");
        var key = "Object.keys(harnessTimings.pages).find(k => k !== '#/')";
        var loaded = await NumberAsync(page, $"harnessTimings.pages[{key}].at");
        var longest = await NumberAsync(page, $"Math.max(0, ...__stalls.filter(s => s.end > {Num(start)} && s.end - s.ms < {Num(loaded)}).map(s => s.ms))");
        await Task.Delay(After, Token);
        var later = await StallsAsync(page, loaded);
        var visuals = (int)await NumberAsync(page, $"harnessTimings.pages[{key}].visuals");
        await GoAsync(page, "#/");
        await Task.Delay(After, Token);
        var (back, backLongest) = await GoAsync(page, route);
        return new Timing(0, loaded - start, longest, later, visuals) { Back = back, BackLongest = backLongest };
    }

    /// <summary>Changes the address to <paramref name="route"/>: how long until it settled, and the longest stall meanwhile.</summary>
    private static async Task<(double Loaded, double Longest)> GoAsync(BrowserPage page, string route)
    {
        var start = await NumberAsync(
            page,
            $"(() => {{ harnessTimings.pages = {{}}; const t = performance.now(); location.hash = {JsonSerializer.Serialize(route)}; return t; }})()"
        );
        var key = JsonSerializer.Serialize(route);
        await page.WaitAsync($"harnessTimings.pages[{key}] !== undefined");
        var loaded = await NumberAsync(page, $"harnessTimings.pages[{key}].at");
        var longest = await NumberAsync(page, $"Math.max(0, ...__stalls.filter(s => s.end > {Num(start)} && s.end - s.ms < {Num(loaded)}).map(s => s.ms))");
        return (loaded - start, longest);
    }

    /// <summary>A measurement, or <see cref="Timing.TimedOut"/> when the page never settled (a row says so, the rest still run).</summary>
    private static async Task<Timing> TimedAsync(Func<Task<Timing>> measure)
    {
        try
        {
            return await measure();
        }
        catch (TimeoutException)
        {
            return Timing.TimedOut;
        }
    }

    /// <summary>The stalls that ended after <paramref name="loaded"/>: how many, and the longest.</summary>
    private static async Task<(int Count, double Longest)> StallsAsync(BrowserPage page, double loaded)
    {
        var count = await NumberAsync(page, $"__stalls.filter(s => s.end > {Num(loaded)}).length");
        var longest = await NumberAsync(page, $"Math.max(0, ...__stalls.filter(s => s.end > {Num(loaded)}).map(s => s.ms))");
        return ((int)count, longest);
    }

    private static async Task<double> NumberAsync(BrowserPage page, string expression) =>
        (await page.EvaluateAsync(expression)).GetProperty("result").GetProperty("value").GetDouble();

    private static string Num(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private static string Ms(double value) =>
        value switch
        {
            < 0 => "**not settled in 25 s**",
            0 => "–",
            _ => Math.Round(value, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture) + " ms",
        };

    private static string Stalls((int Count, double Longest) stalls) =>
        stalls.Count is 0 ? "none" : $"{stalls.Count}, longest {Math.Round(stalls.Longest, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} ms";

    private static string Bundle()
    {
        var folder = Environment.GetEnvironmentVariable("HARNESS_UI_TEST_BUNDLE") is { Length: > 0 } set
            ? set
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/ui/wwwroot"));
        return File.Exists(Path.Combine(folder, "index.html"))
            ? folder
            : throw Xunit.Sdk.SkipException.ForSkip($"No Avalonia UI bundle at {folder}: publish src/Harness.Ui.Browser first.");
    }

    private sealed record Timing(double Runtime, double Loaded, double Longest, (int Count, double Longest) Later, int Visuals)
    {
        /// <summary>Back to the page after Home: the address change to its settled mark (a kept page).</summary>
        public double Back { get; init; }

        public double BackLongest { get; init; }

        public static Timing None { get; } = new(0, 0, 0, (0, 0), 0);

        /// <summary>Never settled within the wait (Loaded is -1).</summary>
        public static Timing TimedOut { get; } = new(0, -1, 0, (0, 0), 0);
    }
}
