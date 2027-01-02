# Building, testing and measuring

Use the SDK pinned in `global.json`. Dependencies use Central Package Management
and committed lockfiles. Product code belongs in `src`, tests in `test`, benchmark
scripts in `benchmarks`, and documentation in `doc`.

One command verifies everything, the same on Windows, in WSL (`python3`) and on macOS:

```powershell
python scripts/verify.py
```

It restores, checks the formatting, builds once with the analyzers, runs every test
project and prints the slowest tests and every failure. The exit code is 0 only when
all of it passed. Logs, trx files and binlogs are in `artifacts`. In WSL keep the
checkout under the home folder: `/mnt/c` is slow and `/tmp` changes what the tests see.

Unit and integration tests run in one process each. The UI tests run in a process per
class, several at a time, because Avalonia has one UI thread in a process. The script
reads the classes from the built tests and fails when a test it found has no result, so
a new class needs no entry anywhere and none is lost.

To run a part:

```powershell
python scripts/verify.py --project unit                       # or integration, ui; repeatable
python scripts/verify.py --filter-class '*.WorkViewTests'     # with its namespace; * matches anything; repeatable
python scripts/verify.py --no-restore --no-checks             # tests only: no formatting check, no analyzers
python scripts/verify.py --no-restore --no-checks --no-build  # test what is built
python scripts/verify.py --no-tests                           # formatting, analyzers and code style only
```

A build without the analyzers is much faster, and a later build with them compiles
again and reports what they find (`Directory.Build.targets`). `--threads` and
`--ui-processes` set how much runs at once; the defaults follow the machine's cores.
`dotnet test` on one project works too, but runs all UI tests one after the other.

The .NET 11 Microsoft Testing Platform runner forwards unrecognized options to
the test applications. Do not pass the MSBuild `-m` flag to `dotnet test`: it
causes exit code 5 during the test-host handshake, reported as zero tests run.
Use `--max-parallel-test-modules` when test-module concurrency needs a limit;
see the [Microsoft Testing Platform command reference](https://learn.microsoft.com/en-us/dotnet/core/tools/dotnet-test-mtp).

Each MSBuild invocation should retain its own uniquely named binlog. Format C#
with the pinned local CSharpier tool through `scripts/format_csharp.py`. Respect
`.editorconfig`, `configuration/CodingStyle.editorconfig` and
`configuration/NamingConvention.editorconfig`, including the soft 120-character
line target, mandatory control-flow braces, pattern matching and `is null` /
`is not null`. Assertions use AwesomeAssertions; JSON test data use raw literals.

## Test boundaries

- `Harness.Unit` covers domain rules, retrieval budgets, configuration, schemas,
  client-file editing, redaction and local analysis with synthetic fixtures.
- `Harness.Integration` covers SQLite migrations, recovery, process contention,
  project/workspace lifecycle, sync, MCP, providers, UI and developer tools.
  Historical schemas are created from selected embedded migrations at runtime.
- `Harness.ProviderWorker` and `Storage/Worker` are deterministic .NET process
  fixtures. They never ship as product dependencies.
- `Harness.Packaging/run_probe.py` exercises main and developer archives through
  their actual executables. Python runs on the test host; child PATH is empty,
  DOTNET_ROOT is nonexistent and HOME/config/cache are private. Unix fixtures use
  native temporary storage so WSL permission checks are meaningful.

Test classes run in parallel, those that start processes, brokers and servers
included: every fixture has its own temporary folder, configuration, home and pipes,
and servers take a free port. So a test must hold on a busy machine. To show that
something does not wait, hold back what it could wait for (`<tool>.gate`, or
`<tool>.after` to answer only so many calls, of `Harness.ProviderWorker`; a
`TaskCompletionSource`; an injected `TimeProvider`)
instead of measuring how long it took. Classes that really share something get an
xunit collection whose definition says what they share; there is none today.

Tests are independent of another repository or a separate language toolchain.
Optional installed tools remain explicit: set `HARNESS_UI_BROWSER` for Chrome,
or `HARNESS_REAL_CODEBASE_MEMORY` for that server. Missing optional tools, Unix-only link/mode scenarios on Windows, and an
occupied default UI port produce explained skips rather than false passes.

The browser tests (`UiBrowserTests`, with `HARNESS_UI_BROWSER` set to a 64-bit
Chrome or Edge) share one headless browser per run, the `SharedBrowser` assembly
fixture. Each page a test opens gets a CDP browser context of its own, disposed
when the test ends, so storage, cookies and cache never pass between tests; a
browser that died or stopped answering is replaced before the next test. A test
that passes `BrowseAsync` a profile gets a browser of its own on that profile.
The whole-UI check runs its theme/width passes on parallel pages.

`.github/workflows/tests.yml` runs all tests on Windows, Linux and macOS through
`scripts/verify.py`. Its `checks` job checks the formatting and builds with every
analyzer once, on Linux: all systems compile the same source, so the test jobs build
without analyzers. Code compiled only on one system would need its analyzers there.
The `ui` job publishes the WebAssembly bundle and tests it in a browser. The test
jobs set `HARNESS_REAL_ROSLYN=1`, so the `RealRoslyn*` tests start the pinned
Roslyn-Backed-MCP through `dnx`, which downloads it from nuget.org; without the
variable they are skipped.
The release workflow adds native publish, repeat hashes and archive probes for
all four supported RIDs. Local execution does not imply those CI jobs ran.

### Helm recordings

`test/Harness.Unit/Fixtures/Helm` holds small charts written for the tests. Each
folder is one case: `chart/`, optional value files `values-*.yaml`, and
`recorded.yaml`, what the real `helm template` prints for them. `HelmExpressions`
holds one-line templates for every function and construct: `cases.txt`, the chart
they are tried in, and `recorded.json`. Recordings are never edited by hand. To
change or add one, get helm for Linux at the version named in the script (v3.22.2,
from <https://get.helm.sh>, with its published SHA-256), then on Linux or in WSL:

```bash
python3 scripts/record_helm.py --helm path/to/helm          # write
python3 scripts/record_helm.py --helm path/to/helm --check  # compare only
```

The script runs `helm template release chart --namespace fixtures -f values-1.yaml …`
without a cluster, with an empty home folder and in UTC. The tests themselves need
no helm. A case helm renders and harness does not is listed in
`HelmExpressionTests`, and must fail as unsupported.

### The Avalonia UI (BP-010)

`Harness.Ui.Tests` runs with the solution. These are the headless view tests: the
shared views against `FixtureApi`, the UI checks, the contracts' strictness, and
the router (see `test/Harness.Ui.Tests/README.md`). They need no workload.

The browser bundle is different: `src/Harness.Ui.Browser` needs the `wasm-tools`
workload, because SkiaSharp's WebAssembly libraries are linked into
`dotnet.native.wasm`. It is therefore not built by the solution build
(`<Build Project="false" />` in `Harness.slnx`). Build it on its own, into a new
folder, since a publish into a used folder keeps the old fingerprinted files
beside the new ones:

```powershell
dotnet workload install wasm-tools
dotnet publish src/Harness.Ui.Browser -c Release -o artifacts/ui
python scripts/ui_bundle.py artifacts/ui/wwwroot
```

The tests that use the bundle read it from `HARNESS_UI_TEST_BUNDLE`, else from
`artifacts/ui/wwwroot`, and skip, saying how to build it, when it is missing:

- `UiBrowserSmokeTests`, the browser smoke test. It also needs `HARNESS_UI_BROWSER`.
- `UiBundleBudgetTests`. The Brotli total must stay within 14.0 MB. Raise the budget here and in `scripts/ui_bundle.py` together,
  on purpose.

The smoke test stages the bundle beside a copy of the executable and serves it at `/`;
`HARNESS_UI_TEST_BUNDLE` is a test-only override for the source bundle.
Set `HARNESS_UI_NATIVE_EXECUTABLE` to run the browser smoke against an extracted
release executable with its embedded bundle instead. The release workflow does
this on Linux x64 after building the package.

#### Per-page timing

`UiPageTimingTests` times every page in a real browser. It is opt-in and never
runs in CI. Set `HARNESS_UI_PAGE_TIMING` to the Markdown file it writes, and
`HARNESS_UI_BROWSER`. Each page is opened twice, each time in a fresh browser
context:

- **Opened first.** The page is the one the browser opens. The table gives
  navigation to `runtimeReady`, then `runtimeReady` to the page's settled mark.
- **From Home.** The address changes from a settled Home. The table gives the
  change to the settled mark, and the longest main-thread stall meanwhile.

Both also report main-thread stalls over 100 ms in the 2.5 s after the page
settled, and the visuals the UI held then. The settled mark is the shell's
(`UiHostContext.PageSettled`: the page's sections finished their first load), in
`harnessTimings.pages`.

With `HARNESS_UI_PAGE_TIMING_URL` it measures that running `harness ui`, with its
own data and its own bundle. Without it, it measures a seeded fixture served with
the published bundle. To measure your own data with a new bundle, put the
bundle's `wwwroot` beside a built `harness` as `ui/` and start `harness ui` from
there. More variables:

- `HARNESS_UI_PAGE_TIMING_PROJECT` and `HARNESS_UI_PAGE_TIMING_WORKSPACE` choose the project and workspace (else the first);
- `HARNESS_UI_PAGE_TIMING_ROUTES` keeps only the routes containing one of its comma-separated words.

```powershell
$env:HARNESS_UI_BROWSER = 'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe'
$env:HARNESS_UI_PAGE_TIMING = 'artifacts/ui-timing.md'
$env:HARNESS_UI_PAGE_TIMING_URL = 'http://127.0.0.1:17477/'
dotnet test --project test/Harness.Integration -- --filter-class Harness.Integration.Web.UiPageTimingTests
```

`AChartOfHundredsOfResourcesOpensAndScrolls` in the same class needs the same two
variables and always uses a fixture of its own, a chart of 400 resources. It opens
Architecture › Helm Chart, scrolls the graph with the wheel, selects a resource and
goes to the last one, and writes `<name>-deployment.md` with the longest gap between
two frames, and pictures of the page, beside the pages' file.

The desktop app times its own start: `harness-ui-app <address> --timing` prints each step's milliseconds and closes
once the first page has loaded.

[ui-performance.md](architecture/ui-performance.md) keeps the measurements and what they found.

The `ui` job of `tests.yml` does all of this on Linux with Chrome, in order:

1. installs the workload;
2. runs the locked restore with it installed;
3. publishes the bundle;
4. reports its size in the step summary;
5. runs `Harness.Ui.Tests`, the bundle tests, the contract tests and the
   asset-serving tests;
6. uploads the bundle.

## Avalonia designer previews

Open a view under `src/Harness.Ui/Views` in an Avalonia-compatible IDE and open
its XAML preview, using the **Debug** configuration. The designer uses the
`d:DataContext` declared by the view and the application styles in
`Harness.Ui/App.axaml`. `StyleGallery` is self-contained and needs no data context.
See Avalonia's [previewer and design-time settings guide](https://docs.avaloniaui.net/docs/app-development/xaml-preview-and-design-settings)
for IDE setup and troubleshooting.

Preview data lives in `Harness.Ui/Preview`. Project, workspace, task and
knowledge examples are fictitious. The preview HTTP handler serves embedded test
fixtures and refuses writes; it never contacts a harness server. Each preview
gets its own in-memory preferences and services. The fixtures are embedded only
in Debug builds, so use Debug when opening previews. Production data contexts
are supplied by the host as usual.

Some reusable controls, such as `SectionView`, `DialogLayer`, and `TaskCard`,
normally receive body templates or commands from a parent view. Their standalone
previews show the available sample state; preview the parent page to inspect the
complete composition. Use `PreviewTests` for a headless check of sample data,
rendering and runtime data-context isolation.

## Performance

```shell
python benchmarks/performance.py --candidate /absolute/path/harness --output artifacts/performance.json --samples 10 --warm-samples 50
```

The benchmark records raw samples, median, p95 and median absolute deviation for
new-process version startup, MCP initialization, and repeated light `get_context`
calls in one session after five warmups. It creates private state without
providers; measure real provider workloads separately. Compare reports from the
same host and workload rather than treating one smoke sample as a baseline.
