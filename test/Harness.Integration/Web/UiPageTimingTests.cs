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
            : throw Xunit.Sdk.SkipException.ForSkip(
                "Set HARNESS_UI_PAGE_TIMING to the Markdown file the per-page timing writes."
            );
        var executable =
            Environment.GetEnvironmentVariable("HARNESS_UI_BROWSER") is { Length: > 0 } edge && File.Exists(edge)
                ? edge
                : throw Xunit.Sdk.SkipException.ForSkip("Set HARNESS_UI_BROWSER to a Chrome or Edge executable.");
        if (Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_URL") is { Length: > 0 } url)
        {
            await MeasureAsync(
                executable,
                new Uri(url.EndsWith('/', StringComparison.Ordinal) ? url : url + "/"),
                output
            );
            return;
        }
        using var fixture = await SyncFixture.CreateAsync();
        UiFixtureShapeTests.Seed(fixture);
        await using var server = await UiFixture.StartAsync(fixture, uiBundle: Bundle());
        await MeasureAsync(executable, server.Client.BaseAddress!, output);
    }

    /// <summary>
    /// Architecture › Helm Chart with a chart of 400 resources (TASK-0306): opened, then its graph scrolled with the
    /// wheel from end to end, a resource selected, and the keyboard's End. The table goes beside the pages' one, as
    /// <c>name-deployment.md</c>, with a picture of the page at the start, after scrolling and after the selection.
    /// </summary>
    [Fact]
    public async Task AChartOfHundredsOfResourcesOpensAndScrolls()
    {
        var output = Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING") is { Length: > 0 } file
            ? Path.ChangeExtension(Path.GetFullPath(file), null) + "-deployment"
            : throw Xunit.Sdk.SkipException.ForSkip(
                "Set HARNESS_UI_PAGE_TIMING to the Markdown file the per-page timing writes."
            );
        var executable =
            Environment.GetEnvironmentVariable("HARNESS_UI_BROWSER") is { Length: > 0 } edge && File.Exists(edge)
                ? edge
                : throw Xunit.Sdk.SkipException.ForSkip("Set HARNESS_UI_BROWSER to a Chrome or Edge executable.");
        using var fixture = await SyncFixture.CreateAsync();
        WriteLargeChart(fixture);
        await fixture.CommitAsync("a large chart");
        await using var server = await UiFixture.StartAsync(fixture, uiBundle: Bundle());
        var address = server.Client.BaseAddress!;
        var projects = await server.Client.GetFromJsonAsync<JsonElement>("api/projects", Token);
        var id = projects.GetProperty("projects")[0].GetProperty("id").GetString();
        var answer = await server.Client.GetFromJsonAsync<JsonElement>(
            $"api/projects/{id}/helm/deployment?chart=deploy",
            Token
        );
        answer.GetProperty("resources").GetArrayLength().Should().Be(400);
        var route = $"#/p/{id}/architecture/deployment?environment=default";

        var first = await FirstAsync(executable, address, route);
        var fromHome = await FromHomeAsync(executable, address, route);
        var report = new StringBuilder()
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"A chart of 400 resources on {Environment.MachineName}, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC."
            )
            .AppendLine()
            .AppendLine("| Step | Time | Longest gap between two frames | Stalls over 100 ms after |")
            .AppendLine("| --- | ---: | ---: | --- |")
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"| opened first (runtime to loaded, {first.Visuals} visuals) | {Ms(first.Loaded)} | – | {Stalls(first.Later)} |"
            )
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"| from Home | {Ms(fromHome.Loaded)} | {Ms(fromHome.Longest)} | {Stalls(fromHome.Later)} |"
            )
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"| back again from Home | {Ms(fromHome.Back)} | {Ms(fromHome.BackLongest)} | – |"
            );

        await using var isolated = await browser.OpenAsync(executable, Token);
        var page = isolated.Page;
        await page.CommandAsync("Page.enable", new { });
        await page.CommandAsync(
            "Emulation.setDeviceMetricsOverride",
            new
            {
                width = 1280,
                height = 900,
                deviceScaleFactor = 1,
                mobile = false,
            }
        );
        await page.CommandAsync(
            "Page.addScriptToEvaluateOnNewDocument",
            new { source = StallLog.Replace("> 100", "> 0", StringComparison.Ordinal) }
        );
        await page.CommandAsync("Page.navigate", new { url = address + route });
        await page.WaitAsync("Object.keys(globalThis.harnessTimings?.pages || {}).length > 0");
        await Task.Delay(After, Token);
        await PictureAsync(page, output + "-opened.png");
        async Task StepAsync(string what, Func<Task> act)
        {
            await page.EvaluateAsync("void (__stalls = [])");
            await act();
            await Task.Delay(TimeSpan.FromSeconds(1), Token);
            var longest = await NumberAsync(page, "Math.max(0, ...__stalls.map(s => s.ms))");
            var over = await NumberAsync(page, "__stalls.filter(s => s.ms > 100).length");
            report.AppendLine(CultureInfo.InvariantCulture, $"| {what} | – | {Ms(longest)} | {over} |");
        }
        const int X = 500;
        const int Y = 650;
        await StepAsync("wheel down, 120 notches 30 ms apart", () => WheelAsync(page, X, Y, 120, 120));
        await PictureAsync(page, output + "-scrolled.png");
        await StepAsync("wheel back up", () => WheelAsync(page, X, Y, 120, -120));
        await StepAsync("a resource selected", async () =>
        {
            foreach (var type in new[] { "mouseMoved", "mousePressed", "mouseReleased" })
            {
                var button = type is "mouseMoved" ? "none" : "left";
                await page.CommandAsync(
                    "Input.dispatchMouseEvent",
                    new
                    {
                        type,
                        x = X,
                        y = Y,
                        button,
                        clickCount = 1,
                    }
                );
            }
        });
        await PictureAsync(page, output + "-selected.png");
        await StepAsync("End, the last resource", async () =>
        {
            foreach (var type in new[] { "keyDown", "keyUp" })
            {
                await page.CommandAsync(
                    "Input.dispatchKeyEvent",
                    new
                    {
                        type,
                        key = "End",
                        code = "End",
                        windowsVirtualKeyCode = 35,
                    }
                );
            }
        });
        await PictureAsync(page, output + "-end.png");
        await File.WriteAllTextAsync(output + ".md", report.ToString(), Token);
        TestContext.Current.SendDiagnosticMessage(report.ToString());
    }

    private static async Task WheelAsync(BrowserPage page, int x, int y, int notches, int delta)
    {
        for (var i = 0; i < notches; i++)
        {
            await page.CommandAsync(
                "Input.dispatchMouseEvent",
                new
                {
                    type = "mouseWheel",
                    x,
                    y,
                    deltaX = 0,
                    deltaY = delta,
                }
            );
            await Task.Delay(30, Token);
        }
    }

    private static async Task PictureAsync(BrowserPage page, string file)
    {
        var picture = await page.CommandAsync("Page.captureScreenshot", new { format = "png" });
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllBytesAsync(file, picture.GetProperty("data").GetBytesFromBase64(), Token);
    }

    /// <summary>80 applications, each with an Ingress, a Service, a Deployment, a ConfigMap and a volume claim.</summary>
    private static void WriteLargeChart(SyncFixture fixture)
    {
        fixture.Write("deploy/Chart.yaml", "name: large\nversion: 1.0.0\n");
        fixture.Write("deploy/values.yaml", "count: 80\n");
        fixture.Write(
            "deploy/templates/all.yaml",
            """
            {{- range $i := until (int .Values.count) }}
            {{- $name := printf "part-%03d" $i }}
            ---
            apiVersion: networking.k8s.io/v1
            kind: Ingress
            metadata: {name: {{ $name }}}
            spec: {rules: [{host: {{ $name }}.example.com, http: {paths: [{path: /, pathType: Prefix, backend: {service: {name: {{ $name }}, port: {number: 80}}}}]}}]}
            ---
            apiVersion: v1
            kind: Service
            metadata: {name: {{ $name }}}
            spec: {selector: {app: {{ $name }}}, ports: [{port: 80}]}
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata: {name: {{ $name }}}
            spec:
              replicas: 2
              template:
                metadata: {labels: {app: {{ $name }}}}
                spec:
                  containers: [{name: web, image: "registry.example.com/part:1.{{ $i }}", envFrom: [{configMapRef: {name: {{ $name }}}}]}]
                  volumes: [{name: data, persistentVolumeClaim: {claimName: {{ $name }}}}]
            ---
            apiVersion: v1
            kind: ConfigMap
            metadata: {name: {{ $name }}}
            data: {level: info}
            ---
            apiVersion: v1
            kind: PersistentVolumeClaim
            metadata: {name: {{ $name }}}
            spec: {accessModes: [ReadWriteOnce], resources: {requests: {storage: 1Gi}}}
            {{- end }}
            """
        );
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
            var fromHome = route is "#/"
                ? Timing.None
                : await TimedAsync(() => FromHomeAsync(executable, address, route));
            rows.Add(
                $"| `{route}` | {Ms(first.Runtime)} | {Ms(first.Loaded)} | {Stalls(first.Later)} | {first.Visuals} "
                    + (
                        route is "#/"
                            ? "| – | – | – | – | – | – |"
                            : $"| {Ms(fromHome.Loaded)} | {Ms(fromHome.Longest)} | {Stalls(fromHome.Later)} | {fromHome.Visuals} | {Ms(fromHome.Back)} | {Ms(fromHome.BackLongest)} |"
                    )
            );
        }
        var report = new StringBuilder()
            .AppendLine(
                CultureInfo.InvariantCulture,
                $"Per-page timing of {address} on {Environment.MachineName}, {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm} UTC."
            )
            .AppendLine()
            .AppendLine(
                "| Page | Opened first: navigation → runtime | runtime → loaded | stalls after | visuals | From Home: address → loaded | longest stall | stalls after | visuals | Back again: address → loaded | longest stall |"
            )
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
            : projects
                .GetProperty("projects")
                .EnumerateArray()
                .First(x => x.GetProperty("live").GetProperty("state").GetString() == "ok")
                .GetProperty("id")
                .GetString();
        var workspace = Environment.GetEnvironmentVariable("HARNESS_UI_PAGE_TIMING_WORKSPACE") is { Length: > 0 } w
            ? w
            : workspaces
                .GetProperty("workspaces")
                .EnumerateArray()
                .Select(x => x.GetProperty("name").GetString())
                .FirstOrDefault();
        var routes = new List<string> { "#/" };
        routes.AddRange(
            new[] { "overview", "architecture", "knowledge", "work", "board", "agents", "health" }.Select(v =>
                $"#/p/{project}/{v}"
            )
        );
        if (workspace is not null)
        {
            routes.AddRange(
                new[] { "overview", "architecture", "knowledge", "issues", "members" }.Select(v =>
                    $"#/w/{Uri.EscapeDataString(workspace)}/{v}"
                )
            );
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
        var longest = await NumberAsync(
            page,
            $"Math.max(0, ...__stalls.filter(s => s.end > {Num(start)} && s.end - s.ms < {Num(loaded)}).map(s => s.ms))"
        );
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
        var longest = await NumberAsync(
            page,
            $"Math.max(0, ...__stalls.filter(s => s.end > {Num(start)} && s.end - s.ms < {Num(loaded)}).map(s => s.ms))"
        );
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
        var longest = await NumberAsync(
            page,
            $"Math.max(0, ...__stalls.filter(s => s.end > {Num(loaded)}).map(s => s.ms))"
        );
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
        stalls.Count is 0
            ? "none"
            : $"{stalls.Count}, longest {Math.Round(stalls.Longest, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} ms";

    private static string Bundle()
    {
        var folder = Environment.GetEnvironmentVariable("HARNESS_UI_TEST_BUNDLE") is { Length: > 0 } set
            ? set
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/ui/wwwroot"));
        return File.Exists(Path.Combine(folder, "index.html"))
            ? folder
            : throw Xunit.Sdk.SkipException.ForSkip(
                $"No Avalonia UI bundle at {folder}: publish src/Harness.Ui.Browser first."
            );
    }

    private sealed record Timing(
        double Runtime,
        double Loaded,
        double Longest,
        (int Count, double Longest) Later,
        int Visuals
    )
    {
        /// <summary>Back to the page after Home: the address change to its settled mark (a kept page).</summary>
        public double Back { get; init; }

        public double BackLongest { get; init; }

        public static Timing None { get; } = new(0, 0, 0, (0, 0), 0);

        /// <summary>Never settled within the wait (Loaded is -1).</summary>
        public static Timing TimedOut { get; } = new(0, -1, 0, (0, 0), 0);
    }
}
