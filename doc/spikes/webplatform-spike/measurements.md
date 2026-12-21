# WebPlatform spike: how it was measured

TASK-0255. The spike's code is on branch `spike/task-0255-webplatform`:

- `test/Harness.Integration/Web/WebPlatformPage.cs`: a page on Meziantou.Framework.WebPlatform. It plays the role that
  `SharedBrowser` + `BrowserPage` play for Edge.
- `test/Harness.Integration/Web/WebPlatformSmokeTests.cs`: `UiBrowserSmokeTests`, step for step.
- `test/Harness.Integration/Web/WebPlatformPageTimingTests.cs`: `UiPageTimingTests`, with the same measurements and
  routes.
- `benchmarks/webplatform-spike/measure.ps1`, `measure.sh`: the wrappers that run one test class and measure it.
- `benchmarks/webplatform-spike/series.ps1`, `series.sh`: the series that was run.

## Packages

| Package | Version | Role |
| --- | --- | --- |
| Meziantou.Framework.WebPlatform | 1.0.27 | DOM, CSS, layout, browsing contexts, fetch, event loop |
| Meziantou.Framework.WebPlatform.JavaScript | 1.0.23 | the JavaScript engine (Meziantou.Framework.JavaScriptEngine, an interpreter written in .NET) |
| Meziantou.Framework.WebPlatform.Wasm | 1.0.11 | the WebAssembly engine (Meziantou.Framework.WasmEngine; it interprets modules and compiles hot functions to IL) |
| Meziantou.Framework.WebPlatform.Imaging | 1.0.26 | the managed rasterizer, used for screenshots and canvases (the smoke test's theme check) |

All four are MIT-licensed and target net10.0 and net11.0, with no native dependency and no browser download.

## How a WebPlatform page is driven

- **One browsing context per page.** Each page gets its own `JavaScriptScriptEngine`, cookie jar and storage. The
  `WasmWebAssemblyRuntime`, which caches compiled modules, is shared by all pages of a run, just as a browser process is
  shared.
- **Injected scripts.** These take the place of CDP's `Page.addScriptToEvaluateOnNewDocument`. The loader inserts
  `<script src="/__harness/init.js">` at the start of every document's `<head>` and serves that file itself. Because the
  file comes from the same origin, harness ui's content security policy (`script-src 'self' 'wasm-unsafe-eval'`) still
  allows it and still applies to everything else.
- **Commands run on the event loop's flow.** The pump loops on `RunUntilIdleAsync` and `WaitForNextTimerAsync`.
  `RunUntilIdleAsync` does not return, even when cancelled, while the Avalonia UI keeps the loop busy, sometimes for
  minutes. So a test's command (evaluate, viewport, reload, screenshot) is queued and run in one of two ways:
  - between two runs of the loop, or
  - by `__harnessPoll`, a host function that the injected script calls every 50 ms.

  A command therefore waits at most as long as the longest task the page is running.
- **Network control.** The loader answers blocked URL suffixes with a network error, which takes the place of CDP's
  `Network.setBlockedURLs`.
- **Emulation.** Setting `BrowsingContext.Viewport` changes the size and `prefers-color-scheme`. It takes the place of
  `Emulation.setDeviceMetricsOverride` and `setEmulatedMedia`.
- **Screenshots and accessibility.** `TakeScreenshotAsPng` (Imaging) takes the place of `Page.captureScreenshot`. The
  computed ARIA roles take the place of `Accessibility.getFullAXTree`.

## What was measured

- **Wall time and peak memory of a whole test run.** The wrappers start the test executable with `--filter-class` and
  sample its whole process tree every 500 ms: the test host, the harness ui it starts, and Edge's processes. They report:
  - the wall time;
  - the peak of the summed working sets (Windows: `Win32_Process.WorkingSetSize`; Linux: RSS from `ps`);
  - on Windows, also the summed private bytes.

  Summing counts pages that Edge's processes share once per process, so Edge's figure is an upper bound. Both browsers
  are measured the same way.
- **Cold and warm.** Each smoke run is a fresh test process.
  - Cold: the first Board draw (`harnessTimings.board`) after the page opens. Edge has just started and the WebAssembly
    has not been compiled yet.
  - Warm: the Board draw after each reload in the same page. Edge does 5 reloads, which is its test's own loop; WebPlatform
    does 3, set by `HARNESS_UI_TIMING_RELOADS`.

  `HARNESS_UI_TIMING_FILE` collects the warm figures. 3 runs per browser per platform.
- **Per-page timing.** `UiPageTimingTests` and its port were run once per browser per platform. Both used
  `HARNESS_UI_PAGE_TIMING_ROUTES=overview,board`: the project's Overview and Board and the workspace's Overview. All 16
  routes would take about 45 minutes per WebPlatform run.
- **Same inputs.** Both browsers loaded the same published bundle (`artifacts/ui/wwwroot`, built 2026-12-07) and the
  same seeded fixture (`UiFixtureShapeTests.Seed`).

## Machines

- **Windows:** Windows 11 Pro 10.0.26300, 24 logical processors, 88 GB of memory. .NET SDK 11.0.101, Release build.
  Edge 159.0.4402.55 (`C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe`), headless with the flags `SharedBrowser`
  uses.
- **Linux:** WSL2 Ubuntu 26.10 (kernel 6.18.58.1-microsoft-standard-WSL2) on the same machine. The VM has 42 GB of
  memory and 24 processors.
  - .NET SDK 11.0.101, installed per user with `dotnet-install.sh` (the distribution's 11.0.100 is older than
    `global.json` allows).
  - Edge 159.0.4402.55 for Linux, unpacked per user from `microsoft-edge-stable_159.0.4402.55-1_amd64.deb` with
    `dpkg-deb -x`. No root was needed: every shared library it needs was already installed.
  - The repository was copied to the Linux file system (`~/harness-webplatform-spike`) and built there; building
    over `/mnt/c` is much slower.

The Windows and WSL series ran at the same time on the same machine. Edge and WebPlatform runs alternate within each
series, so on each platform the two browsers ran under the same conditions.

The wrappers write each run's console output to `<label>.log`. Those files are committed as `<label>.txt`, because the
repository ignores `*.log`.
