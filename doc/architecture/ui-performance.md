# harness ui performance in the browser

The Avalonia UI runs in the browser on the .NET WebAssembly **interpreter**. There is
no AOT compilation, so building and laying out controls is expensive. On the
development machine, a first measure costs about 1–2.5 ms per visual, and a
control built from a large template (a memory card with its Markdown viewer) costs
about 0.3 s. What a page builds therefore decides how long it takes to open, much
more than what the server answers. Measure with `UiPageTimingTests` (see
[testing](../testing.md#per-page-timing)).

## Targets

Agreed in TASK-0226, on the development machine with a warm server:

1. Every page opens in at most 3 s when opened first, and at most 2 s from Home.
2. No page holds more than about 1,000 visuals.
3. No main-thread stall over 200 ms after a page has settled.

Two pages miss the time targets, both waiting on the server: Architecture from Home
and Workspace Overview opened first (see below).

## Rules

- **Keep the controls a list already has.** A live update or a late detail must not
  replace a record whose controls could stay. `Lists.Sync` replaces an item that is
  not equal, and rebuilds everything inside it.
  - A detail that arrives later goes through a shared observable that the records
    hold by reference. Home's `ProjectLanguage` does this (TASK-0225).
  - Before that, every project's language rebuilt its whole workspace card. That
    cost a 330–930 ms stall per batch of answers, five in a row.
- **Long lists are virtualized.** Use a `VirtualizingStackPanel` as the
  `ItemsPanel`. It follows the effective viewport, so it builds only the visible
  items even inside the page's own `ScrollViewer`.
  - Knowledge's memory groups do this. Project Knowledge went from 12,706 visuals and
    31.6 s to 873 visuals and 2.5 s (TASK-0226).
  - Pin it with a headless test: fewer items built than listed, and the last item
    built after scrolling to the end.
  - **Keep it reachable by keyboard.** The rows out of view do not exist, and the
    panel's children are not in list order once recycled, so Tab alone stops after
    the rows that happen to be built. `MemoryGroupView` handles Tab itself: from a
    card's last control, it brings the next card into view and focuses its first
    control; Shift+Tab does the reverse. A test tabs through every action of a
    40-card list (`KnowledgeViewTests.TabReachesEveryMemoryOfAVirtualizedList`).
    Controls are recycled, so follow focus by the row's data, not by control
    identity.
- **Not inside a horizontal scroller (yet).** A `VirtualizingStackPanel` in a
  Board column built only one card and did not follow its column's scrolling
  (Avalonia 12.2.1 in headless and in the browser). The Board columns sit in
  `BoardScroller`, so they stay non-virtualized. Check any new virtualized list with
  a scroll test before trusting it.
- **Hidden is not free.** A control with `IsVisible="False"` is still created,
  styled and bound, and its plain panels and text are in the visual tree. Only its
  templated parts wait: a hidden `ContentPresenter` or `ItemsControl` is not
  templated until it is first measured. So the body written inside a folded
  `Expander` is not drawn, but its controls exist with the page; and once opened
  and folded again, everything it built stays. A part shown only on request is
  built with `OnDemand` instead (below).

### Hidden parts built on demand (TASK-0013)

`Controls/OnDemand.cs` builds a part from `c:OnDemand.Template` for
`c:OnDemand.Content` only while it is shown: an `Expander` while open, another
`ContentControl` while `c:OnDemand.Shown` is true. Hiding it drops the controls.
Do not use `ContentTemplate` for this: a `ContentPresenter` applies its template
to empty content too.

Built this way:

- a memory card's history (`MemoryCardView`);
- the task dialog's form to start an agent, and a session's transcript well;
- every fold of the findings (a kind's group, its further findings, a finding's
  evidence, the gone ones), used by Project Architecture and the workspace pages;
- Health's passing areas and Paths and identifiers;
- Agents' resolved findings, What it has indexed, and the hook files;
- Workspace Architecture's idle contracts and a call's evidence, and Workspace
  Issues' all shared code.

Headless counts on the test fixtures (`window.GetVisualDescendants().Count()`,
1280 x 800), before and after. "Opened and folded" opens every fold on the page
(or shows a memory's history, the agent form and each transcript) and closes it
again. Logical counts include controls built but not in the visual tree.

| Page | Visuals before | Visuals after | Logical before | Logical after |
| --- | ---: | ---: | ---: | ---: |
| Project Knowledge | 771 | 746 | 552 | 527 |
| Project Knowledge, a history shown and hidden | 737 | 704 | 529 | 495 |
| Task dialog, two sessions | 839 | 831 | 643 | 621 |
| Task dialog, opened and folded | 957 | 858 | 644 | 621 |
| Project Architecture | 530 | 530 | 531 | 507 |
| Project Architecture, opened and folded | 676 | 530 | 655 | 507 |
| Project Health | 544 | 544 | 399 | 389 |
| Project Health, opened and folded | 701 | 544 | 513 | 389 |
| Project Agents | 446 | 446 | 446 | 444 |
| Project Agents, Tools | 620 | 620 | 497 | 485 |
| Project Agents, Tools, opened and folded | 657 | 620 | 510 | 485 |
| Workspace Architecture | 560 | 560 | 568 | 552 |
| Workspace Issues | 649 | 649 | 578 | 555 |
| Workspace Issues, opened and folded | 750 | 649 | 630 | 555 |

The fixtures are small: a memory card kept about 4 hidden visuals for its history, so a
page of real memories saves that per card in view, and each fold saves its whole
body's controls. A fold's body is no longer built with the page, and it no longer
stays after it is folded again. The task dialog's 27 more visuals after opening are
its scroll bar, needed once the content grew. The headless tests check that
each part is missing before it is requested and appears when it is
(`OnDemandTests`, `OnDemandChecks`).

## Measurements

The development machine (DAVID-NTB25), with Edge headless, unthrottled, and a warm
`harness ui` serving 21 projects in 2 workspaces. The project measured is
ai-harness-cs, the workspace RubiCor Projects. Times are milliseconds. "First" means
the page opened first, from `runtimeReady` to its settled mark. "From Home" means
the address change from a settled Home, to the settled mark.

| Page | Before: first | Before: from Home | Before: visuals | After: first | After: from Home | After: visuals |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Home | 3170 | – | 679 | 2618 | – | 679 |
| Project Overview | 2953 | 2121 | 627 | 2463 | 1791 | 627 |
| Project Architecture | 4640 | 3081 | 663 | 3003 | 2784 | 663 |
| **Project Knowledge** | **31638** | **> 25000** | **12706** | **2529** | **1927** | **873** |
| Project Work | 2347 | 1671 | 472 | 2077 | 1539 | 472 |
| Project Board | 3437 | 2636 | 978 | 2485 | 1891 | 978 |
| Project Agents | 2481 | 1708 | 469 | 2054 | 1422 | 469 |
| Project Health | 2344 | 1767 | 624 | 2029 | 1215 | 624 |
| Workspace Overview | 7131 | 1173 | 344 | 3852 | 917 | 344 |
| Workspace Architecture | 2352 | 1772 | 483 | 2006 | 1285 | 483 |
| Workspace Knowledge | 2177 | 1410 | 540 | 1770 | 968 | 444 |
| Workspace Issues | 2213 | 1501 | 480 | 1942 | 1172 | 480 |
| Workspace Members | 1984 | 834 | 381 | 1589 | 646 | 381 |
| Machine | 2229 | 1675 | 643 | 2033 | 1375 | 643 |
| Search | 1506 | 407 | 251 | 1596 | 369 | 251 |
| Docs | 1592 | 523 | 203 | 1322 | 351 | 203 |

Navigation to `runtimeReady` was 370–660 ms in both runs. Only the Knowledge pages
changed in code (virtualized memory groups). The other differences are run-to-run
variation, about 10–20 %; the second run had a warmer server. Some pages wait on
the server:

- Architecture's settled mark waits for `/complexity`, about 1.25 s on the server,
  and `/coupling`, about 0.33 s.
- Workspace Overview opened first waits for the workspace's system view, 0.6 s or
  more.

Both are server work (see BP-003), not layout.

### The project list answers at once (TASK-0294)

`GET /api/projects` is what every start of the UI waits for. It inspected the projects one after another, and each
inspection started `codebase-memory-mcp config get auto_index` (0.6–0.7 s) to read the same per-user setting. Now:

- **One read of the setting per command** (`UiAutoIndex`), shared by all projects and kept for 30 s. The list takes
  what is known and never waits for it; a read that changes a warning reaches the page as a `summary` change of the
  projects it concerns, and one that changes nothing tells nobody. Health and Providers still read the setting now,
  and what they read is what the list counts. `harness doctor` and `harness status` read it themselves, as before.
- **Projects are inspected side by side**, each shared by every request that needs it (`UiProjectCatalog`). A
  cancelled request leaves the work to the next one. A project's own pages reuse it too.
- **The list waits one second at most.** A project not read by then is answered as last seen, or as `checking`, and
  follows as a change. It is not waited for again until it answers.
- The list no longer looks along `PATH` for the agents harness is not set up in: that only worded a passing check,
  and was about a sixth of what remained.

Measured with curl on a machine with 23 projects (Windows, 24 cores), a Native AOT build of each version, its own
`harness ui`, seconds. "First" is a new process's first list; "later" is 2.6 s after the previous one, past the 2 s
a project's state is kept:

| Request | Before | After |
| --- | ---: | ---: |
| `/api/projects`, first | 13.3 | 0.24–0.38 |
| `/api/projects`, later | 12.9–13.0 | 0.19–0.24 |
| `/api/workspaces` | 12.8 | 0.19–0.21 |
| `/api/shared-servers` | 23.8 | 0.27–0.31 |
| A project's `/summary` | 1.13 | 0.03–0.05 |
| A project's `/health` | 1.33 | 0.57–0.59 |

The task's own earlier measurement of the released 0.20 was 16.0–16.4 s. A framework-dependent Release build is
slower on its first list (about 0.7 s) while the code is compiled.

What remains is about 45 ms a project one after another (1 s for all): parsing the configuration files again for
each project (the global `config.toml` and `scm.toml`, about 20 ms), the agents' configuration files, SQLite, and
`git check-ignore` (about 35 ms) for a project with shared knowledge, the one program the list still starts.

### Cheaper Board cards and task rows (TASK-0015)

The Board's columns cannot be virtualized yet, so every card is built. TASK-0015
built each Board card and each Work task row from fewer visuals, with the same
layout. A headless probe compared every icon, text, button and frame of each card
and row before and after: all stayed within a pixel of where they were.

- **Board card** (`TaskCard`): the card is now its own `Border.bcard`, not a
  `UserControl` around one, which drops the template's border and presenter. One
  `Grid` replaces the outer `StackPanel`, the `DockPanel` and the two horizontal
  `StackPanel`s. Each line below the first is spaced by its top margin, so a
  hidden line still takes no room. The project tag's dot sits in its name's
  `TextBlock` as an `InlineUIContainer`.
- **Work task row**: one `Grid` holds Edit, Delete and the row's button, instead of
  a `DockPanel` and a `StackPanel`. Edit and Delete stay first, so Tab still reaches
  them first. The claim tag is a second row of the heading `Grid`, not a
  `StackPanel` beside it. The status pill's icon sits in its words' `TextBlock`.

Counted headlessly with `GetVisualDescendants()` on the fixture project at
1280x800. A card or row is counted with its item presenter.

| | Before | After |
| --- | ---: | ---: |
| One Board card | 21 | 15 |
| One Work task row | 29 | 26 |
| Project Board page (4 cards) | 650 | 626 |
| Workspace Board page (4 cards) | 615 | 591 |
| Work Tasks page (2 rows) | 626 | 620 |

A card costs 6 visuals fewer (29 %), so a Board of 100 cards builds about 600
fewer. `BoardViewTests.ACardIsBuiltFromFewVisuals` and
`WorkViewTests.ATaskRowIsBuiltFromFewVisuals` pin the new counts. On a project's
Board, the project tag is still built hidden on every card (3 visuals). Creating
it only on a workspace's Board would save more (see "Hidden is not free").

### A graph of hundreds of resources (TASK-0306)

Architecture › Helm Chart draws a chart's resources with `LayerGraph` in its uniform mode
(`LayerGraph.Uniform.cs`): every node has the same size, so the graph's extent and every place are known at
once, and only the nodes in view are built, at most 8 new ones per pass, and recycled. The graph has a scroller
of its own beside the panel. Lines of a graph this large are drawn for the resource in focus only.

Measured with `UiPageTimingTests.AChartOfHundredsOfResourcesOpensAndScrolls`: a chart of 400 resources (80 × Ingress,
Service, Deployment, ConfigMap, PersistentVolumeClaim), AOT bundle, Edge headless, 1280 × 900, two runs on the
development machine, warm server:

| Step | Time | Longest gap between two frames |
| --- | ---: | ---: |
| Opened first, runtime to loaded (696 visuals) | 2290–2471 ms | no stall over 100 ms after it settled |
| From Home | 867–1388 ms | 436–772 ms while it is built, none over 100 ms after |
| Back again from Home | 17 ms | – |
| Wheel from end to end, 120 notches 30 ms apart | – | 19–40 ms |
| A resource selected | – | 41–45 ms |
| End, the last resource | – | 25–35 ms |

### Coloured code outside Markdown (TASK-0333)

Evidence, the YAML of a deployment and fix previews are drawn by `Controls/CodeView`, a `SelectableTextBlock` that keeps
one plain string and gives its layout a text source with the colours. There is no inline, so no control, for each piece;
pieces of one colour with only blanks between them are one run.

Longest gap between two frames, AOT bundle, Chrome headless, 1280 × 1500, five runs each (dragging: two) on the
development machine; "before" is the same text without colours (aadfa81):

| Step | Before | After |
| --- | ---: | ---: |
| The first resource selected: its panel and 200 lines of YAML | 79–116 ms | 117–165 ms |
| Another resource, 200 lines of YAML | 28–34 ms | 50–54 ms |
| 200 more lines | 25–172 ms | 44–54 ms |
| Evidence of 400 lines (the server answers at most 120 a place) | 105–135 ms | 138–172 ms |
| Selecting by dragging over YAML | 45–51 ms | 59–68 ms |

Scrolling is usually smooth in both, with now and then a single gap of 0.2 to 0.5 s in both; its cause was not looked for.

## The start, step by step (TASK-0297)

The rule for both hosts: start fast, and load each item once it is available. The shell needs no list; the sidebar
and the page need the projects' names; only a project's own state needs its inspection.

### Desktop app

Milliseconds since the process started, median of 6 runs, 23 projects, Native AOT builds on Windows. A step counts
once the frame that shows it has been drawn. "Cold" starts its own `harness ui`; "running" finds one that has
already read the projects. "Before" is commit 8d12578 with only the timing added.

| Step | Cold, before | Cold, after | Running, before | Running, after |
| --- | ---: | ---: | ---: | ---: |
| `window`: the window is open | 314 | 310 | 372 | 398 |
| `server`: harness ui answered | 2905 | 622 | 372 | 398 |
| `shell`: the main view, its lists still to come | – | 622 | – | 398 |
| `names`: the sidebar with every project | 3823 | 1083 | 1031 | 873 |
| `ui`: the projects' states too | 3823 | 1211 | 1031 | 874 |
| `page`: the first page has loaded | 3878 | 1233 | 1407 | 1339 |

From the server's answer to the names it took 0.44–0.54 s in all 12 runs after the change. Single runs vary: the
first run after a build, and now and then another one, opens its window about 0.5 s later.

What stood out, and what was done:

- **2.3 s of a cold start was Windows, not harness.** It asks a closed port of this computer again three times, 0.5 s
  apart, before it reports a refusal, and the app only then starts its server. `UiProbe` tells the socket to take the
  first refusal, for loopback addresses only.
- **The names waited for the states.** `GET /api/projects?wait=0` (and `/api/workspaces?wait=0`) answers in about
  10 ms with what is known; the next list takes the inspections that one started. Without it, one slow project would
  hold the sidebar for the list's whole second.
- What remains is layout: about 0.45 s to build and draw the sidebar and the page's frame.

A project not read yet is `checking`: a neutral mark, in no count and no warning. Its row and its page stay the same
objects when the state arrives (`NavProject.Follow`, `NavWorkspace.Follow`). A state read before the page's change
stream opened would be told to nobody, so the lists are asked for once more when it opens while one is `checking`.

To repeat it, publish both programs, put `harness` (and its libraries) beside `harness-ui-app`, and start the app on
a free port. It prints each step and closes once the page has loaded:

```powershell
harness-ui-app.exe 127.0.0.1:18471 --timing          # cold: nothing listens there
harness ui --no-open --addr 127.0.0.1:18472          # running: start this first, wait a few seconds
harness-ui-app.exe 127.0.0.1:18472 --timing
```

### Browser

Milliseconds, `UiPageTimingTests` with `HARNESS_UI_PAGE_TIMING_URL` against a running `harness ui` with the same 23
projects (Edge headless). One run each, except the two Overviews: the median of 4. "Loaded" is from `runtimeReady`.

| Page opened first | Runtime ready, before | Loaded, before | Runtime ready, after | Loaded, after |
| --- | ---: | ---: | ---: | ---: |
| Home | 586 | 2105 | 569 | 1981 |
| Project Overview | 568 | 1650 | 574 | 1572 |
| Project Architecture | 572 | 2176 | 484 | 2029 |
| Project Knowledge | 472 | 1598 | 473 | 1465 |
| Project Work | 470 | 1548 | 466 | 1401 |
| Project Board | 487 | 1475 | 469 | 1449 |
| Project Agents | 482 | 1931 | 466 | 1858 |
| Project Health | 507 | 1898 | 463 | 1940 |
| Workspace Overview | 486 | 2954 | 478 | 2829 |
| Workspace Architecture | 483 | 1457 | 457 | 1502 |
| Workspace Knowledge | 501 | 1420 | 476 | 1380 |
| Workspace Issues | 481 | 1372 | 463 | 1638 |
| Workspace Members | 482 | 1291 | 502 | 1282 |
| Machine | 485 | 1909 | 463 | 1973 |
| Search | 494 | 1125 | 474 | 1148 |
| Docs | 478 | 1224 | 473 | 1402 |

The differences are within run-to-run variation: with the server warm, the browser's start is the runtime's work, and
the splash covers the page until it has loaded (3 s at most). No page stalled for over 200 ms after settling; the
longest was 113 ms. Every page meets 3 s after `runtimeReady`. Counted from the navigation, Workspace Overview does
not (3.2–3.4 s): the server takes about 1.8 s to work out the workspace's system view the first time.

## Where a first open goes

The shell's own start, timed on Search, the lightest page (milliseconds after
navigation, three runs):

| Step | ms |
| --- | ---: |
| `runtimeReady` → `Program.Main` | ~80 |
| Avalonia platform setup | ~80 |
| `App.Initialize`: loading the styles (515 of harness's, Fluent, MarkView) | 225–275 |
| Framework initialization (Skia, fonts) | 120–150 |
| Building `MainView` | ~100 |
| First layout of the shell (sidebar, top bar), overlapping the list fetch | 290–350 |
| The lists arriving and deserialized (the server answers in ~4 ms) | 430–600 |
| `MainViewModel.Show` (sidebar and the page's view models) | 65–130 |
| The page settling (Search) | 500–700 |

No single step dominates. It is the interpreter's cost for first-time work. These
would reduce it:

- **Fewer styles at start.** Load a page's style file when the page is first shown,
  instead of all 20 in `App.axaml`.
- **Fetching the lists before Avalonia starts.** Overlapping the network with
  startup gains little locally, because the single thread still has to deserialize.
  It gains more for a remote server.
- **Lighter templates.** Rows with fewer visuals, and parts built only when shown.
- **AOT.** It halves per-frame costs, but see below.

## AOT

`RunAOTCompilation=true` does not build as is: the Mono AOT compiler of .NET 11
asserts in `sgen-alloc.c` on `SkiaSharp.dll` and `HarfBuzzSharp.dll`. Forcing those
two to stay interpreted makes it build. List them in the SDK's internal
`_AOT_InternalForceInterpretAssemblies` item, for example through
`CustomAfterMicrosoftCommonTargets`. The result, measured in TASK-0225:

| | Interpreter | AOT |
| --- | --- | --- |
| Home's first measure | 0.9 s | 0.42–0.53 s |
| Home's first frame | 1.8 s | 0.95 s |
| `runtimeReady` | ~0.8 s | ~1.5 s |
| Brotli payload | 7.7 MB | 15.5 MB |
| Publish time | ~1 min | ~10 min |
| Navigation to ready | 4.6–5.1 s | 4.6–5.1 s |

Per-frame costs about halve, but the larger download and runtime start take the
gain back, so from opening the page to Home being ready is unchanged. Re-evaluate
when the AOT compiler handles SkiaSharp and HarfBuzzSharp itself.

### Motion on a large Board (TASK-0009 follow-up)

Measured on a real project with 92 cards on its Board (73 done), interpreted bundle, Edge headless, a running
`harness ui`; "from Home" is the address change to the Board settled, two runs each:

| Bundle | Opened first | From Home | Longest stall |
| --- | ---: | ---: | ---: |
| `main` before BP-001 | 5848–6083 ms | 3839–3942 ms | 3227–3324 ms |
| BP-001 with the section rise and the skeleton's pulse | 5602–5880 ms | 4381–4857 ms | 3674–4111 ms |
| BP-001 with all motion off | 5338–5603 ms | 3712–3868 ms | 3274–3404 ms |
| BP-001 without the rise only | 5910–6477 ms | 4038–4096 ms | 3435–3489 ms |
| BP-001 without the rise and the pulse (shipped) | 5673–5998 ms | 3969–4452 ms | 3513–3960 ms |

Animating a whole section (the rise) and pulsing the skeleton for the seconds a Board takes to build both repaint
the section every frame, on the one thread that is building it, and cost about half a second together. Both are
gone; motion stays only on small things (tile lift, chevrons, revealed actions, dialogs, toasts, the week's bars).
Runs vary by about ±0.5 s, so what remains is within noise of `main`.

What remains is the Board itself: `main` also freezes for about 3.3 s building 92 cards. Keeping built pages
alive between visits (TASK-0018, below), opening a task's dialog from what its card already holds, and building a
Board's cards in batches are the next steps.

### Pages kept built for a quick return (TASK-0018)

The page frame and a project's or workspace's page show their content through `KeptContent`
(`src/Harness.Ui/Controls/KeptContent.cs`) instead of a `ContentControl`. It builds a view model's view from its
DataTemplate as before, but keeps the views of the few pages (`MainViewModel.KeptPageCount`, 4) and of each page's
views (`KeptViewCount`, 3) shown last, hidden, and shows the same controls again when the address comes back to
them. `Recent<T>` keeps the view models and disposes the oldest beyond those counts; its view goes with it.

A hidden view is neither measured nor drawn. Its sections hold their live reloads (`SectionViewModel.Hold`): a
change they would reload for is noted and runs once when the view is shown again, so a hidden Board does not
rebuild cards for every change. Animations pause while hidden too (`IPausedWhileHidden`, the service map's
flowing lines).

Measured like the table above (92-card Board, interpreter bundle, Edge headless), "back again" is Home, then the
page again, after opening it from Home; two runs:

| Page | Back again, before | Back again, kept | Longest stall, kept |
| --- | ---: | ---: | ---: |
| Board | 2892 ms | 151–157 ms | 140–145 ms |
| Work | 654 ms | 197–198 ms | 199–200 ms |
| Overview | 898 ms | 156–165 ms | 143–156 ms |
| A workspace's overview | 354 ms | 37–40 ms | – |

A page opened for the first time is unchanged; the UI holds more visuals while pages are kept (Home's ~300 here).

### A task's dialog opens at once (TASK-0019)

From the Board, a task's dialog used to show "Loading…" until it had read the project's whole task list and
blueprints, then the task's agent sessions, one after the other. Now:

- the dialog shows the card's status, priority and type, with a still skeleton, until the task is read
  (`TaskDialog.Preview`);
- a mouse resting on a card or task row for 150 ms reads both ahead (`HoverIntent`, `TaskDetails.Prefetch`), and
  leaving before they are read cancels the requests unless a dialog already waits for them;
- what was read is reused for 30 s (4 projects' task lists, 24 tasks' sessions) and dropped at once when a live
  change touches that project's tasks or its agents' activity (`Services/TaskDetails.cs`);
- the task list and the sessions are read at the same time.

Building the dialog's own controls is unchanged.

### A large Board built in batches (TASK-0020)

`BoardViewModel.Show` builds only each column's first `FirstCards` (6) cards with the answer. The rest follow in
batches of `BatchCards` (4), row by row across the columns, with a frame (`BatchGap`, 16 ms) between batches, so
the browser paints and takes input meanwhile. A column's count comes from the answer, so it is right from the
start. A reload while batches are still coming updates the built cards in place and plans the rest anew.

Measured like the tables above (92-card Board, 73 of them done; interpreter bundle, Edge headless), two runs each:

| Board | Opened first: runtime → loaded | From Home: address → loaded | Longest stall | Stalls after loaded |
| --- | ---: | ---: | ---: | --- |
| All cards at once | 4523–4555 ms | 3120–3165 ms | 2616–2665 ms | none |
| First 8, then batches of 8 | 3336–3809 ms | 1720–1760 ms | 1026–1035 ms | 6, longest 286–424 ms |
| First 6, then batches of 4 (shipped) | 2942–3343 ms | 1492–1509 ms | 917–988 ms | 13, longest 158–210 ms |

"Loaded" is now the first cards. The rest arrive over the next 2–3 seconds, in stalls short enough to scroll and
click through.

### AOT by default (TASK-0017)

Every Release publish of `src/Harness.Ui.Browser` now compiles the `HarnessUiAot` assemblies ahead of time (next
section), so the bundle CI tests and releases ship is the AOT one. That was decided for speed over size:

- the bundle is 13.1 MB with Brotli instead of 7.8 MB, so the budget went from 10 to 14 MB (`UiBundleBudgetTests`,
  `scripts/ui_bundle.py`);
- the publish takes about 5 minutes instead of 1 (the CI and release jobs' timeouts were raised);
- `-p:RunAOTCompilation=false` still publishes the interpreted bundle in under a minute, for demos and local work;
- Debug restores and builds are unaffected, and the solution build still skips the project.

The 92-card project with everything of BP-001 (Edge headless, its own `harness ui`, two runs):

| Page | Interpreter: from Home | AOT: from Home | AOT: longest stall | AOT: back again |
| --- | ---: | ---: | ---: | ---: |
| Board | 1492–1509 ms | 612–691 ms | 336–406 ms | 60–62 ms |
| Work | 850–861 ms | 357–384 ms | 223–227 ms | 71–73 ms |
| Overview | 1098–1178 ms | 469–494 ms | 211–222 ms | 56–57 ms |

On the AOT bundle the Board's batches leave no stall over 100 ms after its first cards. Before BP-001 the same
Board took 3.8–3.9 s from Home with a 3.3 s freeze.

### AOT for the UI's own assemblies only (TASK-0011)

`src/Harness.Ui.Browser` can AOT-compile just the assemblies that build, lay out and bind the UI: the `HarnessUiAot`
list in its project (System.Private.CoreLib, System.Linq, System.Collections, System.ObjectModel, System.Runtime,
System.Text.Json, System.Reactive, DynamicData, CommunityToolkit.Mvvm, Avalonia.Base, Avalonia.Controls,
Avalonia.Markup.Xaml, Avalonia.Skia, Avalonia.Browser, Avalonia.Themes.Fluent, Harness.Ui, Harness.Ui.Browser).
The other 51 stay interpreted through the SDK's internal `_AOT_InternalForceInterpretAssemblies` item. That list
also keeps SkiaSharp and HarfBuzzSharp interpreted, since .NET 11.0.0's compiler crashes on them; they are the
newest stable packages (SkiaSharp 4.159.0, HarfBuzzSharp 15.0.0.100) and no newer .NET 11 is out. Since TASK-0017
every Release publish uses it (see "AOT by default" below); `-p:RunAOTCompilation=false` publishes the interpreted
bundle.

Measured on BEAST (Windows 11, Edge headless, the seeded fixture, `UiPageTimingTests`), with the motion, on-demand
folds and lighter cards of BP-001 in both bundles. Milliseconds; "opened first" is navigation to the page settled.

| Page | Interpreter: opened first | AOT: opened first | Interpreter: from Home | AOT: from Home |
| --- | ---: | ---: | ---: | ---: |
| Home | 2095 | 1684 | – | – |
| Project Overview | 2598 | 1832 | 970 | 339 |
| Project Architecture | 2347 | 1708 | 643 | 304 |
| Project Knowledge | 2775 | 1930 | 978 | 461 |
| Project Work | 2235 | 1792 | 777 | 390 |
| Project Board | 2506 | 2069 | 882 | 495 |
| Project Agents | 2166 | 1926 | 726 | 361 |
| Project Health | 1961 | 1882 | 514 | 245 |
| Machine | 2528 | 1954 | 930 | 412 |
| Search | 1530 | 1605 | 193 | 115 |
| Docs | 1635 | 1679 | 196 | 113 |

| | Interpreter | AOT, UI assemblies | AOT, everything (SkiaSharp and HarfBuzz interpreted) |
| --- | ---: | ---: | ---: |
| Brotli payload | 7.80 MB | 13.20 MB | 15.66 MB |
| Navigation to `runtimeReady` | 195–265 ms | 387–481 ms | 511–563 ms |
| Publish time | ~1.5 min | ~6 min | ~6 min |

Switching pages is about twice as fast on every page, and the longest stalls halve. Opening a page first is
10–30 % faster on the heavier pages, because the runtime's slower start (+0.2 s) is more than paid back; the light
pages (Search, Docs, Health) come out even. This differs from TASK-0225's measurement above, which saw no gain in
time to Home: that compiled everything, on another machine, and measured only the first page.

Shipping it is a decision still open: it needs the bundle budget raised from 10 MB to about 14 MB (here and in
`scripts/ui_bundle.py`), makes the release and CI's `ui` job about 5 minutes slower, embeds about 5.4 MB more in the
`harness` executable, and leans on an internal SDK item. Until then the shipped bundle stays interpreted.

### What the startup download is made of (TASK-0014)

The interpreted bundle is 80 files, 27.6 MB raw and 7.80 MB Brotli. Its largest parts, in KB of Brotli:

| File | KB |
| --- | ---: |
| `dotnet.native.wasm` (runtime, Skia, HarfBuzz) | 2174 |
| Harness.Ui | 621 |
| System.Private.CoreLib | 602 |
| Avalonia.Base | 481 |
| Avalonia.Fonts.Inter | 463 |
| Svg.SceneGraph, Svg.Custom, Svg.Skia, Svg.Model, Svg.Animation, Svg.Controls.Skia.Avalonia, ShimSkiaSharp, ExCSS | ~1000 |
| Avalonia.Controls | 265 |
| Mermaider | 247 |
| System.Private.Xml (+ Linq) | ~150 |
| MarkView.Avalonia, Markdig | 217 |

Candidates, and why none was applied:

- **Load the Mermaid stack only when a document has a diagram** (Mermaider, the Svg assemblies, ExCSS, ShimSkiaSharp,
  System.Private.Xml: about 1.3 MB Brotli). The runtime supports it (`BlazorWebAssemblyLazyLoad` items are honoured
  by the WebAssembly SDK, and `loadLazyAssembly` loads one on demand). Rejected: `harness ui` serves on loopback
  only, and the whole bundle's download and the runtime's start take 195–265 ms from navigation, so removing a
  sixth of the bytes could save some tens of milliseconds. It would cost a lazy `UseMermaid`, and adding
  MermaidTheme's styles at run time, which the trim analysis refuses (IL2026) in the desktop app's Native AOT build.
- **Ship fewer Inter weights or a subset of the font** (463 KB). Rejected for the same reason, and a subset risks
  missing glyphs in user content (names, paths, Markdown).
- **Drop unused Fluent resources.** Not separable: Avalonia.Themes.Fluent is one assembly (about 80 KB Brotli).

On loopback the time goes to the runtime's work, not to the download: see "Where a first open goes" and the AOT
measurements above.
