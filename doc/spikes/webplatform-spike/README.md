# WebPlatform spike: can a managed web platform replace the Edge browser tests?

TASK-0255. Can [Meziantou.Framework.WebPlatform](https://www.nuget.org/packages/Meziantou.Framework.WebPlatform) replace
the tests that drive a headless Edge or Chrome over CDP? Those tests are `SharedBrowser`, `UiBrowserSmokeTests` and
`UiPageTimingTests` in `test/Harness.Integration/Web`. Could the replacement also run on other platforms, and how do test
time and memory compare? The method, machines and package versions are in [measurements.md](measurements.md), and the raw
output of every run is in [results/](results/).

## Recommendation

**Keep Edge/Chrome. Do not migrate.**

WebPlatform runs harness ui's Avalonia WebAssembly bundle well enough to pass the whole smoke test on Windows and on
Linux, with no browser installed. That is a remarkable result for an engine written entirely in .NET. But compared with
Edge:

- the smoke test is **13× (Windows) to 17× (Linux) slower**;
- the test process needs **3–10× more memory at peak, up to 14.5 GB**, and all of it is in the test host's own process;
- the timing test measures WebPlatform's engines, not the UI.

The cross-platform goal is already met without it:

- Edge 159 for Linux, unpacked per user from its `.deb`, ran the original tests unchanged in WSL;
- CI's `ui` job already runs the browser smoke test on ubuntu-24.04 with the runner's preinstalled Chrome
  (`HARNESS_UI_BROWSER: /usr/bin/google-chrome` in `tests.yml`).

No migration task follows from this spike.

## Results

Every run passed: 3 smoke runs and 1 timing run per browser per platform. The figures below are from
[results/runs.jsonl](results/runs.jsonl), the `*.reloads.json` files, the `*.steps.md` files and the `*-timing.md`
files.

### Smoke test

The smoke test is a fresh test process each run. Wall time and peak memory cover the whole process tree: the test host,
harness ui, and Edge's processes.

| | Edge, Windows | WebPlatform, Windows | Edge, Linux (WSL) | WebPlatform, Linux (WSL) |
| --- | ---: | ---: | ---: | ---: |
| Result (3 runs) | 3 passed | 3 passed | 3 passed | 3 passed |
| Wall time, runs 1 / 2 / 3 | 40.7 / 47.3 / 36.6 s | 548.4 / 528.1 / 501.8 s | 28.0 / 26.2 / 28.6 s | 436.0 / 453.4 / 525.8 s |
| Wall time, mean | **41.5 s** | **526.1 s** | **27.6 s** | **471.7 s** |
| Peak tree memory, runs 1 / 2 / 3 | 1,581 / 1,407 / 1,366 MB | 7,888 / 11,119 / 7,192 MB | 2,889 / 2,984 / 2,754 MB | 9,460 / 8,098 / 9,316 MB |
| Processes at peak | 17–23 | 3 | 22 | 2 |
| Cold Board draw (first page, `harnessTimings.board`) | ~2.5 s ¹ | 77.5 / 63.0 / 63.7 s | ~2.5 s ¹ | 51.5 / 41.9 / 44.0 s |
| Warm Board draw (reloads in the same page), median | 2.73 s (15 reloads, 1.90–3.39) | 47.8 s (9 reloads, 35.2–75.9) | 2.32 s (15 reloads, 1.80–5.09) | 38.2 s (9 reloads, 31.3–44.4) |

Notes on the table:

- **Peak memory** is the summed working set on Windows and the summed RSS on Linux. On Windows the WebPlatform runs'
  private bytes are almost the whole working set, at 7.0–11.0 GB.
- **Reloads differ.** The Edge runs reload 5 times (the test's own loop) and the WebPlatform runs reload 3 times. Two
  more reloads would add about 160–190 s to each WebPlatform run (80–95 s each).
- **¹ Edge's cold Board draw** comes from the timing test's Board row ("opened first", navigation → runtime + runtime →
  loaded: 0.63 + 1.91 s on Windows, 0.77 + 1.72 s on Linux). The smoke test does not report it.
- **Warm barely beats cold for WebPlatform.** The shared WebAssembly runtime keeps its compiled modules, but each reload
  still costs 30–75 s.

Time per step of a WebPlatform smoke run, Windows run 1 ([results/webplatform-win-smoke-1.steps.md](results/webplatform-win-smoke-1.steps.md)):

- the .NET runtime is ready after 12 s;
- the Board is drawn 67 s later;
- the find-shortcut and accessibility step takes 49 s, most of it waiting for the busy event loop to run the commands;
- the live update (`/api/events` → `liveReloads`) takes 53 s;
- Back/Forward takes 22 s;
- each reload takes 80–95 s;
- the startup-failure page takes 20 s.

Without the reloads the run takes about 4 minutes; Edge does the same steps in about 18 s.

### Timing test

The timing test was run once per browser per platform, on the routes `overview,board`. The fixture has no workspace, so
the filter kept only the project's Overview and Board.

| | Edge, Windows | WebPlatform, Windows | Edge, Linux (WSL) | WebPlatform, Linux (WSL) |
| --- | ---: | ---: | ---: | ---: |
| Wall time | 46.4 s | 718.8 s | 41.1 s | 717.2 s |
| Peak tree memory | 1,393 MB | 14,513 MB | 2,604 MB | 11,405 MB |
| Board opened first: runtime → loaded | 1,907 ms | 26,108 ms | 1,724 ms | 26,686 ms |
| Board from Home: address → loaded | 458 ms | 7,049 ms | 456 ms | 11,642 ms |
| Stalls > 100 ms in the 2.5 s after the page settled | none | 4–5, longest ~20 s | none | 4–5, longest ~20 s |

The WebPlatform rows break the timing test's budgets:

- pages take 3 s or more to open first, and 2 s or more from Home;
- the test also asks for no stall over 200 ms after a page settles, and every WebPlatform page had about 20 s stalls.

In other words, the WebPlatform rows measure how fast the managed JavaScript and WebAssembly engines are, not how fast
the UI is in a browser. Measuring the UI is the whole point of `UiPageTimingTests`.

### The live probe

Before the port, a console probe opened the user's running harness ui (27 projects, Home page) with WebPlatform. The
output is in [results/probe-live-harness-ui-home.log](results/probe-live-harness-ui-home.log):

- the runtime was ready after 8.2 s;
- Home settled with 725 visuals after 57.6 s;
- the peak working set was 8.0 GB;
- there was no console error and no CSP violation.

## Parity with `SharedBrowser`

| Concern | Edge over CDP (`SharedBrowser`) | WebPlatform (`WebPlatformPage`) |
| --- | --- | --- |
| **Isolation between pages** | A CDP browser context per page (`Target.createBrowserContext`): its own storage, cookies and cache, and its own renderer process. | A `BrowsingContext` per page, with its own script engine, cookie jar and storage. Only the WebAssembly runtime's compiled modules are shared. The isolation of state is as good as Edge's. There is **no process isolation**: a page's memory, hangs and crashes are the test host's. |
| **Console capture** | Not done today. `BrowserPage` ignores CDP events, so the smoke test injects a watcher that collects `console.error`, `error`, `unhandledrejection` and `securitypolicyviolation`. | Native: the `ConsoleMessage`, `UnhandledScriptError` and `ContentSecurityPolicyViolation` callbacks of `BrowsingContextOptions`. The same watcher also works unchanged. This is the one area where WebPlatform is better. |
| **Evaluating in the page** | `Runtime.evaluate` at any time, including while the page is busy: the renderer answers between tasks. | Only on the event loop's own flow. `RunUntilIdleAsync` does not return while Avalonia keeps the loop busy, and it ignores cancellation (one run took 125 s). The spike needs an injected `setInterval` and a host function (`__harnessPoll`) to run commands. A command waits as long as the longest task the page is running: one step waited 62 s. |
| **Scripts before the page's own** | `Page.addScriptToEvaluateOnNewDocument`. | None. The loader rewrites each document to load `/__harness/init.js` first. A document's body arrives streamed (`DocumentResource.Content` is empty), so the loader fetches the HTML itself. |
| **Process cleanup** | A kill-on-close job (a process group elsewhere), `Browser.close`, about 200 MB of profile per browser deleted best-effort, and a sweep of profiles left by earlier runs. | Nothing outside the process: no browser, no profile, no port file. However, disposing a page cannot stop a task that is running, so the pump runs on until that task ends. `WebPlatformPage.DisposeAsync` waits up to 30 s and then abandons it. |
| **Emulation, network, screenshots** | `Emulation.*`, `Network.setBlockedURLs`, `Page.captureScreenshot`. | `BrowsingContext.Viewport` (size and `prefers-color-scheme`), loader-level blocking, and `TakeScreenshotAsPng` through the managed rasterizer. All three worked: the light and dark screenshots differ, so Avalonia's canvas is really drawn. |
| **Accessibility** | Chromium's AX tree: the canvas shows as `Canvas`, and `UiBrowserSmokeTests` asserts it. | Computed ARIA roles only (`none, generic, textbox`). There is no `Canvas` role, so that assertion cannot be ported. The "no `button`" assertion holds. |
| **Rendering path** | Headless with `--disable-gpu`: Avalonia's WebGL modes fail ("Failed to create render target for mode", filtered by the test) and it falls back to software drawing. | `getContext('webgl2')` succeeds, so Avalonia logs no fallback errors and draws through WebPlatform's own WebGL. The path differs from Edge's, and from a user's GPU browser. |
| **Fidelity** | The engine the users run. | A different engine: its layout, JavaScript, WebAssembly and timing differ from Chromium's. A pass there does not prove a pass in a browser, nor the reverse. |
| **CI requirements** | A Chrome or Edge executable: preinstalled on GitHub's ubuntu-24.04 and Windows runners, and on developer machines. Linux without root also works: unpack the `.deb` and its shared libraries are there. | Only NuGet packages. But it needs about 8–15 GB of memory in the test host and about 8–12 minutes per smoke run. A standard GitHub-hosted runner (7–16 GB, depending on the plan) would be tight or too small even for one page at a time, and the suite's other tests run beside it. |

## Setup on each platform

- **Windows:** Edge is installed with Windows. WebPlatform needs only the four NuGet packages.
- **Linux (WSL, Ubuntu 26.10):**
  - Edge: download `microsoft-edge-stable_159.0.4402.55-1_amd64.deb` and unpack it with `dpkg-deb -x` (no root). Every
    library it links was already installed. The DBus portal errors it prints in WSL are harmless.
  - WebPlatform: nothing beyond the packages.
  - Both: a .NET SDK that matches `global.json` (11.0.101), installed per user with `dotnet-install.sh`. Build on the
    Linux file system: WSL's `/tmp` is a tmpfs and is lost when the VM stops.

## What would change the answer

- **WebPlatform becoming an order of magnitude faster and leaner on this workload.** The bottlenecks are the
  interpreted JavaScript engine, the WebAssembly engine running the .NET runtime and Avalonia, and the managed raster.
  The packages are young: version 1.0.x, and 1.0.27 was published on 2026-12-13. Rerunning `WebPlatformSmokeTests` on a later version
  is cheap: the code is on branch `spike/task-0255-webplatform`.
- **A need to test HTML without WebAssembly.** WebPlatform could do that in-process on any platform. Examples are the
  splash and its startup-failure message, or another HTML page. harness ui has no such page today beyond the splash,
  which the smoke test already covers in Edge.
