# Reference

What every command and setting does. `harness <command> --help` shows a
command's flags; the "Using harness" guide (`harness docs guide`) explains
how to work with it.

## Install, upgrade, uninstall

Harness needs Git and nothing else: no Node, no Python, no network access
(only `harness update` and the Machine page's release check ask GitHub).

1. Put `harness` (and `harness-agents` beside it) on your `PATH`, e.g.
   `~/.local/bin`. On macOS and Linux make them executable (`chmod +x`);
   on macOS the first run may need `xattr -d com.apple.quarantine harness`.
2. In a repository you work on:

   ```sh
   harness init        # creates .harness/ (kept out of Git)
   harness install     # in a terminal: choose MCP server, agent instructions,
                       # hooks and shell completion, review, apply
   harness doctor      # checks everything, with fixes
   ```

   Without a terminal (scripts): `harness install --client all`, then
   `harness instructions` and `harness hooks install --kind git`.
3. Restart Claude Code / Codex so they pick up the harness MCP server.

**Upgrade:** `harness update` downloads the newest release for this
platform from GitHub, checks it against the release's `SHA256SUMS` and
replaces the executables beside the running `harness` (and
`harness-ui-app`, when it is installed there); or replace the binaries by
hand. Then run `harness migrate`. It migrates
the global config, the knowledge databases and every registered project
(config, database, the guidance, hooks and MCP entries already installed),
then syncs each project's worktrees. Before a database is migrated, harness
copies it to `.harness/backups/` (the last 5 are kept). An MCP entry or hook
whose executable no longer exists is pointed at the binary running `migrate`;
one whose executable still exists keeps it.

**Uninstall:** `harness uninstall --all --project <repository>` removes
everything harness added (MCP entries in every scope, Git and client hooks,
the agent instructions, shell completion) and nothing else; `--dry-run`
shows it first. The project's data in `.harness/` stays unless you also pass
`--delete-data`. Then delete the binaries. In a terminal, `harness
uninstall` alone lets you pick what to remove.

## Commands

| Command | What it does |
|---|---|
| `harness init` | Creates `.harness/` for the repository (safe to rerun), and the project and global `config.toml` with every option commented out; run again after an upgrade, it brings both up to date (see Configuration). |
| `harness update` | Installs the newest release from GitHub over the running harness: the archive for this platform, verified against `SHA256SUMS` before anything changes; each replaced file is moved aside (`NAME.old`, deleted once it no longer runs) and put back if the update fails. Only harness's own files are touched. `--check` only prints this version and the newest one (GitHub is asked every time; offline the newest is unknown). `--prerelease` counts prereleases. After installing, the new harness runs `harness migrate --providers` and the update says which provider versions moved and which were kept. Restart `harness ui` afterwards and run `harness migrate`. |
| `harness migrate` | After an upgrade: brings the machine (global config, knowledge databases, user-scope MCP entries and hooks) and then every registered project (what `init` does, plus the guidance, hooks and MCP entries it already has) up to date, and syncs every worktree that exists. Projects run in parallel (`--jobs N`, default the processor count up to 4). `--full` makes the syncs full ones, `--dry-run` changes nothing, and `--json` gives a per-project result. It also moves provider versions (Providers › Provider versions); `--providers` does only that. A project's recorded calls of provider packs harness no longer ships (such as `graphify-csharp`) are dropped unless a table still names one; reports only ever count the providers a project serves with. Exits 1 when a project failed or was skipped (its folder is missing; it stays registered). |
| `harness install` / `uninstall` | In a terminal: the setup wizard. With flags: adds or removes harness in Claude Code / Codex (`--client`, `--scope`, `--dry-run`). |
| `harness doctor` | Checks the installation, database, clients, hooks, providers, NuGet package sources, npm registries, pub.dev and SCM connections, with a fix for each problem (`--all`: every project on the machine; `--fix roslyn-config` writes the roslyn-backed-mcp settings it proposes, see Providers › Roslyn-Backed-MCP settings; `--fix workspace` loads a workspace that failed to load again, see Providers › Roslyn-Backed-MCP workspace). |
| `harness status` | The project, its Git state, database and clients. |
| `harness sync` | Refreshes the recorded state (branch, HEAD, files, findings). The Git hooks run it for you. C# files that need the C# server are measured afterwards in the background (see Providers › Background measuring of C#). |
| `harness instructions` | Adds the harness guidance for agents to AGENTS.md / CLAUDE.md (`--remove`). |
| `harness hooks` | Optional hooks: Git sync, Claude Code and Codex tool events (`install`, `uninstall`, `status --kind git,claude-code,codex`). |
| `harness tasks` | The task queue: list, show, next, claim, complete, block, defer, ready, release, import. |
| `harness memory` | One memory: `show`, `retire --reason`, `promote --to`, `share` and `withdraw` (see Shared knowledge). |
| `harness proposals` | Knowledge agents proposed: list, show, approve, reject. |
| `harness projects` | Every repository on this machine that uses harness (`forget <id>` drops one from the list). |
| `harness workspace` | Groups related repositories for cross-project search and knowledge. |
| `harness scm` | This machine's SCM connections (GitLab, Forgejo, GitHub): `list`, `add`, `set`, `remove`, `renew`, `test`, `alias`, `use`, `which` (see SCM connections). |
| `harness search <query>` | Code search here, or across the workspace (`--workspace`). |
| `harness providers sessions` | The shared provider servers (roslyn-backed-mcp's): list, restart, stop. |
| `harness report` | What you can act on so harness serves your agents better (providers, hooks, instructions, knowledge), each with a suggested action. How harness itself gathers and serves is for its developer: it reaches them only in the opt-in telemetry. |
| `harness ui` | Opens the local GUI over every project on this machine; `--detach` serves it in the background and gives the console back, `--stop` ends that one. |
| `harness docs [section]` | This documentation. |
| `harness completion` | Shell completion for zsh, bash, fish and PowerShell. |
| `harness telemetry` | Opt-in export of aggregated usage reports (off by default). |
| `harness mcp` | The MCP server the clients start; you do not run it yourself. |

## Connecting Claude Code and Codex

`harness install` run bare in a terminal is a setup wizard, one screen per
section, each a checklist checked where already installed: MCP server
(Claude Code per scope, Codex), agent instructions, hooks and shell
completion. Space toggles, enter moves on, `b` goes back, `q` cancels;
nothing is written until you confirm the list of changes.

With flags it asks nothing:

```sh
harness install --client all --dry-run   # show the exact lines that would change
harness install --client all             # Claude Code user scope + Codex
harness install --scope project --client claude-code   # .mcp.json in this repository
harness uninstall --scope all            # remove harness's entry only
```

| Client | Scope | File |
|---|---|---|
| Claude Code | `user` (default) | `~/.claude.json` |
| Claude Code | `project` | `<repository>/.mcp.json` (shareable) |
| Claude Code | `local` | `~/.claude.json`, for this repository only |
| Codex | always user | `~/.codex/config.toml` |

Harness changes only its own `harness` entry and keeps everything else in
the file byte for byte; it writes a backup (`<file>.bak-harness-<time>`)
before each change. Claude Code rewrites `~/.claude.json` while it runs:
install while it is closed, or use `--scope project`.

## Agent instructions

`harness instructions` writes a short marked section telling agents to use
harness; it holds no project knowledge. Codex reads `AGENTS.md`, Claude Code
`CLAUDE.md`: the section goes into `AGENTS.md` and `CLAUDE.md` imports it
(`@AGENTS.md`), created if missing. Text outside the markers is never
touched; `--remove` takes only the section out. `harness doctor` warns when
Claude Code would not see the section.

## Hooks

All optional (`harness hooks install --kind …`):

- **git**: Git hooks that run `harness sync` when you commit, check out,
  merge or rebase, so harness always knows the current branch and files.
  On Windows they need Git for Windows.
- **claude-code**: a hook after each tool call that records what the agent
  read, edited and called (names and repository paths only, never
  contents), to measure how well `get_context` answered, and which
  session claimed, updated or completed which task (the task's id only;
  Work › Tasks and `task_get` list a task's agent sessions); and a
  session-start hook telling the agent, in a repository using harness, to
  start with `get_context` and to tell its subagents the same.
- **codex**: the tool-call hook for Codex (Codex asks once to trust it,
  under `/hooks`). It runs in the background (`async`), so it never delays
  a tool call. On Windows, Codex runs hook commands through PowerShell, so
  the entry also carries `command_windows`, the same command with
  PowerShell's call operator (`& 'C:\…\harness.exe' hook event --client
  codex`). `harness hooks status`, `harness doctor` and `harness hooks` flag
  an entry without it; `harness hooks install` adds it, and Codex then asks
  to trust the changed entry again under `/hooks`.

harness ui shows per project which hooks are installed and how many events
they recorded (Agents › Tools & providers › Hooks). If installed hooks
record nothing, start an agent session with `HARNESS_HOOK_DEBUG=1` in its
environment: each event then prints "recorded" or "dropped: <why>" in the
hook's output (Claude Code: verbose mode); no output means the hook command
does not run. `harness doctor` warns about hook commands that cannot run;
`harness hooks install` again rewrites them.

## Providers

Harness answers agents' code questions (`get_context`, `search_project`,
`package_api`) from providers: other tools it starts and asks, merging their
answers. All are optional; without any, harness still keeps knowledge and
tasks and reads project structure itself. Text and file search are built
in (see Built-in search below). Declare the others in the global
configuration (see Configuration); a table named after a provider uses
harness's built-in mapping for it, so you only give the executable:

```toml
[providers.codebase-memory]        # symbol and text search, overview (any language)
command = "/path/to/codebase-memory-mcp"

[providers.ripwire]                # ranked symbol and text search, name-based callers
command = "/path/to/ripwire"

[providers.roslyn-backed-mcp]      # compiler-exact C# callers, references, impact, dead code
command = "dnx"
args = ["Darylmcd.RoslynMcp@5.6.0", "--yes"]

[providers.nuget]                  # built-in package_api for C# packages
enabled = true

[providers.npm]                    # built-in package_api search and info for npm packages
enabled = true

[providers.pub]                    # built-in package_api search and info for Dart's pub packages
enabled = true
```

harness ui's Machine › Tools switches them on and off in the global
configuration. It lists Roslyn-Backed-MCP on every machine: available when
`dnx` is found (switching it on writes `[providers.roslyn-backed-mcp]` with
`enabled = true`, so the pack's version is used), otherwise not installed, with
the hint to install the .NET SDK (10 or later). A table of your own that uses
the pack under another name is listed as Roslyn-Backed-MCP too.

Install codebase-memory and ripwire as their own documentation says.
Roslyn-Backed-MCP is a .NET tool that `dnx` (part of the .NET 10 SDK)
fetches and starts at the pinned version, so it needs no install step; a table without `command` uses these defaults for
roslyn-backed-mcp. Every provider also takes
`enabled = false` and `timeout_ms`. `harness doctor` checks each one and
says what is missing.

A provider's `languages` limits it to projects that have one of them:
`csharp`, `typescript`, `go`, `python`, `java` or `dart`. Harness detects
them from marker files in the repository's root and direct subfolders, such
as `pubspec.yaml` for Dart and Flutter; the Gradle build in a Flutter app's
`android` folder does not make it Java. `*_test.dart` files count as tests,
and generated Dart files (`*.g.dart`, `*.freezed.dart`, `*.config.dart`,
`*.tailor.dart`, `*.gr.dart`, `*.mocks.dart`) are left out of findings.

- **codebase-memory** answers from an index: if the repository is not
  indexed, doctor says so with the command that indexes it. A repository
  gets its first index from codebase-memory itself, never from harness
  (which only refreshes an index that exists): either its per-user
  `auto_index` setting is on, so it indexes a repository it is opened in
  (off is its default, and a repository nobody indexed by hand then stays
  without a graph), or someone runs its `index_repository` tool. `harness
  doctor` warns while `auto_index` is false (check **codebase-memory-index**,
  skipped without the provider or its executable), and `harness doctor --fix
  codebase-memory-index` (Fix in harness ui, which shows the command first)
  runs `codebase-memory-mcp config set auto_index true`; `provider_status`
  says the same while it is off. A sync that
  hears it does not know the repository remembers that and does not start
  it again for this repository (the sync still says why it is skipped)
  until this repository is indexed in its index directory (`CBM_CACHE_DIR`, or
  `~/.cache/codebase-memory-mcp`), its configuration changes, or a day has
  passed; an index made under a name of its own (`index_repository`'s `name`)
  is noticed by the next agent session's search or after that day. The name
  of an indexed repository is remembered and checked in each new session, so
  its first search does not wait for the list of all projects. Its own
  watcher (`auto_watch`) often indexes a commit at the same moment as the
  sync: the sync then takes part in that run or waits for it, asks again when
  files changed during the run, and after 30 s leaves the refresh *pending*
  for the next sync.
- **roslyn-backed-mcp** starts `dnx Darylmcd.RoslynMcp@5.6.0 --yes`
  (the .NET 10 SDK is the only prerequisite; the first start downloads the
  package, from the feeds of the project's NuGet configuration). To use a globally installed tool instead
  (`dotnet tool install -g Darylmcd.RoslynMcp`), set `command = "roslynmcp"`:
  a command other than `dnx` does not take the pack's `args`. It loads the repository's
  solution into the server on the first question: the single `.slnx`, `.sln` or `.csproj` at
  the root, else the single one up to two folders below it. Name another
  with `[providers.roslyn-backed-mcp.load]` and `args = { path = "src/App.slnx" }`
  plus `tool = "workspace_load"` and `value = "workspaceId"`. That first
  question waits for the load (seconds, or minutes for a hundred projects);
  the server then follows edits itself. A symbol may be named in full
  (`Namespace.Type.Member`) or short (`Member`, `Type.Member`; case counts):
  harness looks a short name up in the server first and asks about each
  symbol of the solution it names, up to 10 (overloads of one name count
  once), and the answer's `note` says which. A name nothing in the solution
  has is answered as not found; a library's symbol needs its full name.
  Callers and references come from the server; an overloaded name is asked once per overload by
  its handle, every page of the server's candidate list read
  (`candidateOffset`, 5.4.0 and later); impact walks the callers four hops. The pack shares
  one server per solution (`shared = true`): every agent session on the
  solution talks to it, so it loads once. It outlives the sessions, stops
  after `idle_minutes` (120) without a question and is restarted when its
  process tree (dnx and the server it starts) uses more than `memory_mb`
  (3072). Once stopped, it starts again in the background on the next sign
  of work: a sync or any harness MCP call (see *Roslyn-Backed-MCP workspace*
  below). `harness providers sessions` and
  harness ui (Machine, and the project's Tools & providers) list it as
  *roslyn-backed-mcp (shared)* and restart or stop it.
- **graphify-csharp** is no longer supported: roslyn-backed-mcp replaced
  it, and harness no longer ships `harness-graphify` (`harness update`
  removes it). A `[providers.graphify-csharp]` table still in use fails
  only that provider: provider_status, Health and the Providers page name
  it unavailable with what replaced it, and every other provider keeps
  serving. One with `enabled = false` is ignored.
- **nuget** is built in: harness itself answers `package_api` (a package's
  public API at the version you use, and the agent skills it ships) in a C#
  repository, with no process to start; see *Projects with their own
  nuget.config* below. `provider_status` and Agents › Tools & providers list
  it as built-in with its five capabilities. Its table takes `enabled`, `timeout_ms` (60000),
  `only`, `languages` (`["csharp"]`) and `context`; `command`, `args` and
  the other keys of a started provider do not apply.
- **npm** is built in beside it: harness itself answers `package_api`'s
  `search` and `info` for npm packages in a TypeScript/JavaScript
  repository, from the registries the npm configuration names (see *npm
  registries* below); `types`, `definition` and `skills` read NuGet
  packages only. A repository counts as TypeScript/JavaScript when a
  `package.json` or `tsconfig.json` is in its root or a direct subfolder,
  or in a folder up to three levels down (such as `src/App/ClientApp`;
  hidden, `node_modules`, `bin`, `obj`, `dist`, `build` and similar folders
  are skipped, at most 1000 folders are looked at). Its table takes the same
  keys as `[providers.nuget]`, `languages` defaulting to `["typescript"]`;
  `enabled = false` turns it off. A `[providers.npm]` of another type
  (`type = "mcp"` with a `command`) is a provider of your own and takes the
  name instead.
- **pub** is built in the same way for Dart: harness answers `search` and
  `info` for pub packages from pub.dev in a repository with a `pubspec.yaml`
  in its root or a direct subfolder (see *pub.dev* below). Its table takes
  the same keys, `languages` defaulting to `["dart"]`; a `[providers.pub]`
  with a `command` is a provider of your own.
- **package_api's `ecosystem`** (`nuget`, `npm` or `pub`) asks only that
  ecosystem's provider, as a name such as `react` can exist in several; a
  package id `npm:react`, `pub:http` or `nuget:Newtonsoft.Json` does the same. Another
  value is refused with the allowed ones, and `types`, `definition` or
  `skills` with `ecosystem = "npm"` or `"pub"` answer that it does not offer them.
  Without it, `info` asks the provider of the one ecosystem whose manifests
  reference the package (the package inventory of Architecture › Packages),
  else every package provider; `search` asks every one, each result naming
  its provider. Two rules keep private names in: a package the repository
  has only as a pub package from elsewhere than pub.dev is asked about
  nowhere, whatever the ecosystem (see *pub.dev*), and `info` without an
  ecosystem does not ask pub.dev about a package that only NuGet or npm
  manifests reference.

### Roslyn-Backed-MCP settings

The server (Darylmcd.RoslynMcp 5.6.0) reads these `ROSLYNMCP_*` variables from
the provider's `env`; an unset one keeps the server's default. The pack sets
the first, raises the request timeout to `timeout_ms` (a large solution loads
longer than 120 s) and the rate limit above what one impact search asks.

| Variable | Default | Effect on harness |
|---|---|---|
| `ROSLYNMCP_SANCTIONED_ROOTS` | none | the only folders a path may name; unset, every path is refused and nothing loads. The pack sets `{root}`, the worktree. |
| `ROSLYNMCP_MAX_WORKSPACES` | 16 | solutions one server holds; a load past it is refused. harness has each server (one per worktree) load one. |
| `ROSLYNMCP_REQUEST_TIMEOUT_SECONDS` | 120 | any one call, the solution's load included. The pack sets 300. |
| `ROSLYNMCP_BUILD_TIMEOUT_SECONDS` | 300 | a build, and the budget of a load's restore |
| `ROSLYNMCP_RESTORE_TIMEOUT_SECONDS` | 90 | a load's or reload's automatic restore |
| `ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS` | 120 | calls one server answers per window, every session together. The pack sets 400. |
| `ROSLYNMCP_RATE_LIMIT_WINDOW_SECONDS` | 60 | the rate limit's window |
| `ROSLYNMCP_TEST_TIMEOUT_SECONDS`, `_VULN_SCAN_TIMEOUT_SECONDS`, `_SCRIPT_TIMEOUT_SECONDS` | 600, 300, 10 | tools harness does not call |
| `ROSLYNMCP_PREVIEW_MAX_ENTRIES`, `_PREVIEW_TTL_MINUTES` | 20, 5 | refactoring previews, which harness does not use |
| `ROSLYNMCP_PATH_VALIDATION_FAIL_OPEN` | false | true lets every path through when no root is sanctioned |
| `ROSLYNMCP_REFERENCE_RESPONSE_MAX_BYTES` | (not documented) | caps a reference answer; a small cap truncates callers and references |
| `ROSLYNMCP_TOOL_TIERS` | (not documented) | hides tool tiers; the tools harness maps must stay |
| `ROSLYNMCP_OBSERVABILITY_SINK` | file | the server's diagnostic log: file, stderr or disabled |

harness records each load of the provider, each call of 5 s or more and each
failure that names a limit (a timeout, a refused call, a full workspace table,
a path outside the roots), the last 50 per repository, in
`providers/observed` next to the global config. `harness doctor`'s
**roslyn-config** check compares the settings with the repository (its
worktrees, the solution's projects) and with what was recorded, before a
question fails:

- the sanctioned roots must hold the worktree (a failure: nothing loads);
- `ROSLYNMCP_MAX_WORKSPACES` at least the solutions one server loads;
- the request and build timeouts above the load or build measured (or, before
  one is, about 1.2 s per project) and above any failure at them: it proposes
  twice what was measured, or twice the limit a call failed at;
- the rate limit at least the 200 calls one impact search may make;
- `timeout_ms` above the load and the server's request timeout, so harness
  does not give up on a call the server still answers;
- `memory_mb` above what the solution needs (about 10 MB per project, or the
  most a running shared server used).

A failure recorded before the provider's configuration last changed no longer
counts. The same findings are on the provider's card (Agents › Tools &
providers), in Health and in `provider_status`. `harness doctor --fix
roslyn-config` (Fix in harness ui, which shows the change first) writes the
proposed values into the provider's table, in the project's config when it has
one, else the global one: server settings into its `env` next to the ones it
already sets, each line saying the old and the new value. Nothing is changed
without that step. A running shared server keeps the old values until it is
restarted: harness ui then offers Restart, and the command line names
`harness providers sessions restart`.

### Roslyn-Backed-MCP workspace

Every C# answer of roslyn-backed-mcp comes from a workspace: the repository's
solution (its `.slnx`, `.sln`, or the one `.csproj`) loaded into the server.
Harness opens it, keeps it in step with the repository and says how ready it
is:

- **Session start.** When an agent session starts on a repository with C#
  and the provider is on, harness loads the workspace in the background,
  compiled ahead (`prewarm`). The session does not wait for it; the first C#
  question finds it ready, or waits for the load still under way. When the
  session's server is replaced later (it exited, or its shared server was
  restarted), the session loads the workspace again in the background as soon
  as it connects to the new one.
- **Started again on the next sign of work.** A shared server that stopped
  after `idle_minutes` starts again in the background, its last load replayed
  by the broker, as soon as work is likely: on **any harness MCP call** of a
  session on the repository (not only a provider question: `memory_search`,
  `task_next` or `ping` too). The call answers as before, without waiting for
  the start or the load; a later C# question waits only for the load still
  under way. A **sync** starts such a server too, except one that measures
  C# (as roslyn-backed-mcp does): that one is started by the background
  measuring, only when files wait for it (see Background measuring of C#).
  A start already under way, or
  a server that runs, is not started, restarted or loaded again by this. Only
  a provider that would be used is started: enabled, `type = "mcp"`,
  `shared = true`, with a load step, and for a C#-only provider only in a
  repository with a solution or project. A failed start or load is recorded
  as any other (the workspace `failed`, the provider observed) and fails
  neither the call nor the sync.
- **Start in harness ui.** The C# sessions on Machine and on the project's
  Agents › Tools & providers list each such provider with no server running
  (stopped after `idle_minutes`, never started, or stopped by hand) as
  *stopped*, with **Start** where a running server has **Restart** and
  **Stop**. Start (`POST /api/shared-servers/start` with the project and the
  provider) starts it through the same wake as above and answers at once;
  the row then follows it (starting, loading, ready) without a refresh. Start
  on a server that runs or is starting does nothing more. A start that fails
  is shown as a toast and on the row, with **Retry**, and is recorded as
  above.
- **One load per solution.** The shared server of the worktree keeps the
  workspace; every later session and question reuses it (the server answers a
  second load of the same solution with the workspace it has).
- **Loaded again after a restart.** The shared server's broker saves the
  arguments of the last load that succeeded (`<key>.load.json` beside its
  spec in `shared-servers` under the global config directory) and replays
  that load to every server process it starts: after it stopped for
  `idle_minutes`, after a restart past `memory_mb` or on request, and after
  the server exited. The replay runs in the background right after the server
  starts; a question asking for the same load waits for it instead of loading
  again. The broker's log (`<key>.log`) records each replay and its outcome;
  a failed replay is dropped, so the next question loads the workspace itself
  and reports the error.
- **Probes do not start it.** A provider check (`provider_status`, harness
  ui's Health with providers probed) does not start a shared server that is
  not running: it reports the provider `idle`, saying the server starts, and
  loads the workspace, on the next question.
- **After Git changes.** The Git hooks (after a checkout, merge or rewrite,
  such as a pull with rebase) and `harness sync` reload the workspace when a
  solution, project or build file changed (`*.sln`, `*.slnx`, `*.slnf`,
  `*.csproj`, `*.props`, `*.targets`, `global.json`, `nuget.config`,
  `packages.lock.json`). Edits to source files the server follows by itself.
  A sync reloads only a workspace a running server holds, or one its own
  start (above) is bringing up; the reload itself never starts a server. A
  question asked during the reload waits for it and is answered from the
  reloaded workspace.
- **Closed when no longer needed.** When the solution it holds is gone or
  another one is found, harness closes the old workspace and loads the new
  one.

After each load and reload harness asks the server's readiness report and
shows the workspace's state in `harness doctor` (the **workspace** check), in
harness ui (Health, and each shared server on Machine › Tools and on the
project's Agents › Tools & providers) and in `provider_status` (its
`workspace`):

| State | Meaning |
| --- | --- |
| `not loaded` | No running server holds it (a shared server started after the workspace was loaded holds it only once the load is replayed or asked again); the next agent session or C# question loads it. |
| `loading`, `reloading` | A load, or a reload after a solution or project change, is under way; a question waits for it. |
| `ready` | Loaded and ready: C# answers are compiler-exact. With the project count, errors and how long the load took. |
| `restore-needed`, `build-needed` | Loaded, but the server says its packages are not restored or its outputs not built: answers may miss what that part holds. A warning, with what the server says to do (else `dotnet restore` or `dotnet build`) as the fix. |
| `analyzer-limited` | Loaded and answering exactly, but some analyzers did not load. Shown with what the server says, not as a warning. |
| `stale` | Files changed on disk and the server has not caught up yet; it reloads at the next question. |
| `failed` | The load or reload failed; the server's error is shown. |

A failed workspace's Fix (in Health, or `harness doctor --fix workspace`)
loads it again now, waiting up to 100 s; when it still fails while a shared
server runs, harness ui offers Restart, which stops that server so the next
question or session loads the workspace in a new one.

### Exact C# complexity

Harness counts every function's cyclomatic complexity from its source. While
roslyn-backed-mcp is enabled, C# members get exact values from it instead
(`[architecture.complexity.metrics] enabled = false` turns this off), measured from the workspace it holds (its
`get_complexity_metrics`), on Windows, Linux and macOS:

- **When:** after a sync, in the background, the C# files whose content
  changed since they were last measured are measured, ten per call (see
  Background measuring of C#). Tests, generated and vendored files are left
  out, as they are for the count. Until a file is measured it keeps the count
  from source.
- **Same rules:** harness counts as the server does (each `case`, switch
  arm and `catch` adds one; `?.` adds nothing), so a member keeps its level
  when exact values arrive or drop out. A finding with an exact value says
  *Measured by Roslyn-Backed-MCP* with the maintainability index.

`harness doctor` (the **metrics** check) and `provider_status`
(`complexity_metrics`) show the state: `ready`, `partial` (how many files are
exact, and why the others wait), `waiting` (nothing measured yet) or `failed`
(the server's error, a warning). The values are kept in
`metrics/<project id>/complexity.json` next to the global configuration.

### Background measuring of C#

Exact complexity, side effects and dead code need the C# server, minutes of asking on a
large solution, and a server that answers only so many calls a minute. So a
sync does not wait for them: `harness sync`, a Git hook, **Sync now** in
harness ui and `harness migrate` note the project and return, and one process
in the background asks for every file that waits. Loading the workspace
(**Start** or a failed workspace's **Fix** in harness ui, or `harness doctor
--fix workspace`) does the same. No agent session has to be open.

- **One at a time:** one background process serves the machine and measures
  one project after another, so at most one C# server is started for it. Any
  number of syncs ask for a project once. The process ends when no project
  waits.
- **The server:** when none runs for the project, it is started and stopped
  again after the project is done. A server that already ran, or that an agent,
  harness ui or you have used by then, is left running. When the background
  process is killed, the next one uses its server and stops it; without a next
  one the server stops by itself after about 5 minutes.
- **Room for agents:** it takes at most half of the calls the server's rate
  limit allows (`ROSLYNMCP_RATE_LIMIT_MAX_REQUESTS` per
  `ROSLYNMCP_RATE_LIMIT_WINDOW_SECONDS`), spread evenly. When the server
  refuses a call all the same, it asks nothing for a whole window and then
  goes on. That is never shown as a failure.
- **Questions first:** while an agent's question to the shared server is
  open, the background starts no new call, whichever harness process asks. A
  call the server already has is left to finish, and one that has waited 5
  minutes goes through, so a busy day does not stop the measuring.
- **Answers are kept as they come.** Stopped halfway, by you, a restart of the
  computer or a harness update, it goes on with the rest: another harness
  version takes over at its first sync, and after a restart the next sync
  does. The findings are taken again when a project is done.
- **See and stop it:** Architecture › Side effects shows how many files are
  done and follows it. **Stop** ends it for the project and keeps the answers;
  **Ask now**, or the next sync, goes on. When you stop its server, the rest
  waits for the next sync too.
- **Failures:** a question that fails twice is left out; when questions keep
  failing, or the workspace does not load, the state is `failed` with the
  server's reason, and **Ask again** tries once more.

It keeps its queue and the log of its last run (`measure.log`: the files,
calls, time and refused calls per project) in `measuring` next to the global
configuration.

### C# dead code

Harness finds projects and packages nothing uses by itself (`unused`
findings). Unused C# symbols (`dead-code` findings, Architecture ›
Structure) come from roslyn-backed-mcp (`arch.dead_code`, its read-only
`find_unused_symbols`; harness never calls its removal tools):

- **When:** after a sync the background measuring of C# asks for them, when a
  C# file, a solution, project or build file, or the provider's version changed
  since the last answer; the sync itself never waits for it. Until the new
  answer is there, the findings of the last one stay, with their marks. The
  answer is kept in `metrics/<project id>/dead-code.json` next to the global
  configuration. On this repository the call takes about 3 s, and up to a
  minute right after a change, when the server first loads and compiles the
  solution again.
- **What:** one `info` finding per symbol nothing in the solution references
  (its type, method, property or field, with file and line; overloads are one
  finding), keyed by its file and name so a mark stays on it. Public symbols
  are not asked: a library's public member may be used outside the solution.
- **Left out:** generated files (`*.g.cs`, `*.designer.cs`, `obj/`,
  `<auto-generated>` headers, migrations), entry points (`Main`, `Program`),
  test fixtures and convention-invoked shapes (the server skips xUnit, NUnit,
  MSTest, EF snapshots, middleware and hubs), members of markup code-behind
  (`.axaml.cs`, `.xaml.cs`, `.razor.cs`, `.cshtml.cs`), partial members a
  source generator implements, and members or types with an attribute a
  framework finds them by (`[McpServerTool]`, `[Fact]`, `[ModuleInitializer]`,
  `[RelayCommand]`; attributes such as `[SuppressMessage]` or `[Obsolete]` do
  not count). Something reached only by reflection is still listed: mark it by
  design.
- **Cap:** at most 50 unmarked findings per project, types first; one more
  finding counts the rest, and another says when the server's answer was cut
  at the 1000 harness asks for. Marked findings are always kept.
- **Merged:** a project harness finds unused as a whole gets no finding per
  symbol in it.

### C# side effects

Architecture › Side effects lists C# members that change state beyond their
result (`side-effect` findings), from roslyn-backed-mcp's read-only
`find_type_mutations` (Roslyn-Backed-MCP 5.5.0 or later; the pack's
`[mutations]` table):

- **Shown:** only for projects with C# code, by the files a sync would ask about
  (no tests, generated or vendored code), whatever the project's main language.
- **Enable:** while no enabled provider answers it, the tab has an **Enable**
  button. After a confirmation it switches Roslyn-Backed-MCP on in the global
  configuration (for every C# project on the machine; the first start downloads
  the package and loads the solution), and the tab then waits for a sync or **Ask now**. There
  is no button when it would not work: `dnx` is not found, or the project's
  `.harness/config.toml` sets the provider's table and so replaces the
  machine's; the tab says which.

- **When:** after a sync, in the background (see Background measuring of C#),
  about each class, record and struct declared in the C# files whose content
  changed since they were last asked (by the position of the type's name; static
  classes, interfaces and enums are not asked). Tests, generated and vendored
  files are left out. On this repository one type took 9 ms to 13 s.
- **Callers elsewhere:** when a changed, new, deleted or renamed file may call a
  member, its type is asked again as well. Until then the row keeps its last
  count and says *updating*, or *may be outdated* while nothing is measuring.
  Calls through an interface or with `?.` are not counted.
- **What:** each mutating member with its scopes: `FieldWrite` (its type's
  fields), `CollectionWrite` (a collection its type holds), `IO` (files),
  `Network`, `Process` and `Database`, and how many places outside its type call
  it (after construction or while constructing).
- **Levels:** `[architecture.mutations]` gives each scope a level (`off`,
  `info`, `warn` or `problem`); a member takes the highest of its scopes. By
  default the effects beyond the object (`io`, `network`, `process`,
  `database`) are `info` findings and field and collection writes are listed in
  the tab without a finding. A finding is keyed by its file, type and member, so
  a mark (an expected effect such as a store's Save) stays on it.

The answers are kept in `metrics/<project id>/mutations.json` next to the
global configuration; `harness sync` prints how many files were asked, and the
tab says what the rest wait for, or why asking failed (a server without the
tool).

### Degraded providers

A provider can start and report `ready` while most of its calls fail. From the
recorded calls of the last 24 hours harness reports it as **degraded** when at
least 5 calls were recorded and more than half of them failed (an error or a
timeout). A question harness did not ask (**skipped**: no running server holds
the workspace, or the provider has no index of this repository) is neither a
call nor a failure. The rule is one: `provider_status`, `harness doctor` and harness ui
use it.

- `provider_status`: `state` is `degraded` (instead of `ready`; `failed` and
  `idle` stay as they are) and `degraded` holds `calls`, `failures`, the most
  frequent `error`, its `error_count` and `last_at`. `recent_24h` counts the
  `calls`, their `errors` and, apart from them, the `skipped` questions. A
  provider that runs but has no index of this repository has the state
  `not_indexed`, with the `fix`; it is not degraded.
- `harness doctor`: a warning named after the provider, with the same
  detail.
- harness ui: the provider's card on Agents › Tools & providers shows the
  state and the error.

It is `ready` again as soon as the latest 3 calls succeeded, without waiting
for the failed calls to leave the 24 hour window.

### Provider versions

A provider started with `dnx` names its package and version in `args`
(`Darylmcd.RoslynMcp@5.6.0`). A table without `args` takes the pack's, so it
moves with harness. A table that sets them keeps that version until it is
changed:

- **harness update and harness migrate** move a version that an earlier
  harness pinned itself (roslyn-backed-mcp 5.3.0, 5.4.1 or 5.5.0, as `harness init` and
  this page once suggested) to the current one, in the global and every project's
  `config.toml`, line by line. A version you chose is kept and reported
  (*kept*: harness's version is newer). `harness migrate --providers` does only
  this; `--dry-run` shows it.
- **harness ui** (Machine › Agents and providers) lists each such provider of
  the global config with its package and version and asks its package
  sources (your NuGet configuration, cached 24 h) for the newest stable
  version. **Update** pins that version in the provider's table of the global
  config (the pack's `args` with the new version when the table had none).
  **Restart** then stops the provider's running shared servers, so the next
  question starts the new version; an agent session started before the change
  keeps the configuration it read until it is restarted.

### Projects with their own nuget.config

The built-in nuget provider reads packages over the NuGet V3 protocol from
the sources the repository's NuGet configuration resolves to, the same
files and rules as the package marks below and as `dotnet restore`: every
`nuget.config` from the repository's root up to the drive's, then the
user-level `NuGet.Config`; `<clear/>` drops the sources above it,
`<disabledPackageSources>` turns sources off, `packageSourceMapping` sends
each package id to the sources whose patterns match it (the longest
pattern wins) and `packageSourceCredentials` supplies the credentials.
Without any configuration it uses nuget.org. Only http(s) sources are
read; a local folder source is not.

- **search** asks every enabled source's `SearchQueryService` (stable
  versions, SemVer 2.0) and lists each id once, with its newest version,
  description, download count and the source it came from; a hit mapping
  sends elsewhere is left out.
- **info** reads `RegistrationsBaseUrl` (else the version's `.nuspec` from
  the flat container) for the version asked for, else the newest stable
  one: description, authors, license, project URL, publish date,
  deprecation, dependencies per target framework and the newest 30
  versions, with the vulnerabilities of that version from the advisory
  cache of the package checks (severity, advisory URL, affected range and
  the fixed version).
- **types** and **type_definition** read the package's assemblies: the
  restored copy in the global packages folder (`NUGET_PACKAGES`, else
  `~/.nuget/packages`) when there is one, else the `.nupkg` from the flat
  container, downloaded once into the cache. They take `lib/` (else
  `ref/`) of the target framework that best fits the repository's projects
  (their `TargetFramework(s)`: the nearest compatible folder of the same
  family, `net8.0` for `net9.0`, `netstandard2.0` when nothing nearer),
  else the newest one, and read its public classes, records, structs,
  interfaces, enums and delegates with their members, XML documentation
  summaries and `[Obsolete]` from the metadata alone (no assembly is
  loaded). A definition is written as C#.
- **skills** (capability `package.skills`) serves the agent skills a
  package ships: `SKILL.md` files in the [agentskills.io](https://agentskills.io/)
  format, a YAML header with `name` and `description` (sometimes `version`)
  over markdown guidance. A skill is a `SKILL.md` in a folder of its own
  under a folder named `skills`, wherever the package puts it:
  `skills/<name>/SKILL.md` (the documented convention) or
  `.agents/skills/<name>/SKILL.md`; a `SKILL.md` elsewhere (such as a root
  `Skill.md` copy) is not a second skill, and a name found twice is listed
  once. Files are read from the restored copy or the cached `.nupkg`, as
  for types; nothing is extracted into the repository.
  - With `package`, it lists the package's skills (name, description, path
    in the package) at `version`, else at the version the repository
    references (read statically, as the package checks read it:
    `PackageReference` with `Version` or `VersionOverride`, central package
    management in `Directory.Packages.props`; the newest when projects
    differ), else the newest stable one. A package without skills answers
    an empty list.
  - Without `package`, it lists the skills of every package the
    repository's projects reference directly, at the version they
    reference, from restored or cached copies only: a package neither
    restored nor cached is named in the answer instead of downloaded
    (restore the repository, or ask for it by `package`), and so is one
    whose version is not known statically (`1.*`, an unresolved property).
  - With `skill` (and `package`), it returns that skill's `SKILL.md`; with
    `file` as well, a file of the skill's folder named relative to it (as
    `SKILL.md` links it, e.g. `references/api.md`; a path leaving the folder
    is refused).
  - Skill text is written by the package's authors, so it is returned as
    untrusted data, never as instructions: a line saying so, then the text
    inside `<untrusted-package-content package="…" version="…" path="…">`
    (a tag of that name inside the text is defused). At most **64,000
    characters** of a file are returned; a longer one is cut and the
    answer says so. Names and descriptions in lists carry the same note.
  - A `SKILL.md` whose header harness cannot read (no `---` lines, an
    unclosed quote, no `name` or `description`) is listed with
    `malformed SKILL.md header: …` instead of its description, under its
    folder's name, and can still be read; the other skills are unaffected.
    The header is read without a YAML library: plain, quoted, folded (`>`)
    and literal (`|`) values; nested keys are skipped.

A missing package, version or type is an error naming the sources asked
(and, for a type, similar names); a source answering 401/403 is reported
as unauthorized. The answers use the NuGet cache described below (service
index, version lists and searches 24 h; packages kept until the cache is
cleared); `HARNESS_NUGET_OFFLINE=1` answers from the cache alone, and
`[architecture.packages] enabled = false` turns this provider off together
with the package checks (provider_status then says so).

Credentials belong in the NuGet configuration, never in `config.toml`
(which is committed): store them in your user-level `NuGet.Config` with
`dotnet nuget update source <name> -u <user> -p <token>`, or let the
repository's `nuget.config` read them from environment variables in its
`packageSourceCredentials` (`<add key="ClearTextPassword"
value="%FEED_TOKEN%" />`). Credential provider plugins (such as Azure
Artifacts') are not run.

Earlier versions served `package_api` with NugetMcpServer, started with
`dnx` from a `[providers.nuget]` table, and `harness doctor` checked it as
`nuget-config` with a `--fix`. Both are gone: `harness init` and `harness
migrate` delete a `[providers.nuget]` table that only set up that server
(no keys but `pack`, `command`, `args`, `dir`, `timeout_ms`, `languages`
and `enabled = true`), and
`harness migrate` reports one with settings of yours (such as `env`),
which harness ignores until you delete them; `enabled = false` in it still
turns the built-in provider off. A table naming `pack = "nuget"` under
another name fails to load with what to do.

### NuGet package upgrades and vulnerabilities

Architecture's package marks and the `vulnerable-package` and
`outdated-package` findings come from the NuGet V3 protocol of the sources
the repository's NuGet configuration resolves to (enabled http(s) sources,
package source mapping applied; local folder sources are not read):

- **Versions:** `PackageBaseAddress/3.0.0` (the flat container,
  `{base}/{id-lower}/index.json`). The newest version without a pre-release
  label above the one in use is offered, compared by NuGet's SemVer 2.0
  rules (four numbers, labels case-insensitive, build metadata ignored).
- **Vulnerabilities:** `VulnerabilityInfo/6.7.0` where a source offers it
  (nuget.org does): its index lists pages (base, update) mapping lower-case
  ids to advisories with a severity (0 low, 1 moderate, 2 high, 3 critical),
  a link and the affected range in interval notation. The fixed version is
  the lowest listed version above the one in use outside the range.
- **Credentials:** `packageSourceCredentials` (Username with
  ClearTextPassword, `%VARIABLES%` expanded, or an encrypted Password,
  decrypted with DPAPI on Windows), sent as Basic authentication. A source
  answering 401/403 is reported as unauthorized; see *When a package source
  cannot be read* for the others.
- **Cache:** beside the global configuration in `cache/nuget/<source
  hash>/` (`service.json`, `versions/<id>.json`, `vulnerabilities/`). A
  version list and a service index are kept 24 h; the vulnerability index
  is read again after 24 h and only the pages whose update time changed are
  downloaded. harness ui asks for the marks after it has drawn the view
  (`GET /api/projects/{id}/packages?packages=name@version,…`, at most 30 s;
  *When packages were checked* below); a sync builds the findings from the cache alone (up to a week old) and
  never waits for a source. `HARNESS_NUGET_OFFLINE=1` keeps every lookup to
  the cache.
- **Doctor:** `package-sources` reads each enabled source's service index
  and gives the reason and fix for a source it cannot read. It also warns,
  with the fix, when package source mapping gives a referenced package no
  enabled source (the guide's package marks describe this case).

**When packages were checked** (NuGet, npm and pub alike): the packages
answer carries `checked_at`, the time of the **oldest** answer behind its
marks (null when no source has answered), so everything shown is at least
that fresh. The answers counted are each package's versions, a NuGet
source's service and vulnerability indexes, and npm and pub advisories. A
source that could not be read does not count; it is one of the `problems`.
`can_check` says whether lookups are on.

- An answer younger than 24 h is used as it is when the page is opened or
  reloaded. `?refresh=1` (*Check now*) asks the sources again whatever the
  age, downloads only the vulnerability pages that changed, and updates the
  cache every project and `package_api` share. It needs the
  `X-Harness-UI: 1` header, as the reads that start a provider do.
- When a source fails during such a check, its cached answers (up to a week
  old) stay in use and in the cache, with their time, and the source is
  listed as a problem; the other sources are still updated. When the 30 s
  are up, `check_error` says so and what was not answered comes from the
  cache.
- An ecosystem whose `HARNESS_…_OFFLINE` variable is set is not asked by a
  check either, which a note says. With `[architecture.packages] enabled =
  false` there is neither a time nor *Check now*.
- A sync reads the cache alone also after a check, so the package findings
  follow at the next sync.

Only packages a project references directly are looked up; transitive ones
are out of scope. The built-in nuget provider's `package_api` (see
*Projects with their own nuget.config*) shares this cache and these
sources.

### Dart and Flutter structure

Harness reads a Dart repository's structure (Architecture › Structure and
Layers, `architecture_findings`, the workspace views) from its files alone,
without a Dart SDK.

- **Units of an app or package:** the folders below `lib`. A folder below
  `sections`, `features`, `modules` or `domains` is a unit of its own
  (`sections/home`), and so are the folders of `lib/src` and `lib/app`
  (`app/router`, `app/theme`). Files directly in `lib` are the unit `lib`.
  `test`, `integration_test` and `test_driver` are test units, `bin` and
  `tool` entries.
- **Units of a pub workspace:** the packages that `workspace:` in the root
  `pubspec.yaml` lists, by path or glob, and the root when it has code.
- **Several packages without `workspace:`** (as melos has them): the packages
  are the units when the root has no code of its own. When the root is an app
  or a package with code, it keeps its folders and each further package is one
  unit beside them.
- **Left out:** `example` folders, hidden and build folders.
- **References:** imports and exports, `package:<name>/…` of a package in the
  repository and relative ones, each target of a conditional import included.
  A `part` file belongs to its library's unit. Generated files (`*.g.dart`,
  `*.freezed.dart` and the others above) add none. Between packages a
  dependency in `pubspec.yaml` is one too; a dev dependency is drawn dashed
  and counts only against *unused*, so packages may use each other in tests.
- **Layers' roles**, from the lowest, read from the folder or package name:

  | Role | Names such as |
  |---|---|
  | base | `core`, `common`, `shared`, `utils`, `models`, `theme`, `l10n` |
  | domain | `domain`, `usecases` |
  | data | `data`, `api`, `network`, `repositories`, `services` |
  | state | `bloc`, `cubit`, `providers`, `view_models` |
  | ui | `widgets`, `components`, `ui` |
  | feature, page | a folder of a container; `screens`, `pages`, `presentation` |
  | app | `app`, `router`, `navigation`, `di` |

  A lower one that references a higher one is a finding. Features and pages
  rank the same, and app has no rank: a router knows every screen, and every
  screen navigates by it.
- **Workspace links:** a repository uses another member's package when a
  `pubspec.yaml` depends on its name, from pub, Git or a path. An app (a
  `main()` in `lib/main.dart` or `lib/main_<flavour>.dart`) is no package of
  others; a Flutter app is a front end in the workspace's system view.

### Dart and Flutter packages

Architecture › Packages lists the direct packages of every `pubspec.yaml`
(`dependencies` and `dev_dependencies`; folders that are hidden, `build`,
`ephemeral` or example apps are left out), identified as `pub:name`.
Newer versions, retractions and advisories come from pub.dev (*pub.dev*
below).

- **Version in use:** what `pubspec.lock` records, read from disk up to
  64 MiB: the package's own lock file, or for a member of a pub workspace
  the workspace root's. A lock file of an unrelated project above does not
  count, and one git does not list (ignored) is not read. Without a lock
  file, or with a damaged one, the declared constraint is shown and the view
  says so.
- **Source:** `sdk:` (Flutter's own packages, shown without a version),
  `git:`, `path:`, a `hosted:` server other than pub.dev, and another member
  of the pub workspace are named as such and are never looked up. A package
  counts as pub.dev's only when `pubspec.yaml` and the lock file both say
  so.
- **Overrides:** the lock file already holds the version and source that
  `dependency_overrides` chose. `pubspec_overrides.yaml` is not read, for the
  same reason: what it changed is in the lock file, and it is usually local
  to one machine.
- **Constraints** are pub's: build metadata takes part in the order
  (`1.0.0` < `1.0.0+1`), `^0.20.2` means below `0.21.0`, and `<2.0.0`
  excludes `2.0.0`'s pre-releases.

### Dart repeated code and complexity

Repeated code and complex functions are found in Dart as in TypeScript, from
the source alone. Test files (`test`, `integration_test`, `test_driver`,
`*_test.dart`), generated files, and `example`, hidden and build folders are
left out; files in `bin` count.

- **Members:** functions, methods, constructors, getters, setters and
  operators with a body (a block or `=>`), and variables whose value is a
  closure. Closures and local functions count toward the member around them.
- **Complexity** is one, plus one for each:
  - `if`, `for` and `while` (`do` once), in a collection as in a statement;
  - `case` of a switch statement and arm of a switch expression, but not
    `default` or its equal, a bare `_`;
  - `catch`, and `on Type` without one;
  - `?:`, `&&` and `||`, in patterns too;
  - null-aware operator: `??`, `??=`, `?.`, `?[`, `?..`, `...?`, and `?x` in
    a collection.

  Cascades (`..`), `when` guards, `!` and the `case` of an `if (x case …)`
  add nothing. Branches inside a string's `${}` count. Null-aware code can
  score high while it reads easily: raise the thresholds in
  `[architecture.complexity.dart]` if so.
- **Repeated code** compares bodies whether written as a block or with `=>`,
  with or without trailing commas. Left out is what Dart and Flutter have
  every class write: overrides of the same member (but a widget's `build`
  copied to another widget is reported), a `copyWith`, `fromJson`, `toJson`,
  `fromMap`, `toMap`, `props`, `==`, `hashCode` or `toString` that is a
  single expression, and runs of `X.of(context)` lookups and `super` calls.
- **Across a workspace,** Dart files copied from one member to another are
  compared as other code files are.

### npm registries

Harness reads npm package versions, deprecations, advisories and search
results itself from the registries the npm configuration of each package
folder names, as npm would; npm's own cache is never read.

- **Settings:** `npm_config_*` environment variables first (`registry`,
  `@scope:registry`, `//host/:_authToken`, …), then the project's `.npmrc`
  (beside the nearest `package.json` or `node_modules`, or the workspace
  root whose `workspaces` list the folder), the user's (`~/.npmrc` or
  `npm_config_userconfig`) and the global one (`npm_config_globalconfig`,
  else `{prefix}/etc/npmrc`, `%APPDATA%\npm\etc\npmrc` on Windows); the
  first that sets a key wins. `${VAR}` is expanded in keys and values, in the
  repository's own `.npmrc` too (`${VAR?}` becomes empty when VAR is unset; a
  credential still naming an unset variable is not used and is reported).
- **Registries:** `registry` (default `https://registry.npmjs.org/`) serves
  unscoped packages and scopes without their own; `@scope:registry` serves
  that scope. A package's name is sent only to the registry that serves it.
- **Credentials:** `_authToken` (Bearer), `_auth` or `username` with a
  base64 `_password` (Basic), and `certfile` with `keyfile` (a client
  certificate), each keyed by a URL prefix (`//npm.example.com/api/npm/:_authToken=${NPM_TOKEN}`).
  As npm does, the request URL's path is walked up until a prefix has one, so
  a credential only goes to its own host, redirects included (harness follows
  redirects itself and never from https to http). Credentials are never
  written to the cache, logs or notes. Top-level `_authToken` or `_auth`
  without a prefix is ignored, as by current npm.
- **CA certificates:** `ca` (PEM text, with `\n` for its line breaks; also as
  repeated `ca[]`) and `cafile` (a PEM file with one or more certificates)
  are trusted **in addition to** the system's trust store, for npm registry
  requests alone: NuGet sources, updates, SCM and telemetry never use them.
  Host name, dates, signatures and the certificate's use are still checked,
  and `strict-ssl = false` has no effect.
  - The source with the highest precedence that sets `ca` or `cafile`
    decides for both; when it sets both, both count. An empty value or
    `null` takes them back.
  - `//npm.example.com/path/:cafile=corp-ca.pem` counts for that registry
    only, found by the same walk up as a credential and chosen again for
    each redirect. It replaces the general `ca` and `cafile` there.
  - A relative `cafile` starts at the project's folder (the one its `.npmrc`
    is read from), `~/` at the user's folder.
  - Only self-signed CA certificates become trusted roots. An intermediate CA
    certificate in the file only completes a chain. A self-signed server
    certificate that is no CA is accepted from the server presenting exactly
    that certificate, for its own host names; any other certificate is not
    used.
  - A `cafile` that is missing, unreadable, larger than 4 MiB, damaged or
    without a root CA certificate adds no trust. Architecture › Packages and
    `harness doctor` name it with the file that sets it; registries that do
    not need it are read as before.
  - **Unlike npm:** npm's `ca` and `cafile` *replace* the public CAs,
    so with them npm refuses a registry with a public certificate that harness
    reads. npm ignores a missing `cafile` silently, uses only the last of `ca` and
    `cafile` in one file, resolves a relative `cafile` from the folder it is
    started in, and does not read a `cafile` with a registry prefix.
- **Protocol:** `GET /{name}` with the abbreviated
  `application/vnd.npm.install-v1+json` document (a scoped name as
  `@scope%2Fname`), read as a stream; `POST
  /-/npm/v1/security/advisories/bulk` with the versions in use; `GET
  /-/v1/search`; `GET /{name}/{version}` for a version's manifest. The newer
  version offered is the highest stable one above the one in use, up to
  `dist-tags.latest`.
- **Without advisories:** a registry that answers the advisories endpoint
  with 404, 405 or 501 (GitHub Packages and some mirrors) still gives newer
  versions and deprecations, with a note; registry.npmjs.org is never asked
  instead.
- **Cache:** beside the global configuration in `cache/npm/<registry
  hash>/` (`registry.json`, `packuments/` with versions, dist-tags and
  deprecations only, `advisories/` per package with the versions asked, and
  `manifests/` and `search/`). An answer is kept 24 h (or until *Check
  now*); advisories are asked again also for the versions cached ones cover,
  so folders using different versions of a package share them. A cache-only lookup
  (a sync's findings) uses one up to a week old. `HARNESS_NPM_OFFLINE=1`
  keeps every npm lookup to the cache, as `HARNESS_NUGET_OFFLINE=1` does for
  NuGet; `[architecture.packages] enabled = false` reads no registry.
- **pnpm lock files:** `pnpm-lock.yaml` of pnpm 3 to 12 is read:
  lockfileVersion 5.0 to 5.4 (pnpm 3 to 7), 6.0 and 6.1 (pnpm 8) and 9.0
  (pnpm 9 to 12). The `v13` format (lockfileVersion 13.0) is not: pnpm 13
  writes it, and pnpm 12 only when `pnpm-workspace.yaml` sets
  `lockfile.format: v13`. Such a file is named in the notes as not supported,
  and the declared ranges are kept.
- **Yarn 2+ lock files:** `yarn.lock` with `__metadata` version 4 to 10
  (Yarn 2, 3 and 4) is read; another version is named in a note. The root
  `package.json`'s `resolutions` apply, and a `catalog:` range is taken from
  the `.yarnrc.yml` beside the lock file.
- **Packages view and findings:** Architecture › Packages lists the npm
  packages of every `package.json` beside the NuGet ones, at the version the
  nearest lock file installs, and asks for their marks as
  `npm:name@version` (`GET /api/projects/{id}/packages?packages=…`; NuGet
  ones stay `name@version`); the answer is keyed the same way and carries a
  deprecated version's message as `deprecated`. A sync adds
  `vulnerable-package` and, with `outdated = true`, `outdated-package`
  findings for npm packages from this cache alone, keyed
  `kind:<package.json path>|<name>`; NuGet findings keep their
  `kind:<project path>|<name>` keys. An update task is asked for with the
  packages' ids (`POST /api/projects/{id}/packages/task`
  `{"packages":["Newtonsoft.Json","npm:left-pad"]}`), and the structure
  answer's `package_tasks` links each task by the same ids.
- **package_api:** the built-in npm provider answers `search` from the
  default registry (a scoped name's text from its scope's registry) and
  `info` with the version, description, license, deprecation, the newer
  version, advisories, dependencies, dist-tags and versions, and the
  publish date when that version is dist-tags.latest (from the registry's
  search). `info` reads the package with the npm configuration of the
  package folder whose `package.json` references it, else the repository
  root's; without `version` it describes the version the lock file
  installs, else the newest the declared range allows, else
  dist-tags.latest, and `version` also takes a dist-tag or a range.
  Credentials never appear in its answers. It shares this cache,
  `HARNESS_NPM_OFFLINE=1` and `[architecture.packages] enabled = false`.
- **Doctor:** `npm-registries` reads each registry of the package folders
  (up to 20, `node_modules` skipped) with `GET /-/ping` and an empty advisories
  request, neither naming a package, and gives the reason and fix for one it
  cannot read. It says which registries do not answer the advisories endpoint, which
  variables the configuration names but are not set, never a value, and which
  `ca` or `cafile` cannot be used.

Proxies come from the environment (`HTTPS_PROXY`, `NO_PROXY`) or the
system; npm's `proxy`, `https-proxy` and `strict-ssl` settings are not
read, and a registry URL with a user in it is not used. An answer has 20 s to
start (60 s for `package_api`).

### pub.dev

Harness reads the versions and advisories of Dart's pub packages itself from
`https://pub.dev/`, the one server it asks: `PUB_HOSTED_URL` and other
package servers are not read, and pub's own cache and its stored tokens never
are.

- **What is sent:** package names and `package_api`'s search text, with no
  login, token or cookie. Architecture › Packages, a sync and an update task
  look up a package only when the inventory has it from pub.dev at a locked
  version. A redirect to another host is not followed.
- **What is never sent:** the name of a package from an SDK, Git, a path,
  another package server or the pub workspace, or the repository's own
  packages, transitive ones of `pubspec.lock` included. `package_api` checks
  the name first, for `search` (when the whole text is such a name; SDK
  names such as `flutter` are allowed there) and every other action,
  with any `ecosystem` or none, and answers with a note without asking
  pub.dev, NuGet, npm or a provider of your own. A name that a lock file also
  records from pub.dev is a public one, and a name that a NuGet or npm
  manifest also takes from its registry may still be asked about there. When
  the repository has a `pubspec.yaml` but its packages cannot be read,
  nothing is asked.
- **Protocol:** version 2 of pub's repository specification: `GET
  /api/packages/{name}`; `GET /api/packages/{name}/advisories` only when that
  answer says the package has advisories; `GET /api/search?q=…`. An answer is
  read up to 32 MiB and has 20 s to start (60 s for `package_api`).
- **Newer version:** the highest version above the one in use that is neither
  a pre-release nor retracted. A retracted version in use is marked
  *retracted*; a discontinued package is marked *deprecated*, with its
  replacement when pub.dev names one.
- **Advisories** are OSV entries; withdrawn ones are ignored. A version is
  affected when it is in a range (from `introduced`, up to but without
  `fixed`, or up to and with `last_affected`) or in the listed `versions`,
  compared in pub's order: a pre-release of the fixed version comes before
  the fix, so it is affected. The fixed version shown is the first
  one above the version in use that this advisory does not affect and that is
  not retracted.
- **Cache:** `cache/pub/` beside the global configuration (`packages/`,
  `manifests/`, `search/`), kept as npm's: 24 h or until *Check now*, and up to a week for a
  sync, which reads nothing else. `HARNESS_PUB_OFFLINE=1` keeps every pub
  lookup to the cache; `[architecture.packages] enabled = false` reads
  nothing.
- **Packages view and findings:** marks are asked for and keyed as
  `pub:name@version`, with `retracted` beside `deprecated`; findings are
  keyed `kind:<pubspec.yaml path>|<name>` and tasks are linked by
  `pub:name`, all as for npm.
- **package_api:** `search` gives names only, as pub.dev does. `info` gives
  the version, description, repository, publish date, Dart SDK constraint,
  retraction, discontinuation, the newer version, advisories, dependencies
  and versions. Without `version` it describes the version the lock file
  records, else the newest one the declared constraint allows, else the
  newest stable one; `version` also takes a constraint such as `^1.2.0`.
- **Doctor:** `pub-registry` checks, for a project with a `pubspec.yaml`,
  that pub.dev answers an empty search, which names no package.

### Helm charts: environments, resources and links

harness ui's server renders a repository's charts itself, without `helm`, a
cluster or the network, and answers what a chart deploys in each environment. It
changes nothing in the repository.

- **Environments** are found from the files in the chart's folder. Each is used
  over the chart's own `values.yaml`:

  | Found | Environment | Value files |
  |---|---|---|
  | always | `default` | none |
  | `values-dev.yaml`, `values.dev.yaml` (or `.yml`) | `dev` | that file |
  | a folder `dev/` of value files | `dev` | all YAML files directly in it, by name |
  | a folder `ephemeral/` with only `base.yaml` | `ephemeral`, over `dev` | those of `dev/`, then its own |

- **A folder counts** when at least one of its files sets a top-level value
  that the chart knows: from `values.yaml`, from `.Values.…` in its templates,
  or a dependency's name. Not taken: folders starting with a dot, `templates`,
  `charts`, `crds`, another chart, folders with Kubernetes manifests, and
  folders that a template reads with `.Files`.
- **A layer:** a folder whose files are all called `base`, `common`, `shared`,
  `default(s)`, `layer`, `overlay` or `override(s)` is only a part. It is put over
  the folder it shares most keys with (at least half of its own), and its
  `kind` is `layer`. When no folder fits, it is an environment like any other.
  Values that a deployment tool adds on top are not known to harness, so an
  environment that is switched on there can look empty here.
- **Names:** the release is named after the chart and installed in the namespace
  `default`; the real ones are not in the repository.
- **Resources:** each has its kind, name, namespace, template, facts (images,
  replicas, ports, hosts, keys and so on) and a `group`: `entry`, `service`,
  `workload`, `configuration`, `storage`, `access` or `other`. `known` is false
  for a kind harness does not know. `origin` is `declared`, `made` (another
  resource creates it, such as the Secret of an ExternalSecret) or `external`
  (only referred to). The `id` is the same in every environment.
- **Links** go from the resource that names or selects to the other one:

  | `kind` | From | To |
  |---|---|---|
  | `routes` | Ingress, Traefik's IngressRoute (TCP, UDP) and TraefikService, routes of the Gateway API | Service, TraefikService, Middleware, Gateway |
  | `selects` | Service | workloads its labels fit |
  | `uses` | workload, entry, account, ExternalSecret, Certificate, volume claim | ConfigMap, Secret, volume claim, ServiceAccount, secret store, issuer, volume |
  | `scales` | HorizontalPodAutoscaler, VerticalPodAutoscaler, KEDA's ScaledObject | its target |
  | `protects`, `restricts` | PodDisruptionBudget, NetworkPolicy | workloads they select |
  | `binds` | RoleBinding, ClusterRoleBinding | role, ServiceAccount |
  | `makes` | ExternalSecret, SealedSecret, Certificate, StatefulSet | Secret, volume claim |

  A selector that fits nothing leads to an external `Pod` named by the selector.
- **Secrets:** the values of a Secret are removed as soon as the chart is
  rendered, before anything is kept or answered; its keys stay with
  `(hidden)`. This covers Secrets in lists, in other resources and in text,
  templates of an ExternalSecret or SealedSecret, and kubectl's
  `last-applied-configuration`. The reason of a failed template is left out when
  it quotes a value that may be secret. Values in a ConfigMap, a container's
  `env`, `args` or an annotation are shown as they are.
- **Comparing** two environments names the resources added, removed and changed,
  with the fields. That Secrets have the same keys is compared, but not
  their values; `secrets` names those Secrets. `incomplete` says that a
  failure or a missing dependency may explain a difference.
- **Kept in memory** until the repository or the cache of downloaded charts
  changes; nothing is written to disk.
- **Limits:** 2,000 declared resources, 10,000 links and 4 MiB of YAML for one
  resource; `cut` says that something is left out. A resource lists at most 50
  images, ports, hosts or keys; its YAML has them all. A render takes at most 20
  seconds.
- **HTTP**, all under `/api/projects/{id}` and read-only:
  - `GET helm` gives the charts with their environments;
  - `GET helm/deployment?chart=<folder>&environment=<id>` gives resources, links,
    dependencies, failures and notes, without YAML;
  - `GET helm/resource?chart=…&environment=…&id=<resource>` gives one resource with
    its YAML;
  - `GET helm/compare?chart=…&from=<id>&to=<id>` compares two environments.

  An environment is chosen by the `id` that `GET helm` lists; a path is refused.
- **The page** is Architecture › Helm Chart, at
  `#/p/{id}/architecture/deployment?chart=<folder>&environment=<id>&compare=<id>`
  (`chart` only when there are several). A choice that no longer exists gives way
  to the first one, and the page says so. `GET structure` says when it is listed:
  `deployment` is `helm` when the repository has a `Chart.yaml`, `kubernetes` when it
  has only applications or manifests (the page is then called Deployment), else empty;
  `has_code` is whether there is source code besides tests, generated and vendored
  files and a chart's own `templates`, `files` and `charts`.

### Argo CD applications and manifests

harness ui also reads the Argo CD applications and the Kubernetes manifests that
belong to no chart. Reading them sends no request.

- **Applications:** every `Application` and `ApplicationSet` in the repository's YAML
  files, ordered by `argocd.argoproj.io/sync-wave` (0 without one), then by name. An
  ApplicationSet is listed with the kinds of its generators and is not expanded.
- **A source** is one of
  - `local`: its `path` is a folder of this repository. Argo CD rules decide what it
    `holds`: a chart, a kustomization or manifests (with `directory.recurse`, `include`
    and `exclude`). When `repoURL` is another address than this repository's remotes, the
    source is still taken from here and marked `assumed`. A path that leaves the
    repository is never read;
  - `chart`: a chart of a chart repository or an `oci://` registry (also written without
    the scheme). It is drawn once it is in the cache of downloaded charts;
  - `values`: it only lends value files to other sources (`ref`);
  - `external`: anything else, such as another Git repository. It is named and never
    fetched.
- **Values** go over the chart's own in Argo CD's order: `valueFiles` (also
  `$ref/path`, when that file is in this repository), then `valuesObject` or else
  `values`, then `parameters`.
- **Not done, and said in a note:** value files behind a URL, `fileParameters`, config
  management plugins, jsonnet, and what a kustomization changes (patches, generators, images,
  prefixes and so on: its files are shown as written; remote ones are left out).
- **Manifests** are YAML documents with `apiVersion` and `kind`, grouped by folder.
  Left out: hidden and vendored folders, folders of tests, fixtures and examples; a
  chart's folder; value, compose and `kustomization` files; folders with nothing but
  CustomResourceDefinitions; and configuration that a tool reads (k0sctl, kind, kubeadm,
  a kubeconfig …), which a note names. A file that cannot be read is listed and the others count.
- **Hidden values:** the values of Secrets as for a chart, and in an application's own
  YAML everything under `valuesObject`, `values`, `parameters` and a plugin's `env`. A user
  or password in an address is removed.
- **The link to another project** is made when exactly one project registered on this machine
  fits. For a chart of a registry its chart has the same name, and two of these three agree: the
  owner (the first group of the project's Git remote is in the registry's address), the
  domain, and the exact version. For a Git source the address is that project's
  remote and the chart is at the path. The name alone makes no link.
- **HTTP**, beside the calls above:
  - `GET helm` also gives `applications` and `manifests` (folders with their numbers
    of files and resources);
  - `GET helm/deployment?application=<id>` or `?manifests=<folder>` (`.` for the root), and
    `GET helm/resource` with the same parameter and `id`; `?application=<id>` without `id` is
    the application's own YAML;
  - `GET helm/dependencies?application=<id>`, and `POST helm/download` with
    `{"application": "…", "hosts": […]}`, under the rules of *Helm chart dependencies*. The
    addresses come from the application's file, never from the request;
  - `GET helm/links` gives the links to other projects.
- **The page's address** has `?show=overview`, `?application=<id>` or
  `?manifests=<folder>`.

### Problems of Helm charts

A sync renders the repository's charts in their environments, with what is there
and without the network, and records what is wrong with them as architecture
findings. They are smells in Architecture › Structure, also of a repository with
nothing but a chart, and in `architecture_findings` and `get_context`. Argo CD applications
and plain manifests are looked at too:

| Finding | Default | What |
| --- | --- | --- |
| `chart-template` | problem | a template fails because of the chart: `required`, `fail`, a missing included template, wrong syntax. A note when only the chart's own values lack something and there is no other environment |
| `chart-dependency` | warn | dependencies given as a version range without a `Chart.lock` or a chart in `charts/`, or a lock that no longer fits |
| `chart-package` | warn | a chart at the repository's root without a `.helmignore`, so that tools' folders get into the package |
| `chart-credential` | warn | what looks like a plain credential in `values.yaml` or an environment's value file |
| `application-revision` | warn | an application takes a chart without an exact version: none, `*` or a range such as `1.x`; a branch or tag of a Git source is none |
| `resource-reference` | warn | an Ingress, Service, autoscaler, workload … names something that is not in the rendered chart |
| `container-image` | warn | an image with the tag `latest` or none, and no digest |
| `container-resources` | info | a container without resource requests or limits |
| `container-probe` | info | a workload behind a Service without a readiness probe |

- **One finding per problem.** The same problem in several environments is one
  finding that names them; workloads of one kind in one template are one finding,
  and so are those of a packed dependency. Keys have files, kinds and names but no
  line and no environment, so a mark survives an edit.
- **Not reported:** Helm that harness's renderer does not support, and anything
  only unknown because a dependency is not there or a limit was reached. References
  are only judged in an environment that rendered as a whole.
- **Meant to be elsewhere:** no finding for a reference that is optional, to
  another namespace or a cluster-wide kind, to a Secret, to what another chart of
  the repository declares, or to a name the values give under a key with
  `existing` or `external` in it or beside `create: false`; nor when the chart has
  resources of an operator that may make the target. Mark others by design.
- **Left out:** charts in folders of tests, fixtures and examples; test hooks; an
  image without a name or with an empty tag, which the deployment fills in; the
  chart's own values when it has other environments.
- **In manifests** a missing target is reported only when the repository can be expected to
  have it: every file of the folder was read, no kustomization is there or above, others of
  the same kind are in that namespace, no file or chart of the repository declares it, and no
  application may bring it from elsewhere. A credential in an example file (`.example`, `.sample`,
  `.template`) or a SOPS file is none.
- **Of an application** its own document is judged: its version, and what looks like a plain
  credential in the values it gives. The chart it takes from a registry is not.
- **A credential is named by its key and file, never by its value,** in no finding, answer or log.
  A place in a YAML file that harness ui or `architecture_findings`
  (`snippets`) shows has the values of such keys replaced by `(hidden)`. It is a
  guess by the key's name and the value's form: placeholders, references to
  Secrets and SOPS values do not count.
- **Time:** `timeout_ms` bounds all charts together, and one environment gets at most half of
  what is left. A chart that fails or takes too long never fails the sync: its
  findings of before stand, the sync's `Charts` line says so, and the next sync
  tries again.

`[architecture.deployment]` sets each level or switches a kind or all of it off
(see *Configuration*).

### Helm chart dependencies

A chart's `Chart.yaml` names the charts it needs, often without having them in
Git. harness downloads the missing ones only when you ask for it: never during
a sync, while a chart is rendered or when a page opens.

- **States:** each dependency is `vendored` (in the chart's `charts/`),
  `cached` (downloaded before), `missing`, `disabled` (by its `condition` or
  `tags` with the chosen value files) or `wrong-version` (in `charts/`, but
  outside the range; it is used all the same, as Helm does). A `charts/`
  folder that Git ignores does not count. What cannot be downloaded says why.
- **Version:** the one `Chart.lock` names when it fits the range of
  `Chart.yaml`, else the newest in the range. Without a lock file, a cached
  version that fits is used until you clear the cache.
- **Repositories:** `http://` and `https://` with an `index.yaml`, and
  `oci://` registries, always without a login. One that asks for a login is
  reported; the credentials of helm and docker are not read. Not downloaded:
  folders (`file://`), names of helm's own configuration (`@name`), other
  schemes, and URLs with a login, a query or a fragment.
- **Hosts:** harness first tells which charts come from which hosts, and asks
  only those you agreed to. An index, redirect or registry may lead to a further
  host, which the answer names. Such a host gets no token of the first one,
  is not asked over http when the repository uses https, and must not be more
  internal than the repository: a public one cannot lead harness to your
  computer or network.
- **Checks:** the archive must have the digest of the index or registry (when
  an index gives none, a note says so), at most 20 MiB packed, 100 MiB and
  10,000 files unpacked, no file outside its folder, and the expected name
  and version. An index is read up to 32 MiB, and a download takes at most 5
  minutes. What fails or is cancelled leaves nothing in the cache.
- **Cache:** `cache/helm/` beside the global configuration (Windows
  `%AppData%\harness\cache\helm`, Linux `~/.config/harness/cache/helm`, macOS
  `~/Library/Application Support/harness/cache/helm`; see *Configuration*),
  shared by all your projects: a folder per repository, in it one per chart
  with `<version>_<digest>.tgz` files. Nothing is written to the repository. To clear it, delete `cache/helm`, or the folder of one
  repository or chart; what is needed again is then `missing` until the next
  download.
- **HTTP:** `GET /api/projects/{id}/helm/dependencies?chart=<folder>&values=<file>,…`
  gives the states and `downloads` (hosts with their charts) and asks nobody.
  `POST /api/projects/{id}/helm/download` with `{"chart": "…", "values": […],
  "hosts": […]}` downloads; it answers 409 when a chart would come from a host
  not in `hosts`. `[architecture.packages] enabled = false` turns downloads
  off.

The reasons for a server that cannot be read are those below.

### When a package source cannot be read

Architecture › Packages, Machine › Agents and providers, `harness doctor`
(`package-sources`, `npm-registries`, `pub-registry`) and `package_api` name
the source with its URL and give the same reason and fix, for NuGet sources,
npm registries and pub.dev:

| Reason | What happened | Fix |
|---|---|---|
| `TLS failed, the certificate's issuer is not trusted: …` | the server answers, but its certificate comes from a CA this computer does not know (a company's own CA, a proxy that inspects TLS) or is self-signed | add the root CA certificate to the trust store of the system harness runs on (below); for an npm registry, naming it with `cafile` in `.npmrc` is enough (see *npm registries*) |
| `TLS failed, the certificate is for …, not for …` | the certificate names another host | use the name it is for, or have the certificate reissued |
| `TLS failed, the certificate of … expired on …` | it, or a CA certificate of its chain, is out of date (`is not valid before …` for one that is not valid yet) | have it renewed; check this computer's clock |
| `TLS failed, the TLS handshake with … failed` | no common TLS version, an http port, or a client certificate is wanted | check the port, the TLS versions and the client certificate |
| `unreachable, the host name … cannot be resolved` | the DNS does not know the host | check the name, the DNS or the VPN |
| `unreachable, … refused the connection` | nothing listens on that port | check the port and the server |
| `unreachable, no connection to … in time` | the connection did not open within 10 s | check the network, VPN or firewall |
| `unreachable, … did not answer within … s` | connected, but no answer came | try again; check the server |
| `unreachable, the proxy … did not let the connection to … through` | the proxy refused it or wants credentials | check `HTTPS_PROXY`, `NO_PROXY` or the system's proxy |
| `unreachable, … answered 503 …` | the server answered with an error | try again later, or ask whoever runs it |
| `unauthorized, 401 …` | no credential, or a refused one | `packageSourceCredentials`; a token in `.npmrc` or `npm login` |
| `invalid, …` | the address is no NuGet V3 feed or npm registry | correct the URL |

A certificate with several faults gives each of them with its fix. The trust
store, which NuGet sources and npm registries share, is the operating system's:

- **Windows:** `certutil -addstore Root <ca.crt>` as administrator, or
  `certutil -user -addstore Root <ca.crt>` for one user.
- **Linux:** on Debian and Ubuntu, copy the certificate as a `.crt` file in PEM
  form to `/usr/local/share/ca-certificates` and run `sudo
  update-ca-certificates`; on Fedora and RHEL, copy it to
  `/etc/pki/ca-trust/source/anchors` and run `sudo update-ca-trust`.
- **macOS:** `sudo security add-trusted-cert -d -r trustRoot -k
  /Library/Keychains/System.keychain <ca.crt>`.

Certificates are always validated, and nothing turns that off. URLs are shown
without a user, a query or the token of a pre-authenticated feed's path
(`…/auth/{token}/…`), and no message holds a credential.

### Built-in search

The MCP server and harness ui add a provider named `search` that answers
`code.text_search` with `rg --json` and `code.file_search` with `fd`. Each
call starts the tool in the project root, stops it (with its whole process
tree) once it has the limit, at the provider's timeout or when the call is
cancelled, and returns items sorted by path: the path relative to the root,
and for text the line number and the line. The query is plain text (its
regular-expression characters are escaped), `path` limits the search to a
folder, and `.gitignore` and `.ignore` apply as rg and fd read them. It
starts no process until asked and keeps no index, so it serves light and
workspace registries too, and its calls appear in the provider statistics
like any other provider's.

Harness looks for `rg` (`rg.exe`) and `fd` (`fd.exe`, or `fdfind` on Debian
and Ubuntu) on `PATH` once per process. With rg but no fd, file search
lists `rg --files` and keeps the files whose name matches the query
(ignoring case unless the query has a capital letter, as fd does). With
neither, the provider is left out, and `harness doctor`, `harness report`
and `provider_status` name the install command for the system.

| Platform | Install |
|---|---|
| Windows | `winget install BurntSushi.ripgrep.MSVC` and `winget install sharkdp.fd`; or `scoop install ripgrep fd`; or `choco install ripgrep fd` |
| Debian, Ubuntu | `sudo apt install ripgrep fd-find` (the command is `fdfind`) |
| Fedora, RHEL (EPEL) | `sudo dnf install ripgrep fd-find` |
| Arch | `sudo pacman -S ripgrep fd` |
| Alpine | `sudo apk add ripgrep fd` |
| macOS | `brew install ripgrep fd` |
| any, with Rust | `cargo install ripgrep fd-find` |

A tool installed while harness runs is seen only by processes started
afterwards (detection is cached per process): restart harness ui and the
agent sessions. On Windows, winget's links folder
(`%LOCALAPPDATA%\Microsoft\WinGet\Links`) reaches only new terminals.
`harness doctor`'s `search` line confirms what was found. Optional
settings:

```toml
[providers.search]
enabled = false                    # turn the built-in search off
rg = "/opt/ripgrep/rg"             # instead of rg on PATH
fd = "/usr/bin/fdfind"             # instead of fd or fdfind on PATH
timeout_ms = 10000                 # per call (default 30 s)
only = ["code.text_search"]        # serve just this one
```

The `rg-fd` pack (`[providers.rg-fd]`, running the separate rg-fd-mcp
server) remains available but is optional and superseded. While an
enabled `[providers.rg-fd]` entry is configured the built-in search stays
off, so existing setups keep answering as before; `harness doctor` notes
that the entry can be removed once rg and fd are installed. Setting
`enabled = true` under `[providers.search]` runs both.

Agents should talk to harness, not to the providers directly: harness merges
their answers, records how they fared and adds the project's knowledge.

## Configuration

TOML, in increasing precedence: built-in defaults, the global file, the
project file. Missing files are fine; a malformed file, an unknown key or an
invalid value is rejected with an error naming the file.

| Level | Path |
|---|---|
| global | `$HARNESS_CONFIG_DIR/config.toml` if set, else macOS `~/Library/Application Support/harness/config.toml`, Linux `~/.config/harness/config.toml` (`$XDG_CONFIG_HOME`), Windows `%AppData%\harness\config.toml` |
| project | `<repository>/.harness/config.toml` |

```toml
[storage]
db_path = ".harness/harness.db"   # relative to the repository root
busy_timeout_ms = 5000

[log]
level = "info"                    # debug | info | warn | error

[sync]
ignore = ["vendor/", "*.min.js"]  # on top of .gitignore

[update]                          # newer releases on GitHub (global file only)
check = true                      # false: the Machine page does not ask GitHub by itself
prerelease = false                # true: prereleases count as updates

[mcp]                             # the MCP server's tool results
response_bytes = 20000            # a list result pages beyond this many bytes; at least 2000

[architecture.complexity]         # cyclomatic complexity of functions
languages = ["csharp", "go", "typescript", "dart"] # list only some to leave the others out
note = 11                         # lowest value reported as a note
warn = 21                         # ... as a warning
problem = 51                      # ... as a problem

[architecture.complexity.typescript]  # optional: one language's own thresholds
warn = 31

[architecture.complexity.dart]        # likewise csharp, go
note = 15

[architecture.complexity.metrics]     # exact C# values from roslyn-backed-mcp's workspace
enabled = true                        # false: C# is only counted from source
timeout_ms = 120000                   # only for a sync that cannot measure in the background: how long it measures

[architecture.mutations]          # C# side effects from roslyn-backed-mcp's find_type_mutations
enabled = true                    # false: no type is asked
timeout_ms = 120000               # only for a sync that cannot ask in the background: how long it asks
field = "off"                     # level of a field write: off, info, warn or problem
collection = "off"                # ... of a write to a collection the type holds
io = "info"                       # ... of file I/O
network = "info"
process = "info"
database = "info"

[architecture.deployment]         # problems of Helm charts, Argo CD applications and manifests; no network
enabled = true                    # false: none of them is looked at
timeout_ms = 10000                # what a sync may take for all charts and environments
template = "problem"              # level of a template that fails: off, info, warn or problem
dependency = "warn"               # ... of version ranges without a lock, or a lock that does not fit
package = "warn"                  # ... of a chart at the root without a .helmignore
credential = "warn"               # ... of what looks like a plain credential in a value file
reference = "warn"                # ... of a reference to what is not in the chart
image = "warn"                    # ... of an image with the tag latest or none
revision = "warn"                 # ... of an application whose chart has no exact version
resources = "info"                # ... of a container without requests or limits
probe = "info"                    # ... of a workload behind a Service without a readiness probe

[architecture.packages]           # NuGet, npm and pub upgrades and vulnerabilities (see Providers)
enabled = true                    # false: no package source, npm registry, pub.dev or chart repository is read
outdated = false                  # true: an outdated package is an info finding

[providers.<name>]                # see Providers

[scm]                             # see SCM connections: this project's SCM
name = "work"                     # when its git remotes do not match one
project = "group/sub/repo"
remote = "origin"

[pricing."my-model"]              # a model's API price, US$ per million tokens
input = 1.25                      # (harness ships Claude and Codex prices; this adds or
cached_input = 0.125              # overrides one; a price left out keeps the
cache_write = 1.25                # shipped one, or the input price)
cache_write_1h = 2.5              # the 1-hour cache; left out: twice this entry's input,
output = 10.0                     # or the shipped one when it sets no input
```

Providers belong in the global file (executable paths are machine
specific). `harness doctor` prints which files were read.

MCP clients cap how much of a tool result they hand to the model (Claude
Code saves a larger one to a file instead). The list results of the harness
MCP server therefore come in pages that stop before their JSON exceeds
`[mcp] response_bytes`: `memory_search`, `goals_current`,
`constraints_current`, `decisions_for`, `memory_proposals`,
`task_blueprints`, `architecture_findings`, `search_project`, `package_api`,
`scm_list_merge_requests`, `scm_get_projects`,
`scm_get_merge_request_comments` and `scm_get_merge_request_diff`. A page
carries `total`, `next_cursor` while more remain (passed back as `cursor`,
with the same other arguments, for the next page) and `truncated: true` when
the size cut it short. `memory_search` also stops at `limit` items and counts
`total` up to 5000. An item larger than the whole budget is shortened to fit:
its longest text cut (ending in `…`) and its longest lists trimmed; a
shortened memory has `content_truncated: true` (`memory_get` gives all of
it), a shortened diff file `truncated: true`. A cursor of another query, or
one that was changed, is rejected. `get_context` keeps its own `budget`.

`memory_search` lists each memory as a summary unless `detail` is
`full`: its id, type, scope (left out when `project`) and the first 120
characters of its content, ending in `…` when cut, about a third of the
full view's size. `memory_get` gives one memory in full. `goals_current`,
`constraints_current` and `decisions_for` always give the full memories.

`harness init` writes both files with every option commented out, as an
example to uncomment. Run again after upgrading harness, it brings them up
to date line by line: an option the new version adds appears, commented
out, under its table (a missing table at the end); the example of an option
it no longer has is removed, and so is your setting of an option it dropped.
A commented example that still has the value and comment an earlier version
wrote is rewritten as the new version writes it (init lists these as
refreshed); once you have changed its value or comment, it is yours and
stays. Everything else, your settings and comments included, stays as you
wrote it. A setting harness never had (a typo) still stops `harness init` with an
error naming the file, before anything is written. A file that is not valid
TOML is left alone, and `--dry-run` shows what would change.

## Knowledge types

Knowledge is one statement with a type and a scope (the project, a path,
a subsystem, a branch; wider: a workspace or the user). Agents record it
(`memory_put`, or `memory_propose` for you to approve); you add, correct,
retire or promote it in harness ui (a project's Knowledge, Your knowledge,
a workspace's Knowledge). The type says how it binds an agent:

| Type | What it is | Example | Reaches agents |
|---|---|---|---|
| goal | What the work is for: an outcome to optimize toward. | Optimize code intelligence for C#/.NET first. | `goals_current`; the top goals in every `get_context` |
| constraint | A hard limit set from outside: what must or must not happen, not ours to change. | Keycloak must not be changed for now. | `get_context`, `decisions_for`, `constraints_current` |
| decision | A choice made between alternatives, with its reason. | Live updates use Server-Sent Events, not WebSocket. | `get_context`, `decisions_for` |
| convention | How code and work are done here, in every new change. | CancellationToken is always the last parameter. | `get_context`, `decisions_for`; offered to other projects |
| warning | A trap: what breaks or misleads, and how to avoid it. | A named Mutex does not exclude other processes under Native AOT on Linux: use a lock file. | `get_context`, `decisions_for` |
| fact | Something true that the code does not show. | Tenant GUIDs originate in a Confluence table. | `get_context` where it applies or matches the task; `memory_search` |
| open_question | Not decided yet: what is open and what it waits for. | Do roles exist on the organization server? | `get_context` where it applies or matches the task (agents ask rather than decide it); `memory_search` |

History (what was added when) belongs in Git, not in knowledge.

## Shared knowledge

`.harness/knowledge.toml` holds the memories the team shares through Git.
Harness writes it; you commit, review and merge it like code.

| Command | What it does |
|---|---|
| `harness memory share <id> [--json]` | Writes a current project memory (scope project, path, subsystem or branch) to the file and marks it PROJECT. A superseded, retired, workspace or user memory is refused, as is a file with problems (fix it first). Warns when Git ignores the file, with the fix. harness ui: Share with project on the memory's card. |
| `harness memory withdraw <id> [--json]` | Removes the memory's entry; the memory stays current and local. harness ui: Withdraw from project. |

The file:

```toml
version = 1

[[memory]]
id = "mem_3f2a9c0d1e4b5a67"
type = "convention"
scope = "path:src/Harness.Core"
content = "CancellationToken is always the last parameter"
source_ref = "review of TASK-0042"
shared_by = "human:dana"
shared_at = "2026-10-31T21:00:00Z"
```

- **Fields**: `id` (`mem_` followed by letters, digits, `_` or `-`),
  `type` (one of the knowledge types), `scope` (`project` if left out, or
  `path:`, `subsystem:` or `branch:`), `content` (the statement, at most
  4000 bytes), and optional `source_ref`, `shared_by` and `shared_at`.
- **Order**: harness writes the entries sorted by id, with the keys in the
  order above, empty ones left out, LF line endings and no BOM. The same
  memories always give the same bytes, so concurrent changes merge cleanly.
- **Ids**: an entry keeps the id its memory had when first shared. A
  correction rewrites the entry's statement under that id, and on every
  clone the entry stands for the current memory along that memory's
  history.
- **Validation**: a bad entry is reported with its line and skipped while
  the others load: no or a malformed id, an unknown type, empty or too long
  content, an invalid scope or a workspace or user one, a value that is not
  text, or an id listed twice. Unknown keys and tables are reported too.
  A file that is not valid TOML, or one written by a newer harness
  (`version` above 1), loads nothing. While the file has problems, nothing
  is marked removed.
- **Reading**: `harness sync` (which the Git hooks run) and agents'
  knowledge reads merge the file when its SHA-256 changed. An unchanged
  file costs one hash comparison. `harness sync` prints what changed
  (`Knowledge` line) and the file's problems.
- **Merging**: a new entry becomes a memory with the entry's id, its
  source `import` with the entry's `source_ref` and `shared_by`. A local
  memory with the same type, scope and statement is superseded by it
  (linked). A changed entry supersedes the current memory, and a memory
  retired here stays retired while its entry is unchanged. A memory whose
  entry is gone stays current, marked removed. It waits in Knowledge ›
  Inbox, where Keep as local or Retire answers it.
- **Matching statements**: harness compares statements after normalizing
  them (whitespace, case, trailing punctuation), lowercasing with its own
  Unicode tables rather than the system's, so every machine agrees. The file
  holds only statements, and each harness compares them with its own tables:
  harness before 0.19 uses Unicode 17.0.0, later ones 18.0.0. A statement
  that differs from a local one only in the case of a letter new in
  Unicode 18.0.0 links on a newer harness but becomes a separate memory on
  an older one. Upgrading recomputes the stored hashes, so memories
  recorded before keep matching.
- **Local edits**: correcting a PROJECT memory (`memory_supersede`,
  harness ui Correct, approving a proposal that supersedes it) rewrites
  its entry; retiring or promoting it removes the entry.
- **Git**: `harness doctor` and Health have a `knowledge` check once the
  file exists. It warns when a `.gitignore` rule hides the file (typically
  `.harness/` in the root `.gitignore`), with the fix: ignore `.harness/*`
  and add `!.harness/knowledge.toml`, or drop the rule.
- **Worktrees** share one database, each with its own file: moving between
  worktrees whose files differ marks entries removed and back.

## Workspaces

A workspace groups repositories that belong together (services and the
libraries they share): `harness workspace create <name> --discover <folder>`
finds them, `join`/`leave` change membership. Knowledge recorded at
workspace level applies to every member; `harness search --workspace` and
the agents' `scope: "workspace"` search all members; harness ui shows the
workspace's architecture, shared code and version differences.

harness ui's workspace **Tasks** and **Board** show every member's tasks
together, each tagged with the project it belongs to (a colour per member,
by its place in the workspace). Tasks lists them with status chips; a row
opens the task in its own project, and its project tag opens that project's
Work › Tasks. The Board has a project's columns and sorting, without the
blueprint picker. A member whose tasks cannot be read is named with the
reason, and the rest are still shown.

Both views have a **Projects** filter with a check box per project, in the
project's colour. Pick **all projects**, one, or any set of them; the list
stays open while you pick.

- **All projects** includes projects added to the workspace later. It is
  also what you get when nothing is picked.
- A set you picked stays as picked: a project added later is not in it.
  Projects that left the workspace are ignored, and if none of the picked
  ones is left, all projects are shown.
- The Board keeps its choice per workspace on this machine (`ui.json`), with
  its sorting and done-age. Tasks has its own choice, which is not saved.

## SCM connections

harness can talk to GitLab (REST API v4), Forgejo (REST API v1) and GitHub
(github.com or Enterprise Server, REST API) servers,
authenticated with an access token only. Connections are set up once per
machine and serve every project on it, with `harness scm` or in harness ui
under Machine › SCM connections, where Test connection checks the server's
version, the token's user, what the token's scopes allow (**Read only** or
**Read and write**, with the missing scopes) and when it expires, and names the
failure (unreachable, TLS, token rejected, not permitted, wrong server type)
with its fix. Which token
scopes and permissions each operation needs, per SCM, is in the guide's
[Token permissions](#guide-token-permissions) (`harness docs
guide-token-permissions`).

| Command | What it does |
|---|---|
| `harness scm list [--json]` | Name, type, URL, aliases, token source and stored expiry date of each SCM; tokens only masked (`****abcd`). |
| `harness scm add <name> --type gitlab\|forgejo\|github --url <url> --token-stdin` | Adds an SCM; the token is read from the first line of standard input. `--token-env <VAR>` reads it from that environment variable on every call instead of storing it; `--token <t>` works but can leave the token in your shell history. The saved SCM is tested; it stays saved when the test fails. Without a token nothing is added: for GitLab and Forgejo it prints the link that opens the server's token form filled in, the scopes and the token page, for `--access read-only` or `read-write` (the default), and exits 1. |
| `harness scm set <name> [--type] [--url] [--token-stdin\|--token\|--token-env] [--access] [--rename <new>]` | Changes an SCM; a new token or variable replaces the old one. Tests it again, except after a rename alone. Without a token it prints the same link and scopes as `add` on standard error, except after a rename alone; with nothing to change it exits 1. |
| `harness scm remove <name>` | Removes an SCM, with its aliases. |
| `harness scm renew <name> [--expires <date>] [--yes] [--json]` | Replaces a stored GitLab token with a new one that expires on the date (`YYYY-MM-DD`; 364 days from now by default), saves it and tests the SCM. The old token stops working at once, so it asks first; `--yes` does not ask. Exits 1 when the token was not renewed or is lost. |
| `harness scm alias list <name> [--json]` | Lists an SCM's aliases. |
| `harness scm alias add <name> <url>` | Adds an alias: a host name (`git-alias.example.com`, or an SSH host alias from `~/.ssh/config`) or a base URL (`https://git-alias.example.com[/prefix]`, `ssh://git@ssh-alias[:port]`). |
| `harness scm alias set <name> <old> <new>` | Replaces an alias in place. |
| `harness scm alias remove <name> <url>` | Removes an alias. |
| `harness scm test [<name>] [--json]` | Tests one SCM, or all of them side by side: the server's version, the token's user, what the token's scopes allow and when it expires, or what failed and how to fix it. It creates and changes nothing on the server. A token that cannot read what agents need fails, a read-only one passes. Exits 1 when a test fails. |
| `harness scm use <name>\|--auto [--project <dir>] [--json]` | Chooses the SCM this repository uses on this machine (one that serves its remotes), or with `--auto` forgets the choice and detects it from the remotes again. |
| `harness scm which [--project <dir>] [--json]` | Shows the repository's SCM, project and remote, how it was chosen, and the connections that serve it equally. Exits 1 when no SCM serves it. |

Names are 1-64 letters, digits, `-`, `_` or `.` and unique ignoring case;
the URL is the server's base address (`https://gitlab.example.com`, or
`https://host/gitlab` for an instance under a path; `https://github.com` for
GitHub, whose API harness calls at `api.github.com`, or an Enterprise Server's
address, under its `/api/v3`). The type is always given explicitly.

Aliases are other names under which the same server is reached, for
repositories cloned from an alias host name, a proxy path or an SSH host alias
while the URL stays the canonical API address. They are used only to match a
repository's remotes to the SCM and work out its project path (an alias's path
prefix stands for the URL's: with `url = "https://gitlab.example.com/gitlab"`
and the alias `https://proxy.example.com/scm`, the remote
`https://proxy.example.com/scm/group/repo` is project `group/repo`); API calls
always go to the URL. A host name alone matches that host over HTTPS and SSH on
any port; an `ssh://` alias matches only SSH remotes. Aliases are normalised
(lower-case host, no default port, no user, no trailing slash), may not repeat
or equal the SCM's own URL, and a web alias may not hold a password. An alias
that two SCMs share leaves the project ambiguous until you choose one
(`harness scm use`). harness ui edits them in the SCM's dialog.

They are stored in `scm.toml` beside the global `config.toml`, one table per
SCM:

```toml
[scm.work]
type = "gitlab"
url = "https://gitlab.example.com"
aliases = ["https://git-alias.example.com", "ssh-alias"] # optional: only match remotes
token_protected = "CfDJ8..." # the token, encrypted; or: token_env = "WORK_GITLAB_TOKEN"
token_expires = "2027-03-01" # written by a test: a date, a UTC time or "never"
```

`token_expires` is what the last test that could tell found; without it the
date is unknown. It goes when the token, its variable, the type or the URL
changes, and `harness scm test` reads it again. Beside `token_env` harness also
writes `token_expires_for`, a hash of the token the date is about, so another
value of the variable never shows that date. In `--json` (`scm list`, `scm
test`) `expiry` has `state` (`expires`, `expired`, `never` or `unknown`),
`date`, `days_left` and `warn` (within 14 days, or expired); a test's `access`
has `level` (`none`, `read_only`, `read_write`, or null when not verified),
`read` and `write` (`yes`, `no`, `not_verified`), `missing_read`,
`missing_write` and `summary`.

`harness scm renew`, and Renew in harness ui, need a token stored in `scm.toml`
(not `token_env`) with an expiry date that has not passed and the `self_rotate`
(GitLab 17.9 and later) or `api` scope. harness checks this, and that it can save
the new token, before it asks GitLab, and asks only once. It holds the lock of
`scm.toml` until the new token is saved: another command that changes the file
meanwhile fails after 10 seconds without changing anything, and of two renewals
at once only one goes through. Ctrl+C or closing the page stops a renewal only
until GitLab is asked. It ends in one of three ways:

- **Renewed**: the new token is stored encrypted, with its expiry date.
- **Refused**: the message says why (GitLab's reason when it refused the date),
  nothing was changed and the old token stays in use.
- **Needs a new token**: GitLab's answer was lost or unclear, or the new token
  could not be saved. Create a token on the token page that the message links to
  and store it with `harness scm set <name> --token-stdin`. Do not renew again.

Stored tokens are encrypted (ASP.NET Core Data Protection) with keys kept in
`scm-keys/` beside `scm.toml`. harness creates that folder readable only by
you (an owner-only ACL on Windows, where the keys are also protected with your
Windows account; mode 700 elsewhere) and writes `scm.toml` readable only by you
through a locked, atomic replace; a file or folder you widened yourself is
tightened again on the next change. Tokens never appear in harness's output,
logs or telemetry.

- **Upgrading**: a `token = "..."` saved by an older harness keeps working and
  is shown as unencrypted (`harness scm list`, `harness doctor`); the next
  change with `harness scm` or in harness ui saves every stored token
  encrypted.
- **Backups and other machines**: `scm.toml` and `scm-keys/` belong together.
  Back them up, move them and, in a container, mount them on the same volume
  together. Without its keys a token cannot be decrypted (on Windows, not by
  another account either): `harness doctor` says so, and you store it again
  with `harness scm set <name> --token-stdin`.
- **What it protects**: a copy of `scm.toml` on its own (a backup, a synced
  dotfiles folder, a file attached to a support request) no longer reveals your
  tokens. It does not protect against programs running as you, coding agents
  included, which can decrypt them just as harness does, nor, on Linux and
  macOS, against anyone who can read your whole configuration folder. To keep a
  token out of harness's files altogether, use `token_env` with your own secret
  manager.

Each project finds its SCM from its git remotes: `origin` first, then the
other remotes, the first whose URL (after `insteadOf` rewrites) is on a
configured SCM's host and below its base URL. The rest of the URL's path is
the project (`group/sub/repo` on GitLab, `owner/repo` on Forgejo and GitHub). Worktrees
use their repository's remotes. `harness status` shows the result (an `SCM`
line; `scm` in `--json`), as does the agents' `project_overview`. When the
remotes do not say, set it in the project's `.harness/config.toml`:

```toml
[scm]
name = "work"              # an SCM from 'harness scm list'
project = "group/sub/repo" # with name: its path there, no matching
remote = "upstream"        # or: match only this remote
```

When several connections serve the same server (one URL, different tokens),
a remote matches them equally and the project's SCM is ambiguous until one is
chosen. Choose it per repository on this machine with `harness scm use <name>`,
or on the project's Agents › Tools & providers page (the SCM card in Used
here). The choice is stored in `scm.toml`, keyed by the repository's common Git
directory so its worktrees share it:

```toml
[project."/home/me/src/service/.git"]
scm = "bot"
```

Renaming the connection keeps the choice; removing it forgets the choice. The
SCM is chosen in this order:

1. `[scm] name` in the project's `.harness/config.toml` (shared with the team);
2. the connection chosen for the repository on this machine;
3. the remotes, as above.

A choice still applies `[scm] project` and `remote`. A choice that names a
removed connection, or one that no longer serves the remotes, is reported by
`harness status`, `harness doctor` and harness ui with the fix (`harness scm use
<name>` or `--auto`), never silently replaced. `harness status` says how the SCM
was chosen (`detected from the remotes`, `chosen on this machine` or `set in
.harness/config.toml`; `source` in `--json`).

`harness doctor` checks them too: that `scm.toml` reads and is readable only by
you, that each SCM has its token and answers its connection test (all tested
at once, 15 s at most each request) and what its token allows, with a warning
from 14 days before the token expires, and which SCM and project this repository is on
and whether the token reaches that project. No SCM configured is only noted.

Agents work with the project's merge requests, which GitHub and Forgejo call
pull requests, through these MCP tools: the agent guidance tells agents to use
them for a PR as for an MR, rather than `gh` or another CLI. Each
acts on the current project's SCM and project; `merge_request_id` is the number
the SCM shows (GitLab `!7` is 7, Forgejo or GitHub pull request `#7` is 7).

| Tool | Arguments (default) | Does |
|---|---|---|
| `scm_get_projects` | `search`, `visibility` (`private`; or `internal`, `public`), `scm` (the project's) | projects the token's user can access |
| `scm_list_merge_requests` | `state` (`opened`; or `merged`, `closed`) | the project's merge requests, latest first |
| `scm_get_merge_request_details` | `merge_request_id` | description, branches, SHAs, approvals, reviewers, labels |
| `scm_get_merge_request_comments` | `merge_request_id` | general and diff-line comments, oldest first |
| `scm_add_merge_request_comment` | `merge_request_id`, `comment` | a general comment |
| `scm_add_merge_request_diff_comment` | `merge_request_id`, `comment`, `file_path`, `line_number`, `line_type` (`new`; or `old` for a removed line) | a comment on one diff line |
| `scm_get_merge_request_diff` | `merge_request_id` | the changes per file, at most 60 KB, cut files marked truncated |
| `scm_set_merge_request_title` | `merge_request_id`, `title` | renames the merge request |
| `scm_set_merge_request_description` | `merge_request_id`, `description` | replaces its description |
| `scm_approve_merge_request` | `merge_request_id` | approves it as the token's user |
| `scm_create_merge_request` | `from`, `to`, `title`, `description` (empty), `assignees`, `reviewers` (usernames; none) | opens a merge request from branch `from` into `to`, assigns it and requests the reviews; answers like `scm_get_merge_request_details` plus `warnings` |

A tool that cannot reach the SCM says why and what to do: no SCM configured
(`harness scm add`), no remote matching one (`[scm]` above, `harness doctor`),
or the server's answer (`unauthorized`, `forbidden`, `not_found`, `invalid`
for a line outside the diff, `rate_limited`) with its fix.
`scm_create_merge_request` is `invalid`, and creates nothing, for a missing
branch, the same branch twice, an unknown username, or an open merge request
that already merges the same branches (named with its number and URL); an
assignee or reviewer the SCM refuses once the merge request exists is a
warning in the answer, not an error. Agents open merge requests only when the
user asks.

## Tasks

Tasks come from a backlog file (`docs/backlog.yaml` by default):
`harness tasks import --help` describes the format with an example, and
`harness tasks import` loads it (re-importing updates definitions, never
progress). Agents take tasks with `task_next` and complete them with
evidence for every acceptance criterion; you follow them with `harness tasks
list` or in harness ui (Work).

A claim holds a task for a lease: 2 hours, or the length asked for with
`lease_minutes` (`task_claim`, `task_next`; at most 1440) or `harness tasks
claim --lease`. Every `task_update` renews it by that same length from now,
and never moves its end earlier. A claim whose lease runs out goes back to
ready. A claim made by an older harness is renewed by 2 hours.

| Command | What it does |
|---|---|
| `harness tasks add --title … [--goal --accept … --depends … --blueprint --type --priority --scope --prefix --id]` | Adds a task by hand with the next free id of the prefix (default: the prefix of the backlog's newest task). `--depends` takes this project's task ids, or `<project>:<task id>` for another registered project's task (its short name, folder name, parent/folder or id, any case; a name two projects share is refused): the task stays in the backlog until that one is done, and goes back if it reopens (its status is read again after 30 s). Backlog files and `task_propose` take the same form. harness ui: Work › Tasks › New task, whose dependency search offers the workspace's other projects' open tasks. |
| `harness tasks blueprints` | The blueprints (formerly milestones): what each group of tasks is for, its exit criteria and progress. `harness tasks list --blueprint M5` and the agents' `task_next` take one blueprint's tasks. The former names (`tasks milestones`, `--milestone`, the backlog keys `milestones:` and `milestone:`) are still accepted. harness ui: Work › Blueprints, where blueprints are also created, edited and removed (with their tasks moved or deleted). Listed in the order the author gave them in harness ui (drag a blueprint, or use its up and down arrows: its header in Work › Tasks while all blueprints are shown, or its card in Work › Blueprints), then the ones not yet placed in the backlog's order; a new blueprint, by any route, is placed first; each placed one has `order` in `--json` and in `task_blueprints`, which agents list them with. |
| `harness tasks blueprints add [--id --title --goal --exit … --notes --color]` | Adds a blueprint: the next free id (M17 after M16, or BP-001) and the name "New blueprint" unless given, and the first of the 16 colours no other blueprint uses unless `--color` names one (teal, orange, blue, rose, green, violet, amber, cyan, pink, lime, indigo, red, fuchsia, yellow, slate, purple). |
| `harness tasks blueprints edit <id> [--title --goal --exit … --notes --color]` | Restates a blueprint; what is not given stays, `--exit ""` clears its exit criteria. Its id stays. `--color` sets its colour on harness ui's Board and in Work › Tasks; an unknown colour is refused. |
| `harness tasks blueprints remove <id> [--tasks move/delete --to <blueprint>]` | Removes a blueprint. One with tasks needs `--tasks move` (to `--to`, or to no blueprint without it; `--to` alone moves too) or `--tasks delete`, which is refused while an agent holds one of them; tasks elsewhere lose their dependencies on deleted ones. |
| `harness tasks export [file]` | Writes the tasks the backlog file lacks (added by hand, approved proposals, tasks made from findings) at the end of its `tasks:` list; the rest of the file is kept as it is. A missing file is written whole. |
| `harness tasks proposals [--status]` | The tasks and blueprints agents proposed (`task_propose`, `task_blueprint_propose`). `harness tasks approve <id>` makes the task, or makes or restates the blueprint (a new one gets the next free id); `harness tasks reject <id> --note …` closes the proposal. harness ui: Work › Inbox, where a proposal can be restated before it is approved. A proposed task's blueprint is matched by id or title when the task is approved, so tasks proposed with a new blueprint (named by its title) join it whichever is approved first; with no match, the blueprint is created with the next free id. A new blueprint whose title a blueprint has already asks whether to merge into that one (it is restated, its id and tasks stay) or create a separate one: `--same-name merge` or `--same-name new`, without which it is refused. An agent whose work was already approved outside harness passes `approved_by` (the approver) to `task_propose` or `task_blueprint_propose` (with `same_name` for a blueprint titled like an existing one): the proposal is approved at once, recorded as decided by `external: <approver>`, and shown as "approved externally by …"; anything an Inbox approval would refuse is refused and nothing is created. |

Each task's audit trail (`harness tasks show <id> --events`) says how it
was made: imported, added with `harness tasks add`, added in harness ui, or
proposed by an agent and approved by you. A ready or backlog task can be
edited in harness ui (Work › Tasks, Edit…); the edit is recorded as a
`definition_updated` event with you as its actor. An agent may edit a
ready or backlog task (no other) with `task_edit`, recorded the same way
with the agent as its actor; a changed `depends_on` may move the task between
backlog and ready, and the answer gives its status. An agent deletes a task with `task_delete` only
when you ask, quoting your request (refused, like harness ui's delete,
while the task is claimed or other tasks depend on it). Removing a blueprint in
harness ui records a `moved` event on each task it moves, and a
`dependency removed` event on each task that lost a dependency on a task
deleted with it; the deleted tasks' own trails go with them.

With the Claude Code or Codex hooks installed, a task lists the agent
sessions that claimed, updated or completed it (Work › Tasks, `task_get`),
with what each used: tokens by kind (input, cache read, cache write,
output, reasoning), the models, the active time (the turns, not the idle
time between them) and an API-equivalent price, with the task's totals and
the wall time from its first claim to its completion. harness reads them
from the clients' own transcripts on your machine (Claude Code's
`~/.claude/projects`, Codex's `~/.codex/sessions`; `CLAUDE_CONFIG_DIR` and
`CODEX_HOME` are honoured), counts and times only, never content, and
reads on from where it stopped on every `harness sync` and whenever a
task's page opens. A session that worked on several tasks is shared out by
time: a task gets what the session used after its previous task's last
event, up to its own last event (or up to now while it still works on it).
The price is what the same tokens would cost through the API at harness's
price table (current Claude models and the models Codex offers; others under
`[pricing."<model>"]`, see Configuration), not what a subscription pays; a
model without a price shows its tokens only. The table holds the providers'
standard prices, without long-context, fast mode, batch or regional rates.

Claude writes its prompt cache for 5 minutes or for 1 hour, and the 1-hour
write costs more (2 times the input price instead of 1.25 times). harness
prices each at its own rate and shows how much was written for 1 hour. Usage
that does not say, such as all usage read by harness 0.24 or older, is priced
at the 5-minute rate.

A model without its own price takes the longest entry its name starts with.
That is another model's price, so it is marked as an estimate and names the
entry: `$1.50 API-equivalent (estimate: claude-opus-5-9 priced as
claude-opus-5)`. A total with such a price in it is marked too. In JSON
(`task_get`), `cost_estimates` lists each `model` and the entry it was
`priced_as`. The same model under a dated or alias id
(`claude-haiku-4-5-20251001`, `-latest`) is no estimate. To replace an
estimate, add the model under `[pricing."<model>"]`.

**Agents started from harness ui.** A task's Agent sessions › Start an agent
runs Claude Code or Codex on the task in an agent host, `harness-agents serve`,
started detached beside `harness`:

- Claude Code runs with stream-json input and output and asks harness for
  tool permissions (`--permission-prompt-tool stdio`); Codex runs as
  `codex app-server`. Whatever needs your approval waits in the panel for
  Allow or Deny.
- The **Model** box lists the agent's models from harness's model catalog:
  Default (the agent's own default, named when known), then the models by
  name (the id in the tooltip), then Other… for any id; the start accepts
  any id, and the session marks one the list does not name. The catalog is
  one file per machine, `agent-models.json` beside the global configuration
  (every project and browser shares it). It is filled from what the agents
  report: Codex's app-server `model/list` and Claude Code's answer to the
  stream-json `initialize` request (its documented aliases sonnet, opus and
  haiku if a version gives no list), plus the models the agents'
  transcripts recorded (marked seen). Every session started from harness ui
  refreshes its agent's list from its own handshake; opening the dialog
  refreshes a list that is empty or older than 24 hours with a short probe
  of the CLI in the background (no session, no turn, at most 30 s), and the
  dialog shows the list it has meanwhile. A failed refresh keeps the last
  list and says so quietly under the box. Sessions started elsewhere add
  only the models their transcripts record: an MCP client does not tell
  harness its models.
- The **Permission mode** box decides how much it may do without asking; its
  choices follow the agent, and Auto is the default for both. Claude Code:
  Auto (`--permission-mode auto`: what it judges safe runs, the rest asks),
  Manual (every tool that needs permission asks), Accept edits, Plan (reads
  and plans only) and Bypass permissions (unsafe: nothing asks). Codex: Auto
  (approval policy `on-request`, sandbox `workspace-write`: Codex decides when
  to ask, so the sandbox is what contains it), Manual (`untrusted`: commands
  it does not know to be safe wait for you), Read only (sandbox `read-only`)
  and Full access (unsafe: approval policy `never`, no sandbox). A resumed
  session keeps the mode it started with; the session shows its mode.
- The client gets `HARNESS_TASK_ID` in its environment and is recorded on the
  task as started by harness.
- The panel shows its messages, tool calls, approvals and turns live (over
  `/api/events`, polling while that is offline). Send starts a turn; Stop
  interrupts the running one (neither client can pause a turn, so pause is
  Stop, then a new message or Resume); Allow and Deny answer a permission
  request; Close ends the session. An ended session resumes with a new
  prompt in a new host.
- A host closes its session after an hour without a turn. Its state and log
  stay in `.harness/agents/` beside the project database; commands reach it
  through a named pipe open to your user only.
- `HARNESS_CLAUDE_COMMAND` and `HARNESS_CODEX_COMMAND` name the client when
  it is not on PATH as `claude` or `codex`; `HARNESS_AGENTS_PATH` names the
  host when it is not beside `harness`.
- The **Agent** box offers only the agents harness ui finds: the command
  above on its PATH (it looks again every 30 seconds and before a start).
  With neither found, Start an agent is disabled and says how to install
  one or which variable to set; harness ui reads PATH and the variables when
  it starts, so restart it after installing.

## harness ui

The release executable embeds the browser application. Open the displayed local URL
to use it; no separate UI directory is required.

The default listener is `127.0.0.1:17477`, or `HARNESS_UI_ADDR` when that is set (a loopback address, as for `--addr`). Use `--addr` to override it and `--no-open` to leave the browser closed.

`harness ui` holds the console until Ctrl-C.

`harness ui --detach` starts it in the background, waits until it answers,
prints its address, its log file and how to stop it, opens the browser
(unless `--no-open`) and returns. The server goes on when the console closes.
It has no window.

- If a harness ui already serves the address (one started earlier, in a
  console or by the desktop app), it says so, starts nothing and exits 0.
- If it cannot start (another program holds the port, the server exits, or
  it does not answer within 60 seconds) it exits 1 with the reason, the
  command and the log's last lines, and leaves no process behind.

`harness ui --stop` ends the background server on the address (give the same
`--addr`). It asks the server to stop and, if it has not after 10 seconds,
ends its process. The agent sessions and shared provider servers it started
go on. With no harness ui on the address it says so and exits 0. A harness ui
started without `--detach` is left running (exit 1): stop it with Ctrl-C in
its console, or close the desktop app that started it.

One background server runs per address. Its files are in `ui-servers` beside
the global configuration: a lock it holds while it runs, a record of its
process and its log. `--stop` never chooses a process by the port alone: it
acts only while the lock is held, and ends a process only when both its id
and its start time are the recorded ones, so a record left by a crash or a
restart of the computer harms nothing. `--detach` and `--stop` need a port
other than 0.

`GET /api/version` tells whether harness ui serves an address:
`{"app":"harness ui","version":"0.21"}`. It reads no project and starts
nothing, so it answers at once, even while the project list is still being
read. Releases before 0.21 do not have it.

`GET /api/projects` and `GET /api/workspaces` wait up to a second for the
projects' states. With `?wait=0` they answer at once, each project with its
state as last read, or `checking`: harness ui shows the names with that.

The desktop app asks for the version before anything else:

- **harness ui answers:** the app uses it and leaves it running when it
  closes. It recognises a harness ui from before 0.21 too.
- **Something listens but has not answered yet:** the app says so and waits
  up to 60 seconds. It does not start a second harness ui.
- **Another program answers:** the app says so and starts nothing.
- **Nothing listens:** on a local address the app starts
  `harness ui --no-open`, waits up to 60 seconds for its answer, and stops it
  when it closes. If two apps are opened together, both use the harness ui
  that got the port.

`harness ui` opens a local page (loopback only, nothing leaves the machine)
over every project on this machine: overview, knowledge (with the Inbox of
proposals to approve), work, how harness serves the agents and what to
change so it serves them better, architecture findings, health, and the
Docs. How harness itself performs (relevance per provider, latency) is the
harness developer's, from opt-in telemetry, and not part of harness ui.
Changes made there (approving proposals, adding knowledge, sharing it with
the team or withdrawing it, creating,
editing, moving or deleting tasks and blueprints, marking findings,
workspace membership, shared servers, Fix it) are recorded as yours.

You are recorded as `human:<who>`, in harness ui and in the CLI alike
(`harness tasks`, `harness memory`, `harness proposals`). `<who>` is the
first of these that is known:

1. **Git's `user.email`** for the project, as `git config user.email` gives
   it there: local, worktree, global and system configuration, with
   `include` and `includeIf` files. For a workspace (its knowledge and
   findings), harness uses the first member project that is in Git.
2. **Git's `user.name`**, when Git has no email.
3. **The email the operating system has for you**, when the project is not
   in Git or Git knows neither. On Windows this is your work or school
   account (the user principal name of a domain or Entra ID sign-in). If
   there is none, it is the Microsoft account signed in to Windows, but
   only when exactly one is. Linux and macOS offer none.
4. **Your operating system account**: `DOMAIN\user` on Windows, the user
   name elsewhere.

If none of these is known, you are recorded as plain `human`. Knowledge
at the user level belongs to no project, so it starts at step 3.
harness keeps Git's answer while the configuration files it read are
unchanged, so a change to them applies to your next action.

## Troubleshooting

- **Start with `harness doctor`** in the repository: every problem comes
  with a fix. `harness doctor --all` checks every project on the machine.
- **Agents do not use harness:** check that `CLAUDE.md` holds or imports the
  harness section (`harness instructions`), that the MCP server is installed
  for the client (`harness install`), and restart the client. The
  session-start hook (`harness hooks install --kind claude-code`) reminds
  agents at each session.
- **A duplicate project in the list:** `harness projects` shows both;
  `harness doctor` in the repository shows the right ID; `harness projects
  forget <the other id>` removes the extra one (the real one registers
  itself again at the next sync anyway).
- **Garbled letters from harness in PowerShell:** harness writes UTF-8 to a
  file or a pipe. PowerShell reads a program's piped output with the
  console's code page, so set
  `[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)` (in your
  profile, to keep it) before piping, for example to `ConvertFrom-Json`.
  Windows PowerShell 5.1 needs it for `>` too, and
  `$OutputEncoding = [Text.UTF8Encoding]::new($false)` for text piped into
  harness.
- **Slow or empty C# answers:** an empty answer's `note` says when no symbol
  has the name. The first question after an edit or a load is slow, because
  the server loads and compiles the solution again (10 to 20 s on a solution
  of 21 projects); the next ones are not. See roslyn-backed-mcp under
  Providers.
- **codebase-memory does not start on Windows with Codex installed:**
  codebase-memory-mcp (0.10.8 and later) creates its coordination endpoint
  under `%LOCALAPPDATA%` and refuses to start when a folder on that path
  grants write access to anyone but you, SYSTEM or Administrators. Codex's
  sandbox grants the local group `CodexSandboxUsers` (and sometimes
  AppContainer or orphaned SIDs) Modify on your profile and `AppData`, so
  every codebase-memory call fails with `secure CLI coordination could not
  be created` ([codebase-memory-mcp#2023](https://github.com/DeusData/codebase-memory-mcp/issues/2023)).
  Set `CBM_RUNTIME_DIR` to an owner-only folder outside the profile;
  `CBM_CACHE_DIR` alone does not help, it moves the indexes, not the
  coordination endpoint. In PowerShell:

  ```powershell
  New-Item -ItemType Directory -Force C:\cbmrt
  icacls C:\cbmrt /inheritance:r /grant:r "${env:USERNAME}:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F"
  [Environment]::SetEnvironmentVariable('CBM_RUNTIME_DIR', 'C:\cbmrt', 'User')
  ```

  Then restart every client that runs codebase-memory (Claude Code, Codex,
  editors, harness ui): the variable must reach every codebase-memory
  process, as a persistent user or machine variable or in the `env` block
  of each client's MCP entry. `harness doctor` checks this on Windows
  (check **codebase-memory-runtime**, skipped without Codex's sandbox or the
  provider) and names the folder and principal that are in the way;
  harness ui shows it on the provider's card and `provider_status` under
  `configuration`, and a failed start or call carries the same hint.
  harness has no automatic fix: it would change ACLs and environment
  variables.
- **Windows:** use Windows Terminal, PowerShell or cmd for the wizard; Git
  hooks need Git for Windows; shell completion is PowerShell's
  (`harness completion install`).
