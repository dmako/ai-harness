# How the C# provider candidates were measured (TASK-0229)

Machine: Windows 11 Pro (10.0.26300), .NET SDK 11.0.100, 2026-12-06. Solutions: ai-harness-cs `Harness.slnx`
(22 projects) and ComplexProject (117 projects, restored). Every tool was installed into a scratch directory, not as a
global tool, and run against a checkout no tool changed: `git status` was the same before and after every run.

The spike's PowerShell scripts drove the tools; they were not kept in the repository. What each did is described
below, so it can be rewritten for a rerun.

## Tools

```powershell
dotnet tool install roslynkit --version 0.2.0 --tool-path <dir>
dotnet tool install RoslynMcp.Server --version 0.19.0 --tool-path <dir>
dotnet tool install MadQ.RoslynMcp --version 0.8.1-beta --tool-path <dir>       # the release
git clone --branch dev https://github.com/MadQ/RoslynMcp.git <src>               # dev, d743d5e
dotnet publish <src>\src\RoslynMcp\RoslynMcp.csproj -c Release -f net10.0 -o <src>\publish\net10.0
dotnet tool install Darylmcd.RoslynMcp --version 5.2.0 --tool-path <dir>
gh release download v1.2.1 -R lahma/claude-roslyn-lsp -p "*win-x64.zip"      # then extract to <crl>
$env:CLAUDE_ROSLYN_LSP_HOME = "<scratch>"; <crl>\claude-roslyn-lsp.exe install    # fetches the pinned Roslyn
```

graphify-csharp 0.2.3 was the installed global tool harness uses.

## Start-up, latency and memory

- **graphify-csharp:** `graphify-csharp watch --input <sln>`, then `graphify-csharp info <id>` polled until
  `ready: True`; its `last-operation ... (duration)` and `memory: rss=..., peak-rss=...` give the load time and memory.
  Warm: `graphify-csharp query callers|usages --instance <id> --symbol <node id>`. `graphify-csharp stop <id>` ended
  each session.
- **roslynkit:** the first `references` (ai-harness-cs) or `workspace` (ComplexProject) command with no daemon running,
  timed around the process; warm, the same again. Daemon memory from `Get-Process roslynkit`;
  `roslynkit daemon stop --target <sln>` ended it.
- **MCP servers:** a probe script started the server, sent `initialize` and `tools/list`, then timed each `tools/call`
  (newline-delimited JSON-RPC over stdio) and sampled the server's working set. One process served all calls of a run,
  in two rounds, so the second round shows what the server keeps warm. Per server:
  - RoslynMcpServer: `roslyn-mcp`; symbols addressed by `sourceFile`, `symbolName` and `line`.
  - MadQ.RoslynMcp: `RoslynMcp.exe --root <repository>`, the solution passed as `projectPath`; `roslyn_info` and
    `roslyn_check_drift` tell whether the workspace is MSBuild.
  - Roslyn-Backed-MCP: `ROSLYNMCP_SANCTIONED_ROOTS = <repository>`; `workspace_load` first, its `workspaceId` passed
    to the later calls.
  - claude-roslyn-lsp: `claude-roslyn-lsp.exe mcp` with the repository as working directory and
    `CLAUDE_ROSLYN_LSP_HOME`; on ComplexProject also `CLAUDE_ROSLYN_LSP_SOLUTION = <solution>`.
    `getWorkspaceStatus` waits for the load.

## Answers

On ai-harness-cs, eight qualified names:

```text
Harness.Infrastructure.Configuration.ComplexityConfiguration.Thresholds
Harness.Providers.Packs.ConfiguredProviders.Build
Harness.Infrastructure.Graphify.GraphifyDiscovery.FindInput
Harness.Infrastructure.Configuration.ConfigurationLoader.LoadFiles
Harness.Infrastructure.Findings.FindingSets.ReadAsync
Harness.Core.Providers.IProvider.Capabilities
Harness.Core.Architecture.ComplexityThresholds
Harness.Infrastructure.Configuration.ConfigurationExample.SetTable
```

For each name the comparison script:

1. found the graphify node ids whose label (without parameters) is the name, filtered by namespace, because a bare
   `symbols <name>` query is paged and fills up with locals and lambda nodes;
2. collected graphify's `query usages` locations and `query callers` origins (`items[].origin.label`) for each id;
3. asked the candidate for references and callers:
   - roslynkit `references --symbol <name>`, rerun for each doc-comment id when it refused an ambiguous name;
   - RoslynMcpServer `find_references` (`includeDeclaration=false`) and `find_callers`, with the declaring file and
     line;
   - MadQ `roslyn_find_references` and `roslyn_find_callers` with `symbolName`, `containingType` and `isDirect=false`
     (a type by its qualified name);
   - Roslyn-Backed-MCP `find_references` and `callers_callees` with `metadataName`;
   - claude-roslyn-lsp `findReferences` and `getCallHierarchy` with `symbol` = the qualified name;
4. paired the same reference placed on different lines (graphify: the start of the statement; Roslyn: the member
   name; same file, within 8 lines) and compared callers by fully qualified member without parameters (MadQ: by
   call-site file and member name, since it names the member without its type). What was left on either side was read
   at its source line to classify it.

On ComplexProject roslynkit and each MCP server were asked about the same seven symbols (a repository class and one of
its methods, a service interface and two of its methods, a query-provider interface, a notification method), without
graphify: its session never became ready.

## Keeping current

A freshness script, on ai-harness-cs, timed the references or callers of `ConfigurationExample.SetTable` after a warm
call, then after each change, waiting 1.5 s after each (claude-roslyn-lsp also 8 s):

1. append a call to `SetTable` in an existing test file (`test/Harness.Unit/DesignSystemTests.cs`);
2. restore that file byte for byte;
3. add a new file in `test/Harness.Unit/` with the call, ask twice;
4. delete it, ask twice.

The file was restored and the new file deleted also when a run failed.
