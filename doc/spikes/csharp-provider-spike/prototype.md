# Prototype: a Roslyn-Backed-MCP provider beside graphify-csharp (TASK-0231)

The [spike](README.md) recommended prototyping a provider on Roslyn-Backed-MCP 5.2.0. The prototype is the embedded
pack `roslyn-backed-mcp` (`src/Harness.Infrastructure/Configuration/Packs/roslyn-backed-mcp.toml`), served by the
generic MCP provider with four pack-format additions:

- `env`: the server's environment (`ROSLYNMCP_SANCTIONED_ROOTS = "{root}"`);
- `load`: one call per server process (`workspace_load` of the `{solution}` harness finds), whose `workspaceId` every
  later call names as `{load}`; a restarted server loads again;
- `walk` and `depth`: `code.impact` asks `code.callers` again for each caller, four hops, each member once;
- `overloads`: one call that lists the symbols a name stands for. When it lists them, the capability's call is made
  once per symbol, with the symbol's handle in place of the name.

**Recommendation: switch to Roslyn-Backed-MCP for C# answers, but share one server per solution across sessions
first. Remove the graphify-csharp code only after that sharing exists.** Its answers are as good as graphify's or
better, and on ComplexProject only this prototype answers at all. Its cost is one solution load and 0.6–1.7 GB per
server process, and every edit means a full reload. Agent sessions running side by side on a large solution should not
each pay that. See [Recommendation](#recommendation).

## How it was run

Machine and tools as in [measurements.md](measurements.md), on 2026-12-06: Roslyn-Backed-MCP 5.2.0 from a scratch
tool path, and graphify-csharp 0.2.3 through `harness-graphify`, both built from this branch. A script started the
branch's `harness mcp` in the repository, with `HARNESS_CONFIG_DIR` pointing at a scratch global configuration that
enabled only the providers compared. It called `search_project` (`kind` callers, references or impact, `limit` 50,
`debug` true) over stdio. `debug` gives each provider's item count and latency. The script sampled the working set of
the `roslynmcp` process and its children. Each checkout's `git status` (and on ai-harness-cs `git diff`) was the
same before and after.

## ai-harness-cs: the eight TASK-0229 symbols

Callers are counted as distinct calling members, references as locations, the way the spike counted them:

| Symbol | Spike (Roslyn-Backed-MCP) | graphify-csharp | Prototype |
| --- | --- | --- | --- |
| `ComplexityConfiguration.Thresholds` | 5 / 7 | 5 / 7 | 5 / 7 |
| `ConfiguredProviders.Build` | 9 / 15 | 9 / 15 | 9 / 15 |
| `GraphifyDiscovery.FindInput` | 4 / 6 | 4 / 6 | 4 / 6 |
| `ConfigurationLoader.LoadFiles` (two overloads) | 36 / 42 | 37 / 43 | 37 / 43 |
| `FindingSets.ReadAsync` | 14 / 17 | 14 / 17 | 14 / 17 |
| `IProvider.Capabilities` | 20 / 21 | 15 / 27 | 21 / 22 |
| `ComplexityThresholds` (a type) | 13 / 24 | 0 / 16 | 13 / 24 |
| `ConfigurationExample.SetTable` | 5 / 7 | 5 / 7 | 5 / 7 |

The prototype gives the spike's answers. Two rows have one more caller and reference than in the spike, and graphify
has them too: tests this task added (`ConfigurationTests` loads the new pack; `McpLoadAndWalkTests` lists a
provider's capabilities). Where graphify and the prototype differ, they differ as in the spike:

- `IProvider.Capabilities`: graphify counts the declarations that implement the member as references. Roslyn counts
  calls made through an implementing class as callers.
- `ComplexityThresholds`: graphify has no callers for a type. Roslyn counts its constructions, target-typed `new(...)`
  included.
- On a call that spans lines, graphify reports the line where the expression starts and Roslyn the line of the
  member's name: 10 of `LoadFiles`' 43 sites are one line apart.

The first run without `overloads` showed why the step is needed. For `LoadFiles`, `callers_callees` silently answered
only the first overload (34 of 37 callers). `find_references` answered `ambiguous: true` with a list of candidates
instead of references, which harness reported as an error. With the step, both overloads are asked by their
`symbolHandle`.

## Latency, reload and memory

One `harness mcp` process with the prototype only, on ai-harness-cs (22 projects) and ComplexProject (117 projects,
105 loaded; names as in [results/complex-project.md](results/complex-project.md)):

| | ai-harness-cs | ComplexProject |
| --- | --- | --- |
| First question (starts the server, loads the solution) | 31 s | 103 s |
| Warm questions, first round | 39 ms – 1.8 s | 53–660 ms |
| Warm questions, second round | 13–124 ms | 25–56 ms |
| `code.impact`, four hops | 19 s (32 members, first walk) | 357 ms (12 members) |
| First question after an edit | 17.5 s | 73 s |
| Second and third after the edit | 3.4 s, 15 ms | 6.9 s, 66 ms |
| First question after undoing the edit | 18 s | 69 s |
| Server working set after load / after the questions / at the end | 604 / 676 / 864 MB (peak 1,305) | 950 / 963 / 1,715 MB |

ComplexProject's questions were `StateRepository.GetStates` callers (1), `StateRepository` references (3),
`IDeviceService` references (16), `IDeviceService.GetCapabilities` callers (1) and `INotifier.Notify` callers (4); the
spike's direct run gave the same counts. The edit inserted one comment line at the top of the file of
`GetStates`' caller. The answer after the reload named the caller one line lower, and after the undo at its old line.
graphify-csharp was not run on ComplexProject: in the spike it never became ready there.

What this shows:

- **The answers stay right after an edit.** The server notices the change itself; harness does nothing.
- **An edit costs a full reload,** and the first question after it waits for that reload: 17 s on a small solution,
  more than a minute on a large one. That is within the pack's 300 s timeout, but an agent that edits and then asks
  for callers waits each time.
- **Memory grows with reloads:** ComplexProject's server went from 0.95 GB to 1.7 GB after two reloads.
- **`overloads` doubles the calls:** every callers or references question first asks `find_references` for the
  overloads. That costs milliseconds when warm. A walk makes two calls per member, though, so the first walk over
  members not yet asked about took 19 s on ai-harness-cs.

## Recommendation

1. **Switch C# answers to Roslyn-Backed-MCP.** On quality it matches graphify-csharp on ai-harness-cs. It adds calls
   through concrete types and target-typed constructions, and it handles overloads. On ComplexProject it answers in
   under a second when warm, where graphify never became ready. Until the switch, keep graphify-csharp as the
   documented C# provider and `roslyn-backed-mcp` as the opt-in prototype.
2. **Share one server per solution across sessions; this is required for large solutions.** Today each `harness mcp`
   (one per agent session) starts its own server, so concurrent sessions on ComplexProject would each take 100 s to
   start, each hold 1–1.7 GB, and each reload a full minute after every edit. graphify-csharp's session manager
   solves the same problem for graphify: one warm session per solution, kept for the next agent session, stopped
   when idle, listed in `harness providers sessions` and harness ui. Generalize it into a shared server for any stdio
   MCP pack that loads a workspace (a pack key such as `shared = true`). Harness would forward calls to it, and its
   reloads and memory would be paid once per solution. Restart the server when its memory passes a bound, because
   reloads grow it. On a solution the size of ai-harness-cs, a server per session is acceptable (30 s, 0.6–0.9 GB).
3. **Remove the graphify-csharp code after (2) ships and the pack is the default:** the `harness-graphify` bridge,
   `GraphifyProvider`, `Core/Graphify`, and the special cases listed in the spike's
   [list of what a replacement removes](README.md#what-a-replacement-would-remove). Rework the session commands and the C# sessions
   sections for the shared servers instead of deleting them. Until then, removal would trade graphify's slow start
   on large solutions for a slower start in every session.
4. **Ask upstream for incremental updates.** Applying a changed document to the loaded solution, instead of reloading
   the workspace, would remove the per-edit wait and the memory growth. Also ask for `impact_analysis` to work and
   go past one hop, which would make harness's walk unnecessary.

## Shared server (TASK-0232)

Recommendation 2 is built: the pack now sets `shared = true` and `memory_mb = 3072`, and harness runs one broker per
solution (`harness providers serve`) that holds the server and forwards every session's calls to it. Two
`harness mcp` sessions started together on ai-harness-cs, each asking the five questions above, measured with the
Debug CLI and roslynmcp 5.2.0:

| | Result |
|---|---|
| roslynmcp processes while both sessions ran | 1 |
| roslynmcp processes after both sessions ended | 1 (the same, kept warm) |
| workspace loads | 1 (30 calls served) |
| each session's first question | 27 s, both waiting on the one load |
| a third session's first question, after both ended | 0.17 s |
| server memory after the 30 calls | 0.6 GB |

`harness providers sessions` listed it as `roslyn-backed-mcp (shared): ready, 0 sessions, 0.6 GB`;
`harness providers sessions stop <key>` stopped the broker and the server with it.
