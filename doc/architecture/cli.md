# CLI and client integration

Source: [`src/Harness.Cli`](../../src/Harness.Cli).
The CLI is the composition root for Core, Infrastructure, Providers, Mcp and Web.

`CliCommands` declares the System.CommandLine tree. `CommandBindings` creates
typed arguments, options and settings without reflection-based attributes.
`CliApplication` normalizes supported aliases and legacy flag spellings, routes
output/errors, owns the host lifetime and maps cancellation to exit code 130.
`hooks`/`hook`, `tasks`/`task` and `workspace`/`workspaces` are aliases.
`scm` (list, add, set, remove, test) manages the machine's SCM connections through
Harness.Scm's configuration store, and `doctor` adds their checks (see
[SCM integration](scm.md)); `mcp` hands the session the GitLab, Forgejo and GitHub
providers for the `scm_` tools.

Command handlers delegate feature work to named runners instead of putting
implementations into dispatch switch arms. CLI views own their presentation and
JSON shape; domain stores remain reusable by MCP and HTTP adapters. Interactive
setup draws plain text and terminal control codes itself, without a rendering package.

## Client setup and hooks

Setup detects supported Claude Code and Codex scopes, previews edits and applies
selected changes. JSON/TOML editors preserve unrelated settings, reject ambiguous
input and detect conflicts. Uninstall removes owned entries and instruction
blocks. Deleting project data requires an explicit project selection and option.

Generated agent instructions share one Core guidance block. Hook installation
preserves foreign hooks and interpreters, quotes executable paths and handles
supported shell/profile formats. Hook events parse a bounded UTF-8 payload,
retain an allowlist of useful fields and redact credentials before recording.

Shell completion derives options and commands from the same registered command
tree. Shell-specific formatting and profile edits remain separate from command
execution. The embedded usage guide and reference can be read with `harness docs`
and do not require a running UI.

## UI composition

The UI command constructs `UiReadService`, write adapters, project catalogs,
session controls and change sources from Infrastructure services. This keeps
Web's project reference limited to Core. The default listener is
`127.0.0.1:17477`; use `--addr` to override it and `--no-open` to suppress browser
launch. Metadata uses `runtime` in JSON and displays Runtime in the UI.

### In the background

`harness ui --detach` (`UiBackground`) starts this executable again with the
hidden `--background <name of the run>` option through `DetachedProcess`: no
console on Windows, a session of its own on Linux and macOS, standard handles
on the null device and the log. It asks the address with the desktop app's
`UiProbe`, which is linked into the CLI, and returns once the answer is there
and the new server has recorded that it listens.

`BackgroundServer` (Infrastructure, `Processes`) keeps one set of files per
address in `ui-servers` beside the global configuration:

- `.lock`, held by the server while it runs. The system releases it with the
  process, so it says whether a server lives, after a crash or a reboot too.
- `.json`, the server's record: process id, process start (clock ticks since
  boot on Linux), the name of the run, the harness version.
- `.stop`, written by `--stop` with the run's name; the server looks for it and
  shuts down as on Ctrl-C. Only a server that has not after 10 seconds is
  killed, and only when id and start time still match the record.
- `.command.lock`, so that one `--detach` or `--stop` acts on an address at a
  time (file locks, as a named mutex does not exclude processes under Native
  AOT on Linux).
- `.log`, the server's standard error.

A newer harness must keep the lock, the record's `pid`, `process_start` and
`instance`, and the stop file, so that it can stop an older server.
