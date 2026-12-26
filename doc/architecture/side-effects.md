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
with the rest. Callers are counted as of the time the file was asked: a new
caller elsewhere shows when the member's own file changes. A server without the
tool fails the question with a fix (update it), and the measurement says so.

## The background measurer

A server takes minutes to answer for a large solution, answers a limited number
of calls a minute, and often does not run when a Git hook syncs. So exact
complexity ([Code metrics](code-metrics.md)) and side effects are asked by one
background process per machine (TASK-0301), the hidden command `harness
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
- **Servers:** `ProjectMeasurer` notes whether the project's shared server
  already runs. If not, it starts it, and stops it when the project is done
  (`stop-unused`: the broker refuses while a client is connected). A server that
  ran before, or that an agent uses by then, is left alone. So a pass over many
  projects holds one server of its own at a time, within its `memory_mb`.
- **Pace:** Roslyn-Backed-MCP 5.5.0 keeps the times of the calls it answered in
  the last window, all sessions together, and refuses the next one at the
  limit; refused calls are not counted. `MeasurePace` reads the limit and window
  from the provider's `env` (the server's defaults, 120 in 60 s, when unset) and
  takes half, evenly spaced; the other half is the agents'. After a refusal it
  asks nothing for a whole window, then asks only the refused question again. A
  refusal is never a failure.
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
Architecture › Side effects
(`#/p/<id>/architecture/side-effects`) loads it only once shown, reloads it on
sync, findings and measuring changes keeping its rows, shows a progress bar and
**Stop** while the measurer works and **Ask now** or **Ask again** when files
wait or asking failed (`POST /api/projects/{id}/measuring`), filters by scope with chips, opens
a member's line, and says why nothing is listed.
