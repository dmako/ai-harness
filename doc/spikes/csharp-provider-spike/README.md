# Spike: which C# tool could replace the graphify-csharp provider? (TASK-0229)

The task asked about roslynkit; at the user's request, RoslynMcpServer, MadQ.RoslynMcp, Roslyn-Backed-MCP and
claude-roslyn-lsp were evaluated against the same criteria and symbols. How it was measured is in
[measurements.md](measurements.md); the raw output is in [results/](results/), one file per solution.

**Recommendation: prototype a replacement for graphify-csharp on [Roslyn-Backed-MCP](#roslyn-backed-mcp) 5.2.0, the
candidate with the best answer quality among released versions, and keep graphify-csharp until the prototype is
proven. Do not adopt roslynkit 0.2.0, RoslynMcpServer 0.19.0 or claude-roslyn-lsp 1.2.1 now.
[MadQ.RoslynMcp](#madqroslynmcp) answers as well on its unreleased `dev` branch and is worth a rerun once a release
loads solutions.**

**Prototype result (TASK-0231, [prototype.md](prototype.md)):** the pack `roslyn-backed-mcp` gives these answers through
`search_project` and answers on ComplexProject. An edit costs a full reload (17 s on ai-harness-cs, 73 s on
ComplexProject), and each server holds 0.6–1.7 GB. Switch to it once one server per solution is shared across
sessions, then remove the graphify-csharp code.

The deciding criterion is the quality of the answers today, in a released version:

- Roslyn-Backed-MCP answered all eight ai-harness-cs symbols with graphify's callers and references, plus Roslyn's
  calls through concrete types and target-typed `new(...)`. On ComplexProject, where graphify never became ready, it
  agreed with roslynkit and MadQ on every symbol, with calls through interfaces included by default.
- MadQ.RoslynMcp gives the same answers, but only when built from `dev`: its 0.8.1-beta release cannot load a solution.
- claude-roslyn-lsp answered five of eight and missed calls made on an implementing class.
- RoslynMcpServer failed on ComplexProject, and roslynkit has no callers.

Roslyn-Backed-MCP's costs are operational, and the prototype has to measure them:

- it reloads the whole workspace after every edit (13–18 s on ai-harness-cs, not measured on ComplexProject);
- `impact_analysis` failed, so harness walks callers for `code.impact`;
- the pack format needs an environment variable and a `workspace_load` step;
- each server process holds its own workspace (0.5–1.1 GB).

The question: can another tool serve harness's compiler-exact C# answers (`code.callers`, `code.references`,
`code.impact`) in place of graphify-csharp through `harness-graphify` / `GraphifyProvider`? It would have to give the
same or better answers, start and answer acceptably fast on real solutions, and run without the detached warm watch
sessions harness manages for graphify.

Two solutions were used:

- **ai-harness-cs**: `Harness.slnx`, 22 projects, 804 documents;
- **ComplexProject**: a large third-party product solution, 117 projects (105 loadable), about 3,650 C# files, with
  WPF projects whose XAML markup fails to compile in a design-time build. Its name and symbols are not given here:
  its symbols are described by role (a repository class, a service interface, ...).

## All candidates compared

| | graphify-csharp 0.2.3 | roslynkit 0.2.0 | RoslynMcpServer 0.19.0 | MadQ.RoslynMcp (`dev`) | Roslyn-Backed-MCP 5.2.0 | claude-roslyn-lsp 1.2.1 |
| --- | --- | --- | --- | --- | --- | --- |
| Protocol | harness protocol through `harness-graphify` | CLI with text output | MCP | MCP | MCP | MCP and LSP |
| Released | Yes | Yes (NuGet) | Yes (NuGet) | No: 0.8.1-beta (July) cannot load a solution | Yes (NuGet, 2026-11-30) | Yes (2026-12-05) |
| Callers with the calling member | Yes | No | Yes, one overload per call | Yes | Yes | Yes |
| By qualified name | Yes (namespace filter) | Yes; overloads refused | No: needs the declaring file | Yes; overloads together | Yes; overloads together | Unreliable: substring match, overloads refused, some types not found |
| Cold start: ai-harness-cs | ~40 s from its cache, ~6 min cold | 18 s | 25 s, then 8–10 s every call | 28–38 s | 10–12 s | 25–34 s |
| Cold start: ComplexProject | ~19 min to a first snapshot, never ready | 60 s | fails every call (50–70 s) | ~2 min | 112 s | 108 s |
| Warm query | 150–350 ms | 1.3–2.0 s | 8–10 s (no warm state) | 10–50 ms | 8–25 ms | 0.2–1 s |
| After an edit | incremental | full reload | full load per call anyway | ~0.1 s, incremental | full reload, 13–18 s here | ~1 s, incremental |
| After a new file | incremental | full reload | full load per call anyway | full reload, 36–55 s here | full reload, ~14 s here | joins in a few seconds, no reload |
| Memory: ai-harness-cs | 3.5–4.8 GiB (peak 5.0) | 534 MB | 430–640 MB | 550–590 MB | 0.5–0.65 GB | 0.66 GB + 40 MB adapter |
| Memory: ComplexProject | 5.3–5.7 GiB | 635–877 MB | n/a | 660–880 MB | 0.9–1.1 GB | ~1 GB + adapter |
| Shared across sessions | Yes: a detached watch per solution, managed by harness | Yes: a self-managed daemon | n/a | No: one workspace per server process | No: one per server process | Yes: one Roslyn per solution, shared by every process |
| Answer shape for a pack | harness's own | text | flat, with the calling member | nested (file, member, lines) | flat, with the containing member | per caller, with its positions |

The last three all give graphify's callers and references (plus Roslyn's calls through concrete types) and answered on
ComplexProject, where graphify never became ready, in 1 GB or less against graphify's 3.5–5.7 GiB. What separates them
is how they work during an agent's session:

- **MadQ.RoslynMcp** has the best addressing and the fastest answers. It is blocked by its missing release, and harness
  would have to share one server across sessions itself.
- **claude-roslyn-lsp** has the best operating model:
  - Microsoft's own Roslyn language server underneath;
  - one Roslyn per solution shared across processes;
  - incremental edits and new files.

  Its name resolution would have to be replaced by a harness-side step that resolves names to `path:line:col`.
- **Roslyn-Backed-MCP** is released, answers best today and is closest to a pack. But it reloads the whole workspace
  after every edit, so a callers or impact query right after an agent's change waits a full load.

**RoslynMcpServer** has the right shape (an MCP server with compiler-exact `find_callers` that names each calling
member) but opens the whole solution on every call, and refuses ComplexProject outright because of its XAML errors.
**roslynkit** loads big solutions fast and in little memory, but has no callers, no server protocol, and reloads the
workspace after any change.

## Answers compared

On ai-harness-cs eight symbols were chosen to cover methods, an overload set, an interface member and a type
([results](results/ai-harness-cs.md#references-roslynkit-against-graphify)). Every Roslyn-based tool agrees with
graphify on every symbol it answered, once references that two tools put on different lines of one multi-line
statement are paired (graphify reports the statement's start, Roslyn the member name). Two symbols differ, by
semantics, not by errors, in the same way for every Roslyn tool:

- **Interface members.** For `IProvider.Capabilities` Roslyn also finds 7 references and 6 calling members made on
  concrete-typed receivers (`provider.Capabilities()` where `provider` is a `GraphifyProvider`), because Find
  References cascades to implementations. graphify misses those but lists the 12 implementing declarations as
  `implements` edges. For impact, Roslyn's answer is the more useful.
- **Types.** For `ComplexityThresholds` Roslyn counts 9 target-typed `new(11, 21, 51)` constructions that graphify
  misses (24 references against 16). graphify alone counts one `var` whose inferred type it is.

Per tool, the gaps are in addressing:

| Tool | Symbols answered (of 8) | Gap |
| --- | --- | --- |
| roslynkit | 8 references, no callers | refuses an overload set by name; answers each doc-comment id it lists |
| RoslynMcpServer | 8 | one overload per call (`LoadFiles`: 3 callers of the other overload missing until it is asked too) |
| MadQ.RoslynMcp | 8 | a type declared in several projects needs its qualified name; `isDirect=false` for calls through an interface |
| Roslyn-Backed-MCP | 8 | none |
| claude-roslyn-lsp | 5 | overload set refused; `IProvider.Capabilities` also matches `IProviderRegistry.Capabilities`; `ComplexityThresholds` not found by its qualified name |

On ComplexProject ([results](results/complex-project.md)) **graphify-csharp produced no answers to compare against.**
It reached a first snapshot after about 19 minutes, then kept cycling through `background_refresh` and `recovery`
(loading projects, compiling, extracting references) for the rest of the session. It never reported ready, and a
bounded query timed out after 45 s. roslynkit, MadQ.RoslynMcp and Roslyn-Backed-MCP agree on every symbol: a
repository class 3 references, a service interface 16, a service method 1 caller, a repository method 1, a
notification method 4 (all calls made on the implementing class), an overloaded service method 7. Where
claude-roslyn-lsp resolved a name, it agreed, except for the notification method: the call hierarchy of an interface
member lists only calls made through the interface, so it counted 0.

## roslynkit

| | roslynkit 0.2.0 |
| --- | --- |
| Form | .NET global tool (`dotnet tool install --global roslynkit`), NuGet versions 0.1.0 (2026-07-07) and 0.2.0 (2026-08-02) |
| Protocol | A CLI that prints Markdown-flavoured text. "No MCP transport", "No LSP transport" and no general-purpose server are stated non-goals |
| Warm state | A same-user daemon per target, started on demand behind the CLI over a named pipe, exiting after 5 idle minutes. Its pipe protocol is internal |
| Freshness | Before every request it runs `git status --untracked-files=all` and hashes; any change (an edit, a new untracked file) causes a full MSBuild workspace reload. Needs one Git worktree with a committed `HEAD`; no submodules |
| Operations | `symbols`, `definition`, `type-definition`, `references`, `implementations`, `document-symbols`, `document-text`/`-lines`, `symbol-source`, `quick-info`, `signature-help`, `diagnostics`, `workspace`, FTS5 `index`/`search` |
| Licence, maintenance | MIT; one maintainer, 4 stars, created 2026-06-24, last push 2026-09-11, no GitHub releases. The README on `main` describes `symbol-context`, which 0.2.0 does not have |

Mapped onto what `GraphifyProvider` serves (`code.callers` from `query callers`, `code.references` from `query usages`,
`code.impact` breadth-first over callers or usages up to four hops):

| harness capability | graphify-csharp | roslynkit 0.2.0 | Gap |
| --- | --- | --- | --- |
| symbol lookup | `query symbols <name> --namespace` → node ids | `symbols --query`; or `--symbol` takes a qualified name and refuses an ambiguous one, listing doc-comment ids | Workable: retry with each id. `symbols` took 11.6 s warm on ComplexProject |
| `code.references` | `query usages`: location plus the referencing member | `references`: location only (file:line:col of the name) | Workable; no referencing member |
| `code.callers` | `query callers`: the calling member, as a node | none. Only `references`, then `document-symbols` per file and the nearest declaration above each reference | Approximate and slow: one extra ~1.5 s call per file. Lambdas, local functions and field initialisers are misattributed |
| `code.impact` | four hops of callers/usages at ~150 ms each | the same walk over the callers workaround | At ~1.5–2 s per call, a walk touching tens of members takes minutes |
| warm session control | harness starts, sweeps and stops sessions; the UI lists them | the daemon manages itself (`daemon status/stop`) | Simpler; nothing for harness to manage |

Its warm cost is not process start (84 ms for `roslynkit version`); it is the Git fingerprint the daemon computes
before every request. On ComplexProject one query, with nothing edited by the spike, paid a 55 s reload: that
repository's `.harness/` folder shows as untracked (its `.gitignore` covers only `*.db`), so harness's own writes there
probably change the fingerprint. In a repository being edited by an agent, nearly every query after an edit would be a
cold one.

It does not fit a provider pack: packs configure MCP servers or harness-protocol commands, and roslynkit speaks
neither. It would need a `harness-roslynkit` adapter that runs the CLI per request and parses its text output, resolves
names to doc-comment ids, and builds callers and impact from `references` plus `document-symbols`, with their
imprecision. It adds nothing `search_project` lacks: ripwire and codebase-memory already answer references and
name-based callers in well under a second.

## RoslynMcpServer

[JoshuaRamirez/RoslynMcpServer](https://github.com/JoshuaRamirez/RoslynMcpServer).

| | RoslynMcpServer 0.19.0 |
| --- | --- |
| Form | .NET global tool `RoslynMcp.Server` (`roslyn-mcp`, net9.0), plus a `RoslynMcp.Cli` exposing the same tools with JSON output |
| Protocol | MCP over stdio; 68 tools: refactorings with preview, navigation, analysis, generation, conversion |
| Navigation | `find_callers` (calling member with its fully qualified name, location, snippet), `find_references`, `find_implementations`, `get_type_hierarchy`, `search_symbols`, `go_to_definition`, `get_symbol_info` |
| Symbol addressing | `sourceFile` + `symbolName`, with `line`/`column` to choose among overloads; no lookup by qualified name alone |
| Warm state | None for navigation: every call creates an `MSBuildWorkspace`, opens the solution and disposes it. A warm session cache exists only for refactoring transactions |
| Load failures | Any workspace diagnostic of kind `Failure` fails the call (error 5004); not configurable |
| Licence, maintenance | MIT; one author, 39 stars, 14 forks, created 2026-01-29, v0.19.0 released 2026-12-03, commits most days |

Each call costs a full solution load: 8–10 s on ai-harness-cs (25 s for the first). On ComplexProject each call took
50–70 s and failed, because the WPF projects' XAML failures are `Failure` diagnostics. A pack passes a name, and it
needs the declaring file, so each answer would take `search_symbols` and then `find_callers`: two full loads.
`code.impact` would take minutes.

What would change the answer: navigation tools that reuse a warm, watched workspace (the `SolutionSessionManager` it
already has for refactorings), and an option to load past project failures. Then it would be a strong candidate: MCP,
callers with the calling member, active maintenance, a small footprint.

## MadQ.RoslynMcp

[MadQ/RoslynMcp](https://github.com/MadQ/RoslynMcp), in its latest release and in its `dev` branch built from source.

| | MadQ.RoslynMcp |
| --- | --- |
| Form | .NET tool `MadQ.RoslynMcp` (`madq-roslynmcp`, prerelease only; .NET 10 or 11 SDK), or a release zip. Only release: 0.8.1-beta (2026-07-18). `dev` is five months and hundreds of commits ahead, unreleased |
| Protocol | MCP over stdio; 52 tools on `dev` (40 in 0.8.1-beta): discovery, navigation, reading, editing, refactoring with preview and approval tokens, build, diagnostics |
| Navigation | `roslyn_find_callers` (`isDirect=false` for calls through an implemented interface member), `roslyn_find_references`, `roslyn_find_implementations`, `roslyn_get_call_graph`, `roslyn_get_type_hierarchy`, `roslyn_get_symbol_definition` |
| Symbol addressing | `symbolName` as a simple name, `Type.Member` or a fully qualified name, optionally `containingType`; an ambiguous name is refused with candidates. All overloads of a name are answered together |
| Answers | Grouped by file and enclosing declaration (`method ExecuteAsync`, its line range), each with the matching lines; the declaration is named without its type; paged |
| Warm state | One MSBuild workspace per solution in the server process (five by default), kept current by a file watcher; adding or deleting a file reloads the workspace |
| Load failures | Loads past failed projects; `roslyn_check_drift` reports load health. 0.8.1-beta falls back to an `AdhocWorkspace` (no MSBuild, no package types) when it finds no `.csproj`, and reports it only in `roslyn_info` |
| Side effects | Logs and file backups under `%LOCALAPPDATA%\RoslynMcp`; `setup` can install client hooks; no tracked file changed in either repository |
| Licence, maintenance | MIT; one author, 26 stars, 6 forks, created 2026-03-22, commits most days, a declared stability policy from 0.9.0 |

The release does not load a `.slnx`: it silently compiles the folder's `.cs` files without MSBuild. Everything below is
`dev` at `d743d5e`.

Integration as a `type = "mcp"` pack:

- **Callers and references:** `{query}` passes a qualified name as `symbolName` unchanged.
- **Nested answers:** the generic mapping can flatten `callers.in.matches`, but a flattened entry cannot read the
  file and declaration of the levels above it. So the mapping needs fields from enclosing levels, or a small adapter.
- **Impact:** MadQ has no impact tool, so harness would walk callers itself, as `GraphifyProvider` does. At 10–50 ms a
  call, a four-hop walk is affordable.
- **Shared warm state:** an MCP pack starts one server per harness session and agent, so each pays the cold load and
  holds its own 0.6–0.9 GB. Sharing one process per solution means keeping session management (in a smaller form) or
  waiting for MadQ's planned shared workspace service ([#86](https://github.com/MadQ/RoslynMcp/issues/86)).

## Roslyn-Backed-MCP

[sight-picture/Roslyn-Backed-MCP](https://github.com/sight-picture/Roslyn-Backed-MCP).

| | Roslyn-Backed-MCP 5.2.0 |
| --- | --- |
| Form | .NET global tool `Darylmcd.RoslynMcp` (`roslynmcp`, .NET 10 SDK), also via `dnx` and as a Claude Code plugin. NuGet: 62 versions, 5.2.0 on 2026-11-30; the GitHub releases page stops at v1.34.0 (May) |
| Protocol | MCP over stdio; 171 tools (110 stable, 61 experimental), 14 resources, 20 prompts |
| Navigation | `find_references`, `callers_callees`, `impact_analysis` (one hop), `symbol_search`, `find_implementations`, `type_hierarchy`, `symbol_relationships`, and more |
| Symbol addressing | `metadataName` (a qualified name), a `symbolHandle` from another tool, or a file position; an overload set is answered together |
| Answers | Flat lists of locations, each with `containingMember` fully qualified, `previewText` and a classification |
| Warm state | Workspaces opened by `workspace_load` and named by a `workspaceId`, held in the server process. Any change to the solution's files, an edit included, reloads the workspace before the next answer |
| Requirements | `ROSLYNMCP_SANCTIONED_ROOTS` must be set, or every path-taking tool refuses |
| Load failures | Loads past failed projects (ComplexProject: 49 workspace errors). It reported `restoreRequired` on two restored solutions |
| Licence, maintenance | MIT; one maintainer, 3 stars, 1 fork, created 2026-03-13, commits daily |

Of all the candidates, its answers suit a `type = "mcp"` pack best: `items` and `containingMember` map straight onto
references and callers, and `metadataName = "{query}"` takes harness's qualified names. Two small pack-format additions
are needed: an environment variable for the server, and a load step whose result (the `workspaceId`) later calls use.
`impact_analysis` refused every call with a parameter-binding error, so impact would be walked in harness. Its weak
part is freshness: every edit makes the next answer wait for a full reload, and in an agent's session the question
usually follows an edit. The answer is still correct; it costs time, not quality.

## claude-roslyn-lsp

[lahma/claude-roslyn-lsp](https://github.com/lahma/claude-roslyn-lsp).

| | claude-roslyn-lsp 1.2.1 |
| --- | --- |
| Form | A Native AOT executable per platform (GitHub releases), or the `claude-roslyn-lsp` NuGet tool via `dnx`, or a Claude Code plugin. It contains no compiler: it downloads Microsoft's `roslyn-language-server` (pinned 5.12.0-1.26426.8, SHA-512 checked, ~70 MB) into a per-user cache and runs it as a child |
| Protocol | Both: `lsp` mediates Roslyn's language server for LSP clients; `mcp` serves 13 tools over stdio |
| Navigation (MCP) | `findReferences`, `getCallHierarchy` (callers or callees, one level, each with a position to go on from), `resolveSymbol`, `findImplementations`, `getSymbolSource`, `getTypeMembers`, plus diagnostics and four editing tools |
| Symbol addressing | `symbol`: a name, or `path:line:col`. The name is matched as a substring of the display name, so a fully qualified name still matches `IProviderRegistry.Capabilities` for `IProvider.Capabilities`. An overload set is refused with the candidates' positions, and a type is not always found by its namespace-qualified name |
| Warm state | One Roslyn per solution, shared: the first process hosts it and publishes a session file, later ones attach over a named pipe. It holds requests until the workspace has loaded, recycles a grown child when idle, and restarts a crashed one |
| Freshness | Its own file watcher: an edit applies in about a second; a new file joins its project a few seconds later without a reload |
| Load failures | Loads past failed projects (ComplexProject: 105 of 105 loaded, 1 load error reported) |
| Licence, maintenance | MIT; one maintainer, 3 stars, created 2026-09-10, releases 0.9.0 to 1.2.1 since 2026-11-19 |

Warm queries take 0.2–1 s: slower than MadQ or Roslyn-Backed-MCP, since each goes through the language server's
protocol, but well within an agent's patience. Harness's names cannot be passed as they are: they have to become
positions. An adapter, or a pack with a resolve-per-call step, would:

1. call `resolveSymbol` and keep the candidates whose qualified name matches exactly. It is not yet checked whether
   its answer carries enough to tell same-named types in different namespaces apart.
2. ask `findReferences` or `getCallHierarchy` at each candidate's `path:line:col`, merging overloads.
3. for an interface member, also ask at its implementations (`findImplementations`) to count calls made on concrete
   types.
4. walk `getCallHierarchy` positions level by level for `code.impact`.

What it removes is what the other candidates would need harness to build: a warm Roslyn shared by every session and
agent, kept fresh and recycled, with no session manager in harness.

## What a replacement would remove

About 2,000 lines specific to graphify: `GraphifyProvider` (773), `GraphifySessionManager` (589), `GraphifyDiscovery`
(191), `GraphifyRecords` (108), the `harness-graphify` executable (about 255) and `Core/Graphify` models (69). Also the
special cases:

- `McpCommand`'s input discovery for the pack;
- `SyncCommand` leaving `graphify-csharp` out of sync refreshes;
- `ConfiguredProviders` allowing detached children only for that pack;
- the `harness graphify` session commands;
- the C# sessions sections in Machine and Agents (`GraphifySection`, `/api/graphify/sessions`).

With claude-roslyn-lsp the session manager goes too; with MadQ.RoslynMcp or Roslyn-Backed-MCP a smaller one has to
share a server per solution across sessions.

## Follow-up

Proposed, not created; each needs the user's approval as a task for BP-011.

1. **Investigate graphify-csharp's refresh/recovery loop on a large WPF solution.** Find out whether its design-time
   builds rewriting WPF `obj/` files retrigger its own watcher. Find out whether harness should surface a session that
   never becomes ready, and report the observation upstream.
2. **Check harness's own files against Git-fingerprinting tools:** `.harness/.gitignore` covers only `*.db`, so files
   harness rewrites (`backups/`, `harness.db.findings-inputs`, the database's `-wal`/`-shm`, if not ignored) show as
   untracked changes. Decide whether `harness init` should ignore everything in `.harness/` except the committed
   `config.toml`.
3. **Prototype a Roslyn-Backed-MCP provider** (done in TASK-0231, see [prototype.md](prototype.md)) for `code.callers`, `code.references` and `code.impact`: a
   `type = "mcp"` pack with `metadataName = "{query}"`, the pack-format additions it needs (a server environment
   variable, a `workspace_load` step whose `workspaceId` later calls use), and impact walked in harness. Run it beside
   graphify-csharp on ai-harness-cs and ComplexProject, measure the reload after an edit on ComplexProject and the
   memory of one server per session, then decide the switch and the removal of the graphify code.
4. **Rerun MadQ.RoslynMcp** when a release loads solutions (0.9.0 or later), and report claude-roslyn-lsp's name
   matching upstream (a qualified name should match whole dot-separated segments, and a namespace-qualified type
   should resolve).
5. **Revisit roslynkit** when a release ships `symbol-context` and a warm query path without a full reload per Git
   change, and **RoslynMcpServer** when its navigation tools keep a warm workspace and load past failed projects.
