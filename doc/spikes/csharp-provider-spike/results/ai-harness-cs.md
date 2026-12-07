# ai-harness-cs (Harness.slnx) runs, 2026-12-06

22 projects, 804 document instances (graphify-csharp's count), branch `feature/v14` at `31f45f4` with untracked
local files. Windows 11, .NET SDK 11.0.100.

In the tables `Gf` = graphify-csharp, `Rk` = roslynkit, `Rm` = the MCP server of the section. `Shifted` = the same
reference placed on a different line (graphify uses the start of the statement, Roslyn the member name); `OnlyGf`,
`OnlyRk`, `OnlyRm` = left after pairing; `OnlyGfC`, `OnlyRmC` = callers only one side lists. `RmMs` is two calls
(references and callers).

## graphify-csharp 0.2.3

```text
watch to ready:              about 40 s from its cache ("recovery succeeded (00.00:00:40)"); ~350 s from a cold watch
evidence: 22 projects, 804 document instances, 111,777 declarations, 238,589 contribution edges
memory: rss 3.5-4.8 GiB, peak-rss 3.9-5.0 GiB, managed-heap-estimate 1.4 GiB
warm query symbols:                    1,548 ms (by name, 50 results)
warm callers / usages:          159 / 168 ms (one symbol); 147-344 ms per symbol below
```

## roslynkit 0.2.0

```text
references (cold, starts the daemon):   18,372 ms
references (warm):                        1,423 ms
daemon working set:                         534 MB (peak 534 MB)
after 5 idle minutes (daemon exited):    27,552 ms for document-symbols (cold again)
warm document-symbols x3:          1,614 / 1,565 / 1,545 ms
warm references x3:                2,679 / 1,528 / 1,646 ms
version (process start only):            84 ms
```

### References: roslynkit against graphify

Raw rows: [references-ai-harness-cs.json](references-ai-harness-cs.json).

```text
Symbol                                                                  GfIds Gf GfMs Rk RkMs Shifted OnlyGf OnlyRk
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds     1  7  170  7 1314       3      0      0
Harness.Providers.Packs.ConfiguredProviders.Build                           1 15  160 15 1402       0      0      0
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput                 1  6  171  6 1366       0      0      0
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles          2 42  341 42 4115      11      0      0
Harness.Infrastructure.Findings.FindingSets.ReadAsync                       1 17  150 17 1308       4      0      0
Harness.Core.Providers.IProvider.Capabilities                               1 26  147 21 1354       2     12      7
Harness.Core.Architecture.ComplexityThresholds                              1 16  149 24 1215       0      1      9
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable          1  7  150  7 1451       0      0      0
```

- `LoadFiles` has two overloads: roslynkit refuses the qualified name as ambiguous and lists the doc-comment ids;
  each is then queried (2 calls, 4.1 s).
- `IProvider.Capabilities`: all 12 graphify-only entries are `implements` edges (the implementing declarations, e.g.
  `GraphifyProvider.cs:49`). The 7 roslynkit-only entries are calls on concrete-typed receivers, e.g.
  `provider.Capabilities().Should().HaveCount(4)` in `GraphifyTests.cs:86`: Roslyn's Find References cascades from an
  interface member to its implementations, graphify does not.
- `ComplexityThresholds`: the 9 roslynkit-only entries are target-typed `new(11, 21, 51)` constructions (e.g.
  `ConfigurationTests.cs:24`, `HarnessConfiguration.cs:97`), which graphify does not count as uses of the type. The
  graphify-only entry `ConfigurationValidation.cs:86` (`var levels = complexity.For(language);`) is a `var` whose
  inferred type is `ComplexityThresholds`.

## RoslynMcpServer 0.19.0

```text
initialize + tools/list:                 420 ms, 68 tools
round 1 find_callers ConfiguredProviders.Build      24,919 ms  (first call: MSBuild registration and JIT)
round 1 find_references ConfiguredProviders.Build   10,325 ms
round 1 find_callers IProvider.Capabilities          9,941 ms
round 2 find_callers ConfiguredProviders.Build       8,620 ms
round 2 find_references ConfiguredProviders.Build    8,312 ms
round 2 find_callers IProvider.Capabilities          9,086 ms
server working set between calls:      431-644 MB
```

Every call opens the solution again: `MSBuildWorkspaceProvider.CreateContextAsync` creates an `MSBuildWorkspace`
and runs `OpenSolutionAsync`, and the navigation tools dispose that context when they return (`using var context`
in `FindCallersTool`). Its warm `SolutionSessionManager` (with a `FileSystemWatcher` on `*.cs`) serves the refactoring
transactions, not these tools.

Raw rows: [callers-roslynmcp-ai-harness-cs.json](callers-roslynmcp-ai-harness-cs.json).

```text
Symbol                                                                  GfRefs RmRefs Shifted OnlyGf OnlyRm GfCallers RmCallers OnlyGfC OnlyRmC GfMs  RmMs
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds      7      7       3      0      0         5         5       0       0  323 26619
Harness.Providers.Packs.ConfiguredProviders.Build                           15     15       0      0      0         9         9       0       0  312 17590
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput                  6      6       0      0      0         4         4       0       0  316 14329
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles          42     38      11      4      0        36        33       3       0  651 15495
Harness.Infrastructure.Findings.FindingSets.ReadAsync                       17     17       4      0      0        14        14       0       0  310 13578
Harness.Core.Providers.IProvider.Capabilities                               26     21       2     12      7        14        20       0       6  314 16066
Harness.Core.Architecture.ComplexityThresholds                              16     24       0      1      9         0         0       0       0  298 13069
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable           7      7       0      0      0         5         5       0       0  309 14736
```

- `LoadFiles`: RoslynMcp locates one symbol by `sourceFile`, `symbolName` and `line`; the run named the public
  overload (line 29). The 4 references and 3 callers only graphify lists are those of the other, `internal` overload.
- `IProvider.Capabilities`: Roslyn's cascade: 6 more caller members (tests calling `Capabilities()` on concrete
  providers) and 7 more references.
- `ComplexityThresholds`: the same 9 target-typed `new(...)` and 1 inferred `var` difference as roslynkit.

## MadQ.RoslynMcp

The 0.8.1-beta release does not load a solution:

```text
projectPath = Harness.slnx  -> error project_not_found: "No .csproj file found in or above: ...\Harness.slnx"
projectPath = <repository>  -> find_callers Build 5,854 ms cold, then 25 ms; 250 MB
roslyn_info: msbuild_discovery "not attempted"
```

Given the repository directory it falls back to its `AdhocWorkspace`: the `.cs` files compiled without MSBuild or
package references. Solution loading is on `dev`; the rest is `dev` at `d743d5e` (2026-12-05), which still reports
`0.8.1-beta+d743d5e...`.

```text
initialize + tools/list:                         366 ms, 52 tools
round 1 roslyn_find_callers ConfiguredProviders.Build    34,411 ms (cold: MSBuild design-time load)
round 1 roslyn_find_references ConfiguredProviders.Build     30 ms
round 1 roslyn_find_callers IProvider.Capabilities        2,223 ms
round 2 the same three calls                          10 / 29 / 39 ms
roslyn_check_drift: is_msbuild_workspace true, workspace_healthy true, checked_count 804 (graphify: 804 documents)
server working set: 552-588 MB
other cold starts in the runs below: 28.4 s, 32.7 s, 37.3 s, 38.3 s
```

Raw rows: [callers-madq-ai-harness-cs.json](callers-madq-ai-harness-cs.json). Callers are compared by call-site file
and calling member name, because MadQ names the enclosing declaration (`method ExecuteAsync`) without its type.

```text
Symbol                                                                  GfRefs RmRefs Shifted OnlyGf OnlyRm GfCallers RmCallers OnlyGfC OnlyRmC GfMs  RmMs
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds      7      7       3      0      0         5         5       0       0  320 37345
Harness.Providers.Packs.ConfiguredProviders.Build                           15     15       0      0      0         9         9       0       0  318  1032
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput                  6      6       0      0      0         4         4       0       0  365   247
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles          42     42      11      0      0        36        36       0       0  702   205
Harness.Infrastructure.Findings.FindingSets.ReadAsync                       17     17       4      0      0        14        14       0       0  348   119
Harness.Core.Providers.IProvider.Capabilities                               26     21       2     12      7        14        20       0       6  338   591
Harness.Core.Architecture.ComplexityThresholds                              16      -       -      -      -         -         -       -       -  358    42
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable           7      7       0      0      0         5         5       0       0  347    21
```

The first row includes the cold load; the first warm calls on a symbol still compile the projects they touch.

- `LoadFiles`: a name with `containingType` covers every overload, as graphify's name lookup does: identical.
- `IProvider.Capabilities`: the same cascade as the other Roslyn tools.
- `ComplexityThresholds`: `symbolName = "ComplexityThresholds"` is refused because three projects declare a type of
  that name: `"'ComplexityThresholds' is declared in 3 projects of the solution"`, with candidates and their qualified
  names. Called again with the qualified name it answered 24 references in 2.8 s (warm), the same 24 as roslynkit.
- Qualified names work for members too: `Harness.Providers.Packs.ConfiguredProviders.Build` and
  `ConfiguredProviders.Build` both answered the 15 callers; a bare `Build` was refused with 6 candidates.
- `isDirect` defaults to `true`, which leaves out calls bound to an interface member the symbol implements (see
  ComplexProject).

### Keeping current

```text
cold                                 28435 ms  call sites=7
warm                                    12 ms  call sites=7
existing file edited                   113 ms  call sites=8
existing file restored                  72 ms  call sites=7
new file added                       35988 ms  call sites=8
warm again                              51 ms  call sites=8
new file deleted                     55025 ms  call sites=7
warm again                               8 ms  call sites=7
```

An edit is applied incrementally (its file watcher); adding or deleting a file reloads the whole MSBuild workspace
(its README cites dotnet/roslyn#36781).

## Roslyn-Backed-MCP 5.2.0

```text
initialize + tools/list:                      707 ms, 171 tools
workspace_load                             11,513 ms  22 projects, 804 documents, 0 workspace errors
find_references ConfiguredProviders.Build  12,352 ms  first query (compilation), 15 references
the same, warm                                 15 ms
callers_callees ConfiguredProviders.Build   8,588 ms  first query in a fresh process; 1,828 ms IProvider.Capabilities
workspace_load again (same process)         1,173 ms  idempotent, same workspaceId
server working set                         505-647 MB
other loads in the runs below: 9.6 s, 12.0 s
```

`workspace_load` reported `restoreRequired: true` ("Package restore assets are missing or out of date") although the
solution was restored and builds; the answers were not affected. `impact_analysis` refused every call with
"Parameter binding failed during JSON deserialization", also with only `workspaceId`, `metadataName` and `summary`.

Raw rows: [callers-rbm-ai-harness-cs.json](callers-rbm-ai-harness-cs.json).

```text
workspace_load: 9626 ms, 22 projects, 804 documents
Symbol                                                                  GfRefs RmRefs Shifted OnlyGf OnlyRm GfCallers RmCallers OnlyGfC OnlyRmC GfMs  RmMs
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds      7      7       3      0      0         5         5       0       0  330 12354
Harness.Providers.Packs.ConfiguredProviders.Build                           15     15       0      0      0         9         9       0       0  348  1058
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput                  6      6       0      0      0         4         4       0       0  353   464
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles          42     42      11      0      0        36        36       0       0  713   330
Harness.Infrastructure.Findings.FindingSets.ReadAsync                       17     17       4      0      0        14        14       0       0  357   105
Harness.Core.Providers.IProvider.Capabilities                               26     21       2     12      7        14        20       0       6  339   921
Harness.Core.Architecture.ComplexityThresholds                              16     24       0      1      9         0        13       0      13  350   572
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable           7      7       0      0      0         5         5       0       0  349    39
```

- `LoadFiles`: the qualified name covered both overloads: identical to graphify.
- `IProvider.Capabilities`: Roslyn's cascade, as with every Roslyn candidate.
- `ComplexityThresholds`: the same 24 references as roslynkit and MadQ. For a type, `callers_callees` lists the 13
  members whose bodies use it; graphify's `callers` has none for a type.

### Keeping current

```text
cold                                 11988 ms  call sites=7
warm                                    14 ms  call sites=7
existing file edited                 17929 ms  call sites=8
existing file restored               13520 ms  call sites=7
new file added                       14284 ms  call sites=8
warm again                               8 ms  call sites=8
new file deleted                     14964 ms  call sites=7
warm again                               8 ms  call sites=7
```

Every change to the solution's files, an edit included, reloads the workspace before the next answer.

## claude-roslyn-lsp 1.2.1

`claude-roslyn-lsp install` downloaded Microsoft's `roslyn-language-server` at the pinned 5.12.0-1.26426.8 from
nuget.org (about 70 MB, SHA-512 checked) and completed a handshake. The call hierarchy lists one entry per calling
member (`name` "Type.Member(parameters)", `container` the fully qualified type, its declaration position) with the
lines of its calls.

```text
initialize + tools/list:                         67 ms (answered by the adapter)
getWorkspaceStatus (waits for the load)      25,219 ms  22 of 22 projects
getCallHierarchy ConfiguredProviders.Build   13,474 ms  first query, 9 callers
findReferences ConfiguredProviders.Build        966 ms  15 references
round 2: getCallHierarchy 275 ms, findReferences 744 ms, getWorkspaceStatus 195 ms
Roslyn child: working set 658 MB, private 503 MB; the adapter process 35-39 MB
other cold starts in the runs below: 32-34 s to the first answer
```

Raw rows: [callers-crl-ai-harness-cs.json](callers-crl-ai-harness-cs.json).

```text
Symbol                                                                  GfRefs RmRefs Shifted OnlyGf OnlyRm GfCallers RmCallers OnlyGfC OnlyRmC GfMs  RmMs
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds      7      7       3      0      0         5         5       0       0  334 37587
Harness.Providers.Packs.ConfiguredProviders.Build                           15     15       0      0      0         9         9       0       0  300  1154
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput                  6      6       0      0      0         4         4       0       0  354   894
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles          42      -       -      -      -        36         -       -       -  760   360
Harness.Infrastructure.Findings.FindingSets.ReadAsync                       17     17       4      0      0        14        14       0       0  348   894
Harness.Core.Providers.IProvider.Capabilities                               26      -       -      -      -        14         -       -       -  358   347
Harness.Core.Architecture.ComplexityThresholds                              16      -       -      -      -         0         -       -       -  325   286
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable           7      7       0      0      0         5         5       0       0  327   777
```

Where it answered, it equals graphify. Three of eight names did not resolve:

- `ConfigurationLoader.LoadFiles`: "matched 2 candidates ... and will not guess between them" (the two overloads,
  with their positions). An overload set has to be asked one `path:line:col` at a time.
- `Harness.Core.Providers.IProvider.Capabilities`: also "matched 2 candidates": `IProvider.Capabilities` and
  `IProviderRegistry.Capabilities`. The name is matched as a substring of the display name, so a fully qualified
  name does not pin a symbol.
- `Harness.Core.Architecture.ComplexityThresholds`: "found no symbol named ...": a type is not found by its
  namespace-qualified name (three projects declare a type of that name, so the simple name does not pin it either).

### Keeping current

```text
waiting 1.5 s after each change              waiting 8 s after each change
cold                     33568 ms  7         cold                     32231 ms  7
warm                       822 ms  7         warm                       863 ms  7
existing file edited      1317 ms  8         existing file edited      1556 ms  8
existing file restored     939 ms  7         existing file restored     651 ms  7
new file added             820 ms  7 (stale) new file added            1080 ms  8
warm again                 736 ms  7 (stale) warm again                 731 ms  8
new file deleted          2950 ms  7         new file deleted          2307 ms  7
warm again                 732 ms  7         warm again                 696 ms  7
```

Edits apply incrementally (about a second); a new file joins its project a few seconds later, after the adapter's
synthetic project-file change makes Roslyn re-evaluate, with no full reload. An answer within those seconds misses it.
