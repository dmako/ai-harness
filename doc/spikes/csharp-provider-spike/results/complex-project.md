# ComplexProject runs, 2026-12-06

ComplexProject is a large third-party product solution, kept anonymous: 117 projects (105 loaded), about 3,650 C#
files, restored, with WPF projects whose XAML markup fails to compile in a design-time build. Its symbols are given
generic names here:

| Name here | What it is |
| --- | --- |
| `StateRepository`, `IStateRepository` | a data-access repository class and its interface |
| `StateRepository.GetStates` | a repository method, called only through the interface |
| `IDeviceService` | a service interface |
| `IDeviceService.GetCapabilities` | a method of it |
| `IDeviceService.Execute` | a method of it with two overloads |
| `IQuerySource` | an interface declared in two projects |
| `INotifier.Notify`, `Notifier` | a notification interface method and its implementing class |

Windows 11, .NET SDK 11.0.100. No tracked file in ComplexProject changed in any run.

## graphify-csharp 0.2.3

```text
watch --input <solution>; after 580 s: state starting, activity startup/extracting_references,
  progress 4121/5312 document_instances, rss 4.8 GiB (peak 5.1 GiB)
after ~19 min: evidence 105 projects, 4063 document instances, 181,774 declarations, 331,665 contribution edges
  (revision 5); state refreshing, activity background_refresh/compiling; rss 5.3 GiB (peak 5.6 GiB)
next 9 min, sampled every 15 s:
  15s  refreshing background_refresh/loading_projects
  228s refreshing recovery/loading_projects
  425s refreshing background_refresh/loading_projects
  final: ready False, rss 5.4 GiB (peak 5.7 GiB)
`query symbols GetStates --namespace <its namespace> --timeout 00:00:45`:
  success false, error timeout "The semantic query request exceeded its deadline." (45,180 ms)
an earlier unbounded `query symbols GetStates` waited more than 10 min and was stopped.
```

Design-time builds rewrote ignored files under the WPF projects' `obj/` folders.

## roslynkit 0.2.0

```text
cold `workspace --target <solution>`: 59,653 ms (documents: 3516, workspace-diagnostics: 52; the WPF projects
  report XAML markup failures: a converter tag "does not exist in XML namespace")
`symbols --query Repository --kind class` (warm): 11,629 ms
daemon working set: 635 MB after load, 877 MB after the reference queries

references (warm daemon unless noted):
  55,211 ms  refs=   1  StateRepository.GetStates   (full workspace reload: Git fingerprint changed)
   1,911 ms  refs=   3  StateRepository
   1,955 ms  refs=  16  IDeviceService
   1,976 ms  refs=   1  IDeviceService.GetCapabilities
   1,814 ms  refs=   0  IDeviceService.Execute   (ambiguous: two overloads, needs a doc-comment id)
   1,908 ms  refs=  14  IQuerySource
   1,729 ms  refs=   4  INotifier.Notify
```

The 55 s reload happened with nothing edited by the spike: the repository's `.harness/` folder shows as untracked
(its `.gitignore` covers only `*.db`), so harness's own writes there probably change roslynkit's Git fingerprint.

## RoslynMcpServer 0.19.0

```text
find_callers StateRepository.GetStates        69,639 ms  error 5004
find_references StateRepository               56,242 ms  error 5004
find_references IDeviceService                55,533 ms  error 5004
find_callers IDeviceService.GetCapabilities   51,595 ms  error 5004
find_callers IDeviceService.Execute           50,701 ms  error 5004
server working set: 293-314 MB (after the workspace is disposed)

5004: "Failed to load solution: Msbuild failed when processing the file '<a WPF project>.csproj' with message:
The tag '<a converter>' does not exist in XML namespace '<a WPF UI assembly>'. ..." (likewise two more WPF projects)
```

`CreateContextAsync` throws when the workspace reports any diagnostic of kind `Failure`. The WPF projects' XAML
failures, which roslynkit reported as workspace diagnostics and loaded past, make every call on this solution fail.

## MadQ.RoslynMcp (`dev`)

```text
round 1 roslyn_find_callers StateRepository.GetStates        122,519 ms (cold)
round 1 roslyn_find_references StateRepository                    148 ms  refs 3
round 1 roslyn_find_references IDeviceService                   1,164 ms  refs 16
round 1 roslyn_find_callers IDeviceService.GetCapabilities     14,869 ms  callers 1
round 1 roslyn_find_callers IDeviceService.Execute                 67 ms  callers 7 (both overloads)
round 1 roslyn_find_references IQuerySource                        65 ms  refused: declared in 2 projects
round 1 roslyn_find_callers INotifier.Notify                      166 ms  callers 0 (isDirect=true)
round 2 the same seven calls                                    9-49 ms
roslyn_check_drift: is_msbuild_workspace true, workspace_healthy true, checked_count 4063 (graphify: 4063)
server working set: 659-876 MB

second process, isDirect=false:
  roslyn_find_references StateRepository.GetStates   114,542 ms (cold)  refs 1
  roslyn_find_callers   StateRepository.GetStates        47 ms          callers 1
  roslyn_find_references INotifier.Notify             11,841 ms         refs 4
  roslyn_find_callers   INotifier.Notify                  77 ms         callers 4 (2 members)
```

`isDirect=true`, the default, leaves out calls bound to an interface member the symbol implements: `GetStates` had 0
direct callers. The counts equal roslynkit's. It loads past the WPF projects' XAML failures.

## Roslyn-Backed-MCP 5.2.0

```text
initialize + tools/list:                                1,181 ms
workspace_load                                        111,848 ms  105 projects, 4063 documents, 49 workspace errors
                                                                  (it prewarms solutions of more than 50 projects)
callers_callees StateRepository.GetStates               1,064 ms  1 caller
find_references StateRepository                          163 ms  3
find_references IDeviceService                            870 ms  16
callers_callees IDeviceService.GetCapabilities            571 ms  1 caller
callers_callees INotifier.Notify                           55 ms  4 callers
round 2: workspace_load 12,973 ms (same workspace), the five queries 9-25 ms
server working set: 917-1,098 MB
```

The counts equal roslynkit's and MadQ's (`isDirect=false`); calls through an implemented interface member are
included by default. `workspace_load` reported `restoreRequired: true` on this restored solution too.

## claude-roslyn-lsp 1.2.1

Started with `CLAUDE_ROSLYN_LSP_SOLUTION` naming the solution.

```text
getWorkspaceStatus (waits for the load)   108,331 ms  105 of 105 projects, 1 load error
findReferences IDeviceService               1,257 ms  16 (745 ms warm)
getCallHierarchy IDeviceService.GetCapabilities  514 ms  1 caller (216 ms warm)
getCallHierarchy INotifier.Notify             242 ms  0 callers
StateRepository.GetStates                   refused: matched IStateRepository.GetStates too
StateRepository (type)                      refused: no symbol of that name
Roslyn child working set: 411 MB after the load, 1,043-1,049 MB after the queries
```

- `INotifier.Notify` has 0 callers: the 4 calls bind to `Notifier.Notify`, the implementation, and the call hierarchy
  of an interface member lists only calls made through the interface (its description: "A call through an interface
  is listed under the interface member"). Asking at the implementation's position would find them.
- The qualified name of `StateRepository.GetStates` also matched `IStateRepository.GetStates`: the name is matched as
  a substring of the display name.
- `IDeviceService` was found by its namespace-qualified name, `StateRepository` was not.
