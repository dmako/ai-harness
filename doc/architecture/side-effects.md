# Side effects

The `side-effect` findings (TASK-0283) name C# members that change state beyond
their result, so that a caller, a test or a refactoring knows what else a call
changes. They come from one source tool: Roslyn-Backed-MCP's read-only
`find_type_mutations` (5.5.0 or later), mapped by the roslyn-backed-mcp pack's
`[mutations]` table like `[complexity]` maps `get_complexity_metrics`
([Code metrics](code-metrics.md)).

## The source tool

`find_type_mutations` answers one type per call. Harness asks by position:
`workspaceId` (the loaded workspace, `{load}`), the file's absolute `filePath`,
and the `line` and `column` of the type's name token (another column answers
`InvalidArgument`); `limit` (100) caps the members. The answer has the type's
`fullyQualifiedName`, `mutatingMembers` (each with `name`, `kind`, `filePath`,
`line`, `mutationScopes` and `externalCallers`, whose `callerPhase` says
`PostConstruction` or construction), `hasMore` when the limit cut it, and
`totalMutatingMembers`. The scopes are `FieldWrite`, `CollectionWrite`, `IO`,
`Network`, `Process` and `Database`. A static class, or a record with only
init properties, answers no members; a type the workspace does not know
answers `NotFound` and is left out. `RoslynMcpContractTests` keeps every
argument and field the pack uses checked against the pinned version, and
`MutationsPackTests` replays answers recorded on this repository.

## In a sync

`MutationTargets` reads the types from source: each class, record and struct
declared at the start of a line, with its name's line and column; static
classes, interfaces, enums and comments are skipped. `SideEffects` asks about
the types of the C# files whose hash changed since they were last asked. The
sync itself asks nothing: it hands them to the background measurer (below). A
file is stored once all its types are answered, in
`metrics/<project id>/mutations.json` with its hash, so a later sync goes on
with the rest. Callers in other files are followed as described below. A server
without the tool fails the question with a fix (update it), and the measurement
says so.

## Callers in other files

A changed file may add or remove callers of members declared elsewhere
(TASK-0338). `SideEffectsPlan` finds the types it may affect from the text of
the sources (`CallerIndex`), without asking the server. The tool counts only a
member accessed through an instance of its type (`store.Save()`,
`store.Name = ""`), so a call it counts always has the member's name after a
dot. For each type that has members, the store keeps a digest (`callers`) of
the code its callers were counted in:

- the content of every `.cs`, `.razor` and `.cshtml` file, tests included, with
  the name of one of its members after a dot (comments and strings count too);
- the lines of every other file that name the type, since they may decide what
  a receiver elsewhere is (`Store Create()`, `class Files : Store`);
- the content of the type's other files when it is partial.

Only files whose project is the type's or references it, directly or through
others, take part (`ProjectReach`; a project that cannot be read reaches all).
A type whose digest is no longer the stored one is asked again: one question,
which answers all its members. The digest is compared, not a list of changes:

- An added, changed, deleted or renamed file and a new project reference all
  show. After switching to a branch and back, what was not asked on the branch
  is current again without a question; one state is kept, so what was asked
  there is asked again.
- What waits is in the store, so it survives a restart, a stop and further
  syncs, and each answer is saved for good: nothing starts over. A sync while
  the measurer works adds only what it affects.
- An answer counts as current only if no file that may matter was written,
  added or removed while it was asked. Otherwise its counts are shown and it
  waits for the next sync or Ask now.
- A changed file keeps its last answers under `waits` until all its types are
  answered, so no row goes missing meanwhile. Findings are taken from the last
  answers too; a caller count never decides whether there is a finding, or its
  level.

**Cost.** Replayed over the last 150 commits of this repository before
95b107e, of which 123 change C#: a commit has the callers of 118 types counted
again at the median, 228 at the 90th percentile and 286 at most, of 415 types
with members. The types of the changed files themselves, asked before too, are
21, 105 and 673. (Counted with today's members for the older commits too.) The
measurer gets through about 2 questions a second, so the callers of a typical
commit take about a minute in the background, and of the largest about two and a
half. A store of an older harness has no digests: it keeps its counts and has
every type with members asked once (416 questions, 207 s here). Reading the
sources for the digests takes a sync about 0.1 s more: 3.7 s instead of 3.6 s
for a commit of one file (medians of 7).
Following 23 of these commits one after another with the real server ended in
the same 1469 members and counts as asking everything anew.

**What is still missed.** The tool itself does not count calls with `?.`,
properties set in an object initializer, calls through an interface or a type
parameter, unqualified calls from a derived class, and calls the source does
not write (`foreach`, `using`, `await`, operators, `Add` of a collection
initializer). Harness does not see a count change when nothing but the binding
changes: a receiver whose type changes through `var` or type inference by an
edit in a file that has neither the member after a dot nor the type's name, a
global using or an alias, an overload that takes over a call, a compilation
symbol, a package update, generated code and files outside the repository. Such
a count is right again once a file with the member's name, or the type's own
file, changes.

## The background measurer

A server takes minutes to answer for a large solution, answers a limited number
of calls a minute, and often does not run when a Git hook syncs. So exact
complexity ([Code metrics](code-metrics.md)), side effects and unused symbols
(dead code, TASK-0322) are asked by one background process per machine (TASK-0301), the hidden command `harness
providers measure`:

- **Queue:** a sync with files that wait (`harness sync`, a Git hook, Sync now,
  `harness migrate`), a workspace loaded with Start in harness ui or `harness
  doctor --fix workspace`, and Ask now on the page write
  `measuring/<project id>.request` next to the global configuration and return
  (`BackgroundMeasuring`, `MeasureQueue`). Several requests of a project are one
  file. It becomes `.taken` while the project is measured; after a crash or a
  restart of the computer the next measurer takes it up again. `.cancel` stops
  it (Stop on the page).
- **One process:** `BackgroundMeasurer` holds `measure.lock`; a second one ends
  at once. It takes one project after another and ends when none waits. One of
  another harness version is asked to stop, so an updated harness goes on with
  its own rules; it waits until the lock is free, also once the old one's record
  is gone. A sync that finds a measurer being started waits for that start, and
  starts one itself if the other has already ended. On Unix it has its own
  session and none of the caller's descriptors, so a Git client that reads a
  hook's output is not kept waiting.
- **Servers:** the project's shared server is started when none runs, and
  stopped when the project is done. Whose a server is, its broker knows, not the
  measurer (TASK-0348): the measurer starts one with `--measuring`, and it stays
  the measurer's (`measuring` in its record) until someone else calls a tool or
  asks a question, or the user restarts it. Syncs and the measurer begin their
  connections with `notifications/harness/own-work` and do not count. When a
  project is done, `ProjectMeasurer` sends `stop-measured` to every server
  recorded as a measurer's. The broker decides under the lock its connections
  join by: it stops only its measurer's server, with nobody connected or just
  connecting. So a pass over many projects holds one server of its own at a
  time, within its `memory_mb`.
- **A measurer that is killed** leaves its server running and still marked. The
  next one connects to it and stops it. When none follows, the broker stops by
  itself after 5 minutes without a connection (`ProviderLimits.MeasurerGone`),
  also when the measurer was killed before it connected. No process id decides:
  a killed process's pipe is closed by the system, and the broker is asked on
  its own pipe. A server someone else has used is left to `idle_minutes`, and
  `harness providers sessions` says which ones are the measurer's. A broker or
  measurer of an older harness knows no mark: its servers are never stopped
  this way, and an older measurer's calls make a marked server anyone's.
- **Pace:** Roslyn-Backed-MCP 5.5.0 keeps the times of the calls it answered in
  the last window, all sessions together, and refuses the next one at the
  limit; refused calls are not counted. `MeasurePace` reads the limit and window
  from the provider's `env` (the server's defaults, 120 in 60 s, when unset) and
  takes half, evenly spaced; the other half is the agents'. After a refusal it
  asks nothing for a whole window, then asks only the refused question again. A
  refusal is never a failure.
- **Agents first:** its calls are marked as background, so the shared server's
  broker holds a new one back while a question of any process is open, for at
  most 5 minutes a call ([Providers](providers.md)).
- **Dead code:** one question, asked before the others (`DeadCodeReadings`).
  The answer is stored in `metrics/<project id>/dead-code.json` with a hash of
  the C#, solution, project and build files and of the provider's command; it
  is asked again only when that hash changed. A sync takes the findings from
  the stored answer while the hash matches, and else leaves the findings and
  their marks as they are until the measurer has the new answer. It used to be
  asked in the sync itself, just after the change that makes the server load
  and compile the solution again: 24 of 54 recorded calls took over 5 s, up to
  57 s, and agents' questions waited behind them.
- **Failures:** a project whose measuring breaks off with an error (its database
  is locked) is tried once more after the others, then waits for the next sync;
  `measure.log` says why. A question that fails is asked once more, then left
  out. More failures in a row than can be under way at once (plus three) end the
  project as `failed`, and so does a workspace that does not load. A server
  someone stopped is not started again: the rest waits for the next sync.
- **Results:** answers are saved every 5 seconds and at the end, so stopping
  loses little. Windows replaces no file that is open, so a save waits up to a
  second for a reader (harness ui, a sync) to finish (`StorageFiles.Replace`).
  When the project is done its findings are taken again. `measuring/measure.log`
  has the files, calls, seconds and refused calls of each project of the last
  run.

A program that uses harness as a library starts no process: there a sync asks by
itself, from a running server only and for at most `[architecture.mutations]
timeout_ms`.

Measured on a clone of this repository (commit 11f5a9a, Windows, 24 logical
processors, native build, no session open and no server running before): the
sync took 17 s and returned. One background pass then asked all 603 files for
complexity (61 calls) and all 509 files with their 1631 types for side effects
(1631 calls): 1692 calls in 561 s with no refusal, about 180 a minute against
the 200 the measurer may take of the pack's 400. Meanwhile a
session asked the same server about 110 callers and impact questions; none was
refused and most took under a second. The slow ones took 6 to 19 s on an idle
server too, and up to about twice as long while the types were asked (one 32 s).
The
pack's limit stays at 400: raising it would mostly let the background ask
faster, and nobody waits for it.

Measured on a clone of this repository with a warm shared server (commit 14f35d1 before TASK-0322, Windows, side
effects and complexity off), the same seven questions asked one after another by one session. "After a commit" is while
the sync of a commit that edits one C# file runs:

| Question | Before, warm | Now, warm | Before, after a commit | Now, after a commit |
| --- | --- | --- | --- | --- |
| callers, full name (asked first) | 0.04 s | 0.02 s | 20.5 to 22.8 s | 19.7 to 20.3 s |
| impact `LookupAsync` | 4.0 s, empty | 0.7 s | 17.6 s, empty | 4.8 to 6.2 s |
| impact `WriteAtomically` | 3.8 s, empty | 1.6 s | 4.3 to 4.9 s, empty | 1.6 to 3.0 s |
| impact `ParseUrl` | 3.3 s, empty | 0.7 s | 3.7 to 4.0 s, empty | 2.0 to 3.8 s |
| callers `GoDates.Parse` | 3.6 s, empty | 0.9 s | 4.1 to 4.5 s, empty | 2.2 to 5.3 s |
| references `PackageSourceProblem` | 8.3 s, empty | 2.5 s | 10.2 to 10.6 s, empty | 2.0 to 4.4 s |
| callers of an unknown name | 3.5 s | 0.3 s | 3.7 to 4.0 s | 0.4 to 0.6 s |
| the sync itself | | | 36 s | 6 to 7 s |

## Findings

`SideEffectsReader` turns members into findings at the level
`[architecture.mutations]` gives their scopes, the highest winning: by default
`io`, `network`, `process` and `database` are `info` and `field` and
`collection` are `off` (listed, no finding). A finding is keyed by
`path#Type.Member`, says what the member writes to and how many places outside
its type call it, and points at its line.

## In harness ui

`/api/projects/{id}/side-effects` answers the state (`ready`, `measuring`,
`partial`, `waiting`, `failed`, `unavailable` without a provider that has the tool, or
`off`) with a reason and a fix, whether the rest can be asked now (`askable`), when unavailable the provider switch that would
help (`enable`: the tool and the global configuration file; absent when `dnx` is
not found or the project's own table replaces the machine's), the counts per scope with their levels, and the
members ordered by level, outside callers and place, paged with `offset`,
`limit` and `more` and filtered by `scope`. Architecture lists Side effects only
for a project with C# code: the structure answer's `has_csharp` says whether a
file passes `MutationTargets.Reads`; without one the address shows Structure.
While callers are counted again, `updating` says so in all
and per row: the rows keep their last counts and place, marked *updating* (*may
be outdated* when nothing is measuring), and the reason says why. Architecture ›
Side effects
(`#/p/<id>/architecture/side-effects`) loads it only once shown, reloads it on
sync, findings and measuring changes keeping its rows, shows a progress bar and
**Stop** while the measurer works (no bar when only callers wait) and **Ask now** or
**Ask again** when files
wait or asking failed (`POST /api/projects/{id}/measuring`), filters by scope with chips, opens
a member's line, and says why nothing is listed.
