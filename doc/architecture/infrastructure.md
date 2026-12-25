# Infrastructure and durable state

Source: [`src/Harness.Infrastructure`](../../src/Harness.Infrastructure).
Infrastructure depends only on Core and implements persistence and operating
system interactions. Its main packages are Microsoft.Data.Sqlite, Tomlyn and
YamlDotNet; package versions are centralized in `Directory.Packages.props`.

## Project lifecycle and configuration

Project discovery handles normal repositories, linked worktrees and explicit
non-repository locations. The machine registry locates known projects and
workspaces. `HarnessStateSession` connects a located project to knowledge, task,
retrieval and diagnostic operations without making read-only requests initialize
state. `init`, `status` and `doctor` share lifecycle services.

Configuration combines global and project TOML, validates fields before merging,
and expands the embedded provider packs. User overrides remain explicit. TOML
reads use generated metadata; syntax-aware edits preserve unrelated client
configuration, comments and values. File editing detects conflicting writes and
rejects malformed text before creating backups or changing files.

## Storage

`Storage/Migrations` contains the ordered nineteen-version SQLite schema.
Migrations run transactionally and check their ledger. Upgrades create recovery
backups, preserve foreign-key enforcement and retain the latest five backups.
Read-only inspection never creates or migrates a database. WAL, foreign keys,
strict tables and bounded busy waits are established on connections.

`Microsoft.Data.Sqlite` uses `DefaultTimeout=-1` so its whole-second managed
retry loop does not override the millisecond `PRAGMA busy_timeout` budget.
Cross-process contention tests protect this behavior on dependency upgrades.

LiteDB was evaluated as a replacement and rejected (TASK-0110): its locking
between processes fails under Native AOT on Linux, it is slower, and it lacks
full-text search. See [the LiteDB spike](../spikes/litedb-spike/README.md).

Memory stores implement history, supersession, retirement and proposals.
Knowledge levels combine project, branch, workspace and wider stores while
preserving provenance. Failed or missing wider stores remain unknown/missing
instead of silently creating new storage.

Task stores implement dependency readiness, lease ownership, rejected-write
atomicity, blueprints, proposals and completion validation. YAML backlogs have
strict fields and explicitly written representation nodes. Export checks for
concurrent file edits; re-import updates definitions without replacing execution
history.

## Synchronization and workspaces

Git discovery reads ordinary references directly for inexpensive MCP requests;
Git processes provide history, diffs and specialized repository operations.
Incremental synchronization tracks files, worktrees, branch/commit transitions
and dirty state. Cancellation or failed work does not publish a partial success.

Workspaces have their own membership/state and connect project evidence without
writing member databases during reads. Searches preserve project/provider
provenance. Light queries avoid optional compiler startup; deep queries may
request it. Dependency, adoption, repeated-code and change-coupling readers cache
physical reads within a request and refresh on subsequent requests.

## Architecture evidence and findings

File readers inspect .NET, JavaScript/TypeScript, Dart and other recognized manifests,
public declarations, imports, configuration and repository history. Static
MSBuild evaluation is bounded and does not load build tasks or execute projects.
Compiler-exact semantics belong to external providers.

`StaticMsBuild` keeps every item type of a project evaluation in evaluation
order, an import's item groups at the point it is imported (TASK-0137): Include
(`;` lists, `@(Name)` lists with their metadata, the `%(FullPath)`,
`%(Identity)`, `%(Filename)` and `%(Extension)` transforms), Exclude, Remove,
Update and the group and item conditions. Wildcards are expanded against the
repository's file list, only for ProjectReference and the item types an `@(...)`
names, never by a directory walk; relative item paths resolve against the
project's directory. A ProjectReference with `ReferenceOutputAssembly=false`
(metadata as an element or attribute, inherited through an item list) is
build-order only: `BuildUnit.build_order` instead of `references`, drawn dashed
in Layers, counted for the `unused` finding, and left out of layers, cycles, layering, test-reference and boundary
rules. A reference still holding `@(` or `$(` after evaluation is reported once
per project as an `unresolved-reference` info finding instead of
`missing-project`.

`BuildReader.Dart` reads a Dart repository from its `pubspec.yaml` files
(`Pubspec`, from YAML events) and the directives at the top of each file
(`DartDirective`), without a Dart SDK. The reference's *Dart and Flutter
structure* describes its units, references and roles; a dev dependency between
packages is a `build_order` reference.

Helm charts are found and rendered by `IHelmRenderer`, harness's own evaluator of
Go templates, and what they render to is linked by `KubernetesReader`: see [Rendering Helm charts](helm.md).

Repeated-code analysis compares functions, normalized structure and statement
sequences, filters generated/test/vendor sources and reports qualified evidence.
Change coupling combines history and provider evidence to suggest missing usual
partners. Layering, service and database guesses remain labeled heuristics.
Coverage gaps do not become negative findings.

Dart is read by its own parts (TASK-0312): `DartLexer` (strings with nested
`${}`, nested comments, symbols, annotations as one token), `DartTokens`
(paired brackets, type arguments, parameters) and `DartDeclarations`, which
walks the file's and each type's declarations in order, so that no constructor
call or closure in a widget tree is taken for one. The clone extractor and the
complexity counter share them. A `=>` body is compared as a block returning its
value and trailing commas are dropped; members are named with their type
(`InfoRow.build`), as widgets of one file each have a `build`. A `?` is a
conditional only when a `:` in the same brackets answers it, which tells it from
nullable types without a parser.

A sync extracts functions only from files that changed (TASK-0105). `CloneCache`
keeps, per repository, one compressed file beside the global configuration
(`cache/clones/<root hash>.bin`) holding each file's extracted functions,
complexity members and branches with the content hash they were read from: the
SHA-256 of the file's bytes, the same hash sync records in its `files` table. A
sync hands the cache those recorded hashes, so an unchanged file is neither read
nor lexed; files sync does not record are read and hashed. A Go file's key also
holds its package's files, since its functions depend on them. The extractor
version and harness's build stamp the file: a new build starts it over, as does
an unreadable file. Findings are the same as from a full extraction; on NM-2
(3,540 files) extraction takes 0.3 s instead of 2-3 s, with a 5.7 MiB cache.

A sync's workspace findings start from what its project read already read of
every member (`WorkspaceEvidenceReader.For`: file lists, texts, builds,
declarations; member-set results such as duplicates are read anew), so each
member is listed and built once per sync. Before computing a workspace, the sync
fingerprints its inputs (`WorkspaceInputs`: harness's build, the global and each
member's configuration, each member's root, HEAD and `git status` paths with
their size and modification time, `.harness/` left out, and the workspace's
decisions and conventions). When the fingerprint equals the one stored beside the
workspace's knowledge (`<knowledge db>.inputs`) with its last findings, they are
kept and the sync says so; any change in any member, synced there or not,
computes them again (TASK-0108).

The project's own findings are kept the same way (TASK-0109): `FindingSets`
fingerprints what they depend on (harness's build, the global and project
configuration, this repository's and its workspace members' HEAD and changed
paths with size and modification time, the file hashes sync recorded, the
constraints, decisions and conventions of the project, its workspaces and the
user, the exact C# complexity, and the configured providers'
executables) and keeps the stored findings when the fingerprint in
`<project db>.findings-inputs` matches and is less than a day old. Providers are
not asked to find out: their answers change only with their index, and a sync
that refreshes a provider (or `harness sync --full`) always computes the
findings. A sync with nothing changed takes about 1 s on ai-harness-cs and NM-2.

The complexity reader counts each function's cyclomatic complexity from the
tokens the clone extractor already holds. It reads no file a second time and
skips the same test, generated and vendor files. A function nested in another
(a lambda, closure, local function, arrow or function expression) counts toward
the one around it. Each language follows its usual tool:

| Language | Follows | One plus each |
| --- | --- | --- |
| C# methods and constructors | Roslyn-Backed-MCP (`get_complexity_metrics`) | `if`, `case` label, switch-expression arm, `catch`, `for`/`foreach`/`while` (do-while once), `?:`, `??`, `&&`, `\|\|`; not `?.`/`?[`, `when`, patterns or `??=` |
| Go functions and methods | gocyclo | `if`, `for`, `case` clause of a `switch` or `select` (not `default`), `&&`, `\|\|` |
| TypeScript/JavaScript functions, methods and named arrows | ESLint `complexity` | `if`, `for`/`for-in`/`for-of`, `while` (do-while once), `case`, `catch`, `?:`, `&&`, `\|\|`, `??`, `?.`, `&&=`/`\|\|=`/`??=` |
| Dart members with a body and variables that are closures | ESLint `complexity` | as TypeScript, with collection `if`/`for`, switch-expression arm (not a bare `_`), `on` without `catch`, `?[`, `?..`, `...?` and `?x` elements; not cascades, `when` or an if-case's `case` |

Branches inside C# and Dart interpolated strings and JavaScript template literals count
too. `[architecture.complexity]` turns each value into a level for the languages
it lists (`languages`, by default C#, Go, TypeScript/JavaScript and Dart; list only
some to leave the others out). By default, 11–20 is a note, 21–50 a warning and 51
or more a problem; below the note threshold nothing is reported. A language's
own table, such as `[architecture.complexity.typescript]`, overrides any of the
three thresholds. A finding names its language. Its key names the member and
not the level, so a changed threshold or value shows the same finding as
changed.

By default (`[architecture.complexity.metrics] enabled = true`), C# members get exact
values from the `roslyn-backed-mcp` provider (TASK-0245). After a sync,
the machine's background measurer (TASK-0301, [Side effects](side-effects.md))
asks the pack's `[complexity]` call (`get_complexity_metrics`) in batches for
the C# files whose content changed, starting the server when none runs. A file keeps its stored values while its content hash stays the same.
The values are stored in one file per project next to the global configuration
(`metrics/<project id>/complexity.json`), never in the repository or the
database. Findings use the measured value of the same member (joined by file,
name and the nearest declaration start at or before its name, with source tool
`roslyn-backed-mcp/get_complexity_metrics`) and add members only the server
reports, such as properties. Files not measured yet keep harness's own count,
and the findings are computed again on each sync until they are measured.
`doctor` and `provider_status` report the state (ready, partial, waiting or
failed) and its fix, and architecture coverage names `roslyn-backed-mcp` under
`arch.complexity`. [Code metrics](code-metrics.md) records the counting rules
and how they compare with the server and the former `Metrics.exe` worker.
[Side effects](side-effects.md) describes the `side-effect` findings asked of
the server's `find_type_mutations` in the same way.

Findings retain snapshots, evidence, drift and marks. Agent proposals remain
pending; approval can create tasks or deliberate-design marks. Task generation
is explicit and preserves the author and source finding.
