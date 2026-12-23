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
the types of the C# files whose hash changed since they were last asked,
`batch` types at a time (4), for at most `[architecture.mutations] timeout_ms`,
and only while a running server holds the workspace; it never starts one. A
file is stored once all its types are answered, in
`metrics/<project id>/mutations.json` with its hash, so a later sync goes on
with the rest. Callers are counted as of the time the file was asked: a new
caller elsewhere shows when the member's own file changes. A server without the
tool fails the question with a fix (update it), and the measurement says so.

`SideEffectsReader` turns members into findings at the level
`[architecture.mutations]` gives their scopes, the highest winning: by default
`io`, `network`, `process` and `database` are `info` and `field` and
`collection` are `off` (listed, no finding). A finding is keyed by
`path#Type.Member`, says what the member writes to and how many places outside
its type call it, and points at its line.

## In harness ui

`/api/projects/{id}/side-effects` answers the state (`ready`, `partial`,
`waiting`, `failed`, `unavailable` without a provider that has the tool, or
`off`) with a reason and a fix, when unavailable the provider switch that would
help (`enable`: the tool and the global configuration file; absent when `dnx` is
not found or the project's own table replaces the machine's), the counts per scope with their levels, and the
members ordered by level, outside callers and place, paged with `offset`,
`limit` and `more` and filtered by `scope`. Architecture › Side effects
(`#/p/<id>/architecture/side-effects`) loads it only once shown, reloads it on
sync and findings changes keeping its rows, filters by scope with chips, opens
a member's line, and says why nothing is listed.
