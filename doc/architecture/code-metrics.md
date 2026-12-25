# Code metrics

Cyclomatic complexity findings (blueprint `Metrics`) come from two sources.
Harness counts complexity lexically from the tokens its clone extractor already
reads, on every sync. For C#, syncs can replace those counts with exact values
that the `roslyn-backed-mcp` provider measures from the workspace it already
holds (TASK-0245). Exact values used to come from a Windows-only background
worker that ran `Microsoft.CodeAnalysis.Metrics`' `Metrics.exe` (TASK-0040,
TASK-0041). TASK-0245 removed that worker.

## Exact values from Roslyn-Backed-MCP

The pack's `[complexity]` table maps the server's `get_complexity_metrics` tool.
By default (`[architecture.complexity.metrics] enabled = true`), C# files are
measured after a sync:

- **Which files:** the files the lexical counter reads, that is `.cs` files that
  are not tests, generated or vendored. A file keeps the values stored for it
  while its content (SHA-256) stays the same. Only new and changed files are
  asked again.
- **In the background:** the sync hands the project to the machine's one
  background measurer and returns ([Side effects](side-effects.md) describes
  it, TASK-0301). That starts a server when none runs, asks within its rate
  limit and takes the findings again when it is done. Until then files keep
  their lexical count.
- **Batches and time:** ten files go in one call, with `filePaths` and
  `limit = 1000`. Version 5.5.0 has no paging, so an answer of 1000 items is
  split in half and asked again. `timeout_ms` (default 120 s) only bounds a
  sync of a program that cannot start the measurer (harness as a library): it
  measures by itself, from a running server only.
- **Storage:** the values are stored beside the global configuration in
  `metrics/<project id>/complexity.json`, per file with its hash and the source
  (provider, tool and pinned version). Values from another source or version are
  measured again. The first save deletes what the Metrics.exe worker left: its
  `runs/`, `worker.json`, `report.xml`, `worker.log` and the
  `tools/metrics-5.6.0` cache.
- **Status:** doctor's `metrics` check and provider_status's
  `complexity_metrics` report one of these states: `ready`, `partial` (how many
  files are exact, and why the rest wait), `waiting` (nothing measured yet) or
  `failed` (the server's error; doctor warns). The coverage entry for
  `arch.complexity` lists `roslyn-backed-mcp` and, until all files are exact,
  says so in a note.

On this repository (commit e35190e, 724 tracked `.cs` files, tests included),
loading the solution with `prewarm` took 28 s. Measuring every file took 20.7 s
in batches of 10, giving 11953 members. Batches of 40 took 10.6 s, but three of
their answers reached the 1000-item limit. `Metrics.exe` took 55 s for the 16
projects and reported 11825 members.

### Joining measured and counted members

The server gives the line where a declaration starts, its attributes included;
the lexical counter gives the line of the member's name. A counted member is
joined with the measured member of the same file and name (`Type.Member`;
constructors, `.ctor` to the server, become `Type.Type`) that starts closest at
or before its line, at most 60 lines earlier. That also tells overloads apart.
Members only the server reports, mostly properties, are added.

## Counting rules

Harness follows the server's rules, so a member keeps its level when exact
values replace the count or drop out:

- **Adds one:** `if`; each `case` label; each switch-expression arm (the
  discard `_` included); each `catch`; `for`, `foreach`, `while` (a
  `do … while` counts once); `?:`; `??`; `&&`; `||`.
- **Adds nothing:** `?.`, `?[`, `??=`, exception filters (`when`), pattern
  `and`/`or`, `default:`.

Lambdas and local functions count toward their containing member. Branches
inside interpolated-string holes count too: `$"{(a ? 1 : 0)}"` adds one. The
lexer reads strings nested inside a hole (`$"{(a ? "x" : "y")}"`), which it used
to end at the inner quote. It tells a conditional index `a?[i]` from a ternary
followed by a collection expression (`a ? [x] : y`) by the space after `?`.

`Metrics.exe` counted differently: `?.` added one, while switch-expression arms
and `catch` added nothing. Until TASK-0245 the lexical counter followed those
rules.

| On this repository | Members joined | Same value | Same band | Mean difference |
| --- | --- | --- | --- | --- |
| Server against `Metrics.exe` | 7941 | 51.8% | 98.6% | 0.73 |
| Server against the old lexical rules | 4661 | 73.1% | 97.7% | 0.60 |
| Server against the lexical rules now | 4647 | 96.9% | 99.8% | 0.04 |
| `Metrics.exe` against the old lexical rules | 4836 | 97.3% | 99.7% | 0.04 |

The largest differences between the server and `Metrics.exe` are switch
expressions that only map values: a flag-mapping switch scored 57 against 7. In
`src/`, the server's values give 305 notes, 10 warnings and 1 problem; those of
`Metrics.exe` give 281 notes and 4 warnings.

Two kinds of difference remain between the server and the lexical count:

- **Deconstructing `foreach`:** the server does not count
  `foreach (var (a, b) in …)`, so harness counts one more on 112 members.
  Harness counts it as any other loop.
- **A ternary whose branch is a lambda:** `x ? path => … : _ => null` reads to
  the lexer as a nullable type, so harness counts one less. This is rare.

## On the board

The architecture page groups complexity findings like other smells (TASK-0039).
The group shows its worst level and opens to the highest values first, with the
rest folded. Chips for problems, warnings and notes, with their counts, filter
the list; each viewer's choice is kept in the browser. A distribution section
loads on its own from `/api/projects/{id}/complexity`. It draws one histogram
per enabled language: bins of five, the thresholds as lines, and a table of
every bin. It counts every function, reported or not, using the exact C# values
the last sync stored.

Below each histogram the five most complex functions are listed; *Load more*
adds the next five while more remain (the endpoint pages each language with
`language`, `offset` and `limit`, and says `more`). A function past the note
threshold carries its complexity finding (TASK-0277): the row shows the task
that finding is linked to, opening its dialog, or offers to make one with the
same `task` finding action as the smells, which can also unlink it. A reload
asks as many functions again as were loaded, so rows and chips stay.

## Platforms

The server runs wherever `dnx` (the .NET 10 SDK or later) does, so exact values
are available on Windows, Linux and macOS. CI runs the real server's test
(`RealRoslynComplexityTests`) with the other tests on each platform. Before
that it ran ten times in a row there, passing 10 of 10 on windows-2025,
ubuntu-24.04 and macos-15 at 6 to 11 s each, so exact complexity is on by default; `enabled = false` keeps C# to the
counts from source. On macOS the server names files under the resolved root
(`/private/var` for `/var`), so a measured path is joined to the file harness
asked for by its end.

## Go, TypeScript and Dart

Go and TypeScript/JavaScript (TASK-0038) use the same reader with gocyclo's
rules and ESLint's `complexity` rules. ESLint 9.39 agreed exactly on all 13
functions of a JavaScript fixture covering each rule. On this repository's
`app.js`, ESLint's values with nested functions folded in matched 155 of 161
functions exactly and 160 in band, and all 57 above 10 were found. The six
mismatches all count too low, because a template literal nested inside another
template's `${}` hole ends the outer string early: the same lexer limitation as
quotes inside C# holes. An anonymous function that is neither named nor inside
a named one (`addEventListener("load", () => …)` at the top of a file) is not
reported. Go was checked against gocyclo's documented rules with fixtures; no Go
toolchain was available to run gocyclo itself.

Dart (TASK-0312) follows ESLint's rules too, with Dart's own forms added: see
the reference's *Dart repeated code and complexity*. No ESLint counterpart
exists to compare with; hand counts of nine functions of a Flutter app
(5 to 37) agreed exactly.

All four languages are counted by default (`[architecture.complexity]
languages = ["csharp", "go", "typescript", "dart"]`; TASK-0230 made TypeScript/JavaScript
default after it proved stable). A project that lists only `csharp` and `go`
leaves the others out.
