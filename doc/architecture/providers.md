# Providers

Source: [`src/Harness.Providers`](../../src/Harness.Providers).
Providers depends only on Core. Infrastructure builds configured adapters;
transport processes and discovery remain behind Core contracts.

## Capability routing

The registry maps capability names to providers, isolates failures and merges
partial results with provenance. Provider selection respects enabled state,
`only`, project markers and context participation. Skipping a provider's overview
controls inclusion rather than changing its execution semantics. Configuration
is lazy: constructing a registry does not start every backend.

Deadlines and caller cancellation are propagated independently. Supervisors bound
frames, diagnostic buffers and pending requests, handle disconnects, and own their
child processes. A slow or broken provider does not block unrelated healthy
results. Health and coverage output distinguishes unavailable, unsupported and
empty answers.

## External protocols

- Generic MCP adapters use the MCP SDK client and a supervised stdio transport.
  Mapping templates render arguments and normalize configured result fields,
  including modern object rows and legacy table shapes.
- Protocol adapters speak `harness-provider/1` and use advertised capabilities,
  explicit JSON requests and bounded responses.
- A generic MCP provider with a `resolve` mapping finds the repository's project
  in the provider's index. `harness sync` gives it a `NotIndexedMemo` (one file
  per provider and repository under `<global config dir>/providers/not-indexed`):
  a "not known" answer is remembered, and the next syncs' refresh and questions
  fail fast with the same note instead of starting the provider (TASK-0103). The
  answer counts while its fingerprint holds (the provider's command, arguments,
  resolve and refresh mappings, and the names of the files in the directory that
  `resolve.index` names, SQLite sidecars and temporary files left out: indexing a
  repository adds a file there) and for a day at most, for indexes made through
  channels harness cannot see. With `resolve.index_names = "root"` the files are
  named after the repositories' paths, and only one that can be this repository's
  counts, not another repository's new index (TASK-0323). A successful resolve
  forgets it. MCP sessions and doctor do not use the memo.
- With `resolve.check` the project name found is remembered as well (TASK-0323,
  `ProjectNameMemo`, one file per provider and repository under
  `<global config dir>/providers/projects`), by syncs, MCP sessions and harness ui.
  It is never trusted as it is: each process first asks the check call about it,
  which answers with the project's root. When that is not this repository's root,
  the project is unknown or the server has no such call, the name is forgotten and
  looked up in the list again. When a question's error matches `resolve.unknown`
  (the index went away while the session ran), the project is looked up again and
  the question asked once more.
- A refresh whose error matches `refresh.busy` (another index run is in the way)
  is asked again every 2 s, and one whose error matches `refresh.retry` (it was
  aborted) at most twice more; neither once the refresh has taken 30 s
  (`GenericMcpProvider.RefreshBound`). Such an answer is recorded as `skipped`.
  A refresh still in the way of another run then ends `pending`: the sync is no
  failure, but `sync_state.providers_stale` stays set, so the next sync refreshes
  the index even when no file changed. One still aborted fails.
- A pack's `env` is added to the server's environment (`{root}` filled in). Its
  `load` mapping runs one tool before the first question of each server process
  and gives the named value of its answer to every mapping as `{load}`; `{solution}`
  in its arguments is `SolutionDiscovery.Find` (TASK-0231). A capability with `walk`
  has no tool: `GenericMcpProvider` asks the walked capability again for every new
  member, up to `depth` hops (default 4), each member once at its first hop. A mapping's
  `overloads` call lists the symbols an overloaded name stands for; when it lists them, the
  mapping's call is made once per symbol with its handle in place of every `{query}` argument.
- A provider's `symbols` mapping (TASK-0322) serves capabilities with `overloads`, on servers that know a symbol by its
  full name or handle only. For a dotted name the `known` call (or the capability's own, when it is the same tool) says
  whether it is a full one; any other name goes to the `tool` that searches symbols, and `SymbolName` decides which of
  the listed symbols it stands for: whole segments from the end, case counting, type arguments and parameters ignored,
  constructors only as `Type.Type` or `Type..ctor`, symbols in the solution's files before others. Each is asked by its
  handle, up to 10 names; `ProviderResult.Note` says which, or that nothing has the name. Impact starts its walk from
  the full names found. Why not ask with the name as given: Roslyn-Backed-MCP 5.5.0's `find_references` compares a name
  it does not know with every symbol of every compilation, libraries included, before it answers `NotFound`: 4 to 15 s
  on this repository, where its `callers_callees` says so in about 10 ms and `symbol_search` lists the matches in 0.2
  to 0.7 s. That comparison was the cause of the 4 s a warm question took; a full name takes 20 to 70 ms. What stays is
  the server's: the first question after a load takes about 4 s more (first use of the compilations), and the first
  after any edit waits until it has loaded (12 to 14 s) and compiled (4 to 5 s) the whole solution again.
- A provider with `shared = true` (TASK-0232) has one server process per key, the SHA-256 of its name, command,
  arguments, directory, canonical root and environment, for every harness process on the machine.
  `ProviderProcessFactory` hands `McpSupervisor` a `SharedServerConnection` (an `IProviderProcess` over a
  current-user named pipe) instead of starting the server; the first connection starts the broker, a detached
  `harness providers serve <spec>` (`SharedServerHost`), whose `<key>.lock` lets one broker run per key. Its files
  live in `<global config dir>/shared-servers` (spec, record, lock, log). The broker starts the server, forwards the
  first `initialize` and answers later ones from it, renumbers request ids per connection, answers `ping` itself,
  forwards `notifications/cancelled` and drops other notifications. It keeps the `load` tool's answer per arguments
  for the life of the server process, so each server process loads once. It also puts agents' questions before
  background work of any process (TASK-0322, `QuestionGate`): a provider brackets each question, a whole impact walk
  as one, with `notifications/harness/question`, and marks a background call with `harness/background` in its `_meta`.
  While a question or an unmarked call is open, a marked call is held back; one the server already has is left to
  finish. Each held call goes through after 5 minutes (`ProviderLimits.BackgroundHold`) at the latest, a cancelled one
  or one whose connection ends is dropped, and a connection that ends closes its questions. The answer's
  `harness/held_ms` takes the wait out of the recorded latency. Neither mark reaches the server. A provider that is not
  shared has a server per process and needs none of this. With no question for `idle_minutes` (120)
  it stops; past `memory_mb` with nothing pending it kills the server. A server that ends closes every connection
  and the sessions' supervisors reconnect and load again. `harness providers sessions` and harness ui list the
  brokers' records and send them `stop` or `restart` lines on the pipe. A record whose process id belongs to a process
  started later, with the broker's lock free, is a dead broker's. A connection that finds a broker stopping starts
  another until the lock is free. The background measurer's servers stop earlier ([Side effects](side-effects.md)).

## Built-in search

Provider type `builtin` (`Harness.Providers.Search.RgFdProvider`, registered as
`search`) serves `code.text_search` through `rg --json` and `code.file_search`
through `fd`, or `rg --files` filtered by the file name when only rg is
installed. It needs no external MCP server: each call starts the tool in the
project root through `IProviderProcessFactory`, reads its output line by line up
to the limit (plus one, which marks the answer truncated) and at most 2 MiB, then
stops the whole process tree; caller cancellation and the provider's timeout do
the same. rg runs with `--sort path` so the first matches are always the same;
fd's answer is collected and sorted. The query is escaped as the packs'
`{query_regex}` (`McpMapping.QuoteMeta`), a `path` becomes the absolute search
path (`{abs_path}`), and items carry the rg-fd pack's fields (`McpMapping.Relative`
paths, `start_line`, `snippet`), so routing and ranking treat both alike.

Detection lives in Core (`SearchTools`), so Infrastructure (doctor's `search`
check), Mcp (`provider_status`'s `unavailable` list) and Cli (`harness report`
finding) can report it without referencing Providers: rg, and fd or `fdfind`, on
`PATH` (Windows tries `.exe`, `.cmd`, `.bat`, `.com`), or the `[providers.search]`
`rg`/`fd` overrides, cached per process. `SearchTools.Status` decides the state:
off (`enabled = false`), superseded (an enabled `rg-fd` pack entry, unless
`[providers.search] enabled = true`), missing (no tool; the registry records an
`UnavailableProvider` with the install hint per OS) or active.
`ConfiguredProviders.Build(builtInSearch: true)` (the MCP server, its workspace
registries and harness ui's probe) adds it; other callers get it only from an
explicit `[providers.search]` entry. The `[providers.search]` table without a
`type` loads as type `builtin`; validation allows only `enabled`, `rg`, `fd`,
`timeout_ms`, `only`, `languages` and `context` on it.

Embedded packs provide defaults for codebase-memory, NuGet, rg/fd (optional;
superseded by the built-in search), ripwire and Roslyn-Backed-MCP, which replaced
the graphify-csharp pack (TASK-0234). A table still using a removed pack fails only
its own provider (type `removed`, named unavailable with what replaced it) and
the other providers still serve; one that sets `enabled = false` is ignored. They configure external tools rather than bundling those tools.
Users can override commands, filters and capability mappings in TOML. Protocol
and process-worker tests run with deterministic local test servers; installed
backends have separately enabled smoke tests.

codebase-memory's pack only refreshes an index that exists (`[refresh]`); a
repository gets its first index from codebase-memory itself, through its per-user
`auto_index` setting (off by default) or an `index_repository` call by hand.
`CodebaseMemoryAutoIndex` is the doctor check `codebase-memory-index` (TASK-0281):
it reads `<command> config get auto_index`, warns while it is false, and is skipped
without an enabled provider or a runnable executable. `harness doctor --fix
codebase-memory-index` runs `<command> config set auto_index true` (shown first with
`--dry-run`, and in harness ui like the Roslyn settings fix) and `provider_status`
reports it under `configuration` while the setting is off.

On Windows next to Codex's sandbox, codebase-memory-mcp (0.10.8 and later)
refuses to create its coordination endpoint under `%LOCALAPPDATA%`, because
Codex grants the local group `CodexSandboxUsers` Modify on the profile
([codebase-memory-mcp#2023](https://github.com/DeusData/codebase-memory-mcp/issues/2023));
`CBM_RUNTIME_DIR` naming an owner-only folder outside the profile works around
it, `CBM_CACHE_DIR` does not. `CodebaseMemoryRuntimeCheck` is the doctor check
`codebase-memory-runtime` (TASK-0282): with an enabled codebase-memory provider
and Codex's sandbox present (the group exists, or the `%LOCALAPPDATA%` chain up
to the profile grants write access to a principal other than the user, SYSTEM
or Administrators), it reads `CBM_RUNTIME_DIR` as the provider process sees it
(its `env` block, else harness's environment) and warns while it is unset,
names a missing folder, or names a folder (or a parent) that grants write
access to another principal. The operating-system probes sit behind
`IRuntimeSecurity`, so tests decide every case without Codex. The warning
gives the PowerShell steps and has no automatic fix; harness ui's provider card
shows it ahead of the auto_index check and `provider_status` under
`configuration`. Core's `CodebaseMemoryRuntime` recognizes codebase-memory's
`secure CLI coordination could not be created` / `grants mutation rights ...
to untrusted identity` error: a failed start's health and a failed call's
`ProviderException` carry its hint instead of the generic start failure.

The codebase-memory pack supports codebase-memory-mcp 0.11 to 0.13 (earlier
versions through its `chain` fallbacks) and is tested with 0.12.1 and 0.13.0
(TASK-0279): 0.13.0 answers every tool the pack calls in 0.12.1's shapes and
rebuilds each index in full once after upgrading. In a linked worktree its refresh
passes `index_worktree = true` (`worktree_args`; 0.13 and later, earlier versions
ignore it), so codebase-memory's own `ignore_worktrees` setting does not skip a
worktree index harness refreshes.

Who gets in the way of a refresh (TASK-0323): codebase-memory's own watcher
(`auto_watch`), which starts to index a commit's changes within its poll interval,
as the sync does. Its server runs one index job per project; a call with the same
options joins the job under way and answers with its result, one with others is
refused with "another index operation for this project is active with different
options" (`application_index_args_equal` in its `src/daemon/application.c`, in
0.11 to 0.13). harness passed `index_worktree = true` everywhere, which the watcher
does not, and so was refused; in the main worktree it now passes nothing the
watcher does not. Two syncs pass the same options and never refuse each other. A
job that began before the sync is as good as its own: a run during which files
change is aborted (`aborted_previous_preserved`, "semantic inputs changed" in its
log) and the index before it stays, so a run that succeeds holds the files as they
are at its end. In a linked worktree the options still differ and the refresh
waits for the watcher's run.

`list_projects` takes long in 0.13.0 (measured: 2 s with one project, 3 to 4 s with
nine), and an error about an unknown project as long, since it lists them;
`index_status` about one project takes about 30 ms.

`CodebaseMemoryRelease` says when the installed version (the
one its running server reported in `serverInfo`, else what `--version` prints) is
older than its newest release, never below 0.13.0: the release is read like
harness's own (`UpdateChecker`, kept in `codebase-memory-release.json` for a day),
but asked in the background and never waited for, and not at all offline,
with `HARNESS_UPDATE_OFFLINE` or `[update] check = false`. `provider_status` shows
it as the provider's `update` (with `version`, what the server reported), harness
ui on the provider card, and Machine › Tools as the version line of
codebase-memory-mcp with where to get the newer release; harness never installs
it.
