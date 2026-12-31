# Spikes

A spike measures one question before harness commits to an answer: a library, an engine or a framework, tried
against harness's real workload. Each folder here keeps a spike's write-up, how it was measured, and the raw output of
its runs. The spikes' code was removed in TASK-0119; it is in the Git history up to commit `a3e435a` under
`benchmarks/<spike>/`. The Markdown renderers spike's code was removed in TASK-0213; it is in the Git history up to
commit `cb74345` under `doc/spikes/markdown-comparison/`. The C# provider candidates spike's scripts were not
committed; its `measurements.md` describes what they did.

| Spike | What it measured | Decision |
| --- | --- | --- |
| [libgit2](libgit2-spike/README.md) (TASK-0097, TASK-0098) | harness's hot git commands as git processes against LibGit2Sharp and the managed [GitReader](libgit2-spike/GITREADER.md), on ai-harness-cs and a large repository, Windows and Linux, plus repository formats and Native AOT behaviour | Keep the external git; cut the number of git starts instead |
| [LiteDB](litedb-spike/README.md) (TASK-0110) | LiteDB 5 against SQLite on a real `harness.db`: hot-operation speed, several processes writing at once, Native AOT cleanliness and executable size | Stay on SQLite |
| [Microsoft.Extensions.AI](meai-spike/README.md) (TASK-0111) | MCP tool calls through `AIFunction` and M.E.AI middleware against harness's provider path: latency, allocations, AOT size and composition | Not in the provider layer; use `IChatClient`/`IEmbeddingGenerator` only for a future model-backed provider |
| [Microsoft Agent Framework sessions](maf-spike/README.md) (TASK-0112) | agent sessions per task through ClaudeCodeSdk.MAF and CodexSdk.MAF: session identity and resume, cancel and pause, usage and cost, Native AOT | Do not adopt MAF; use hooks, transcripts and harness's own runner over the CLIs' stdio protocols |
| [Markdown renderers](markdown-spike/README.md) (TASK-0205) | LiveMarkdown.Avalonia against MarkView.Avalonia for the Avalonia UI's Markdown: GFM, streaming, Unicode, Mermaid, licences, Native AOT and browser publish size against harness's own `MarkdownBlock` | Try MarkView first; LiveMarkdown's browser publish fails on .NET 11. MarkView with Mermaid was then integrated (TASK-0206), and harness's own syntax highlighting (TASK-0329) |
| [C# provider candidates](csharp-provider-spike/README.md) (TASK-0229) | roslynkit 0.2.0, RoslynMcpServer 0.19.0, MadQ.RoslynMcp (0.8.1-beta and `dev`), Roslyn-Backed-MCP 5.2.0 and claude-roslyn-lsp 1.2.1 against graphify-csharp as the compiler-exact C# provider: references, callers and impact, cold start, warm latency, memory, freshness and integration cost on ai-harness-cs and a large third-party solution (ComplexProject) | Prototype a replacement on Roslyn-Backed-MCP, the best answers among released versions; keep graphify-csharp until it is proven. The prototype (TASK-0231) gives the same answers and answers on the large solution; switch once one server per solution is shared across sessions, then remove the graphify code. MadQ.RoslynMcp answers as well but is unreleased; claude-roslyn-lsp resolves names unreliably; roslynkit lacks callers; RoslynMcpServer reloads the solution on every call |
| [WebPlatform](webplatform-spike/README.md) (TASK-0255) | Meziantou.Framework.WebPlatform 1.0.27 (managed DOM, JavaScript and WebAssembly engines) against headless Edge for the browser smoke and per-page timing tests, Windows and Linux (WSL): pass/fail, test time cold and warm, peak memory, parity with `SharedBrowser` | Keep Edge/Chrome: WebPlatform passes the smoke test with no browser, but is 13–17× slower, needs 3–10× the memory (up to 14.5 GB) and cannot measure the UI's timing; Edge already runs on Linux and in CI |

Each spike folder holds:

- `README.md`: the question, the recommendation and the findings behind it;
- `measurements.md` (libgit2: inside its `README.md`): the spike's program, the commands it ran and the machines;
- `results/`: the raw output of every run.
