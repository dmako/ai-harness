# Using harness

A short guide for the owner of a project that uses harness: what it keeps
for you, how it gets filled, and how to give agents work. The reference
(`harness docs` lists its sections) has the details of every command.

## What harness is for

Agents forget everything between sessions and see code only through what
they search for. Harness keeps, per repository, what should not be
forgotten and answers agents' questions about the code in one place:

- **Code**: `get_context` answers a task in words with the code that
  matters, its callers and impact, from the providers configured
  (codebase-memory, roslyn-backed-mcp for C#, ripwire) and harness's built-in text
  and file search merged into one answer. `search_project`, `package_api`
  and `architecture_findings` drill down.
- **Knowledge**: goals, constraints, decisions, conventions and warnings,
  each a short statement with where it came from. This is the project's
  retrieval ("RAG") of decisions and constraints: `get_context` adds the
  ones that apply to the code it returns, and `decisions_for` lists them
  for an area. You do not maintain a separate document for it.
- **Work**: tasks with goals, acceptance criteria and dependencies, which
  agents take one at a time and complete with evidence.

Everything lives in the repository's `.harness/` folder; harness ui
(`harness ui`) shows it all. `harness ui` holds its console until Ctrl-C;
`harness ui --detach` runs it in the background instead, and
`harness ui --stop` ends that one.

## How knowledge gets into memory

You rarely write memories yourself. Agents record them while they work:

- **What you settle in conversation** (a decision you made, a constraint
  you named, a convention you corrected) the agent records with
  `memory_put`, citing where it came from.
- **What the agent believes but you have not confirmed** it proposes with
  `memory_propose`. Proposals wait in harness ui under the project's
  Knowledge › Inbox: approve, edit or reject them. Nothing proposed is used
  until you approve it.
- **When something changes**, the old statement is superseded, not
  deleted: its history stays.

Worth recording: decisions and their reasons ("we use X because Y"), rules
the code must follow ("the DAL never references WebApi"), conventions an
agent would get wrong, warnings about traps. Not worth recording: what the
code or Git history already says, temporary notes, transcripts.

To start a project's memory, work with an agent for a while and review the
Inbox; or tell an agent the five things every newcomer should know and ask
it to record them. You can also add knowledge yourself: a project's
Knowledge › Add knowledge records it as yours, at the project or a path,
subsystem or branch.

Each statement has one of seven types (goal, constraint, decision,
convention, warning, fact, open question), and the type decides where it
reaches agents: `decisions_for` returns an area's constraints, decisions,
conventions and warnings; `get_context` brings those with the code it
returns, and the facts and open questions that apply there too. An open
question is yours to settle: agents are told to ask, not to decide it. The
reference's Knowledge types section has each type's meaning and an example.

## Sharing knowledge with the team

Each clone keeps its own knowledge. To give your teammates' agents the
same decisions, constraints and conventions, share them through Git: the
shared ones live in `.harness/knowledge.toml`, a file in the repository
that is committed, reviewed and merged like code.

- **What belongs there**: what holds for everyone working on the project,
  such as the rules the code follows, the decisions behind it and the traps
  in it. Personal preferences, notes about your own setup and anything you
  have not settled stay local.
- **Share** a memory with its card's Share with project (Knowledge) or
  `harness memory share <id>`. Harness writes it to the file at once and
  marks it PROJECT; commit and push the file when you are ready. Only you
  share: agents read shared knowledge but never share or withdraw it.
- **Withdraw** it with Withdraw from project or `harness memory withdraw
  <id>`. It leaves the file and stays as your local memory.
- **Correcting** a PROJECT memory rewrites its entry with the new
  statement; **retiring** it removes the entry. Commit the file to pass the
  change on.

After a pull, checkout or merge, the Git hooks run `harness sync`, which
reads the file when it changed. (Without the hooks, the next agent
knowledge read or `harness sync` does it.) Then:

- New entries become memories with the same ids, marked PROJECT. A local
  memory that says the same thing is linked to the entry, not duplicated.
- A changed entry supersedes your copy; the old statement stays in its
  history.
- When an entry is gone from the file, its memory stays current but is
  marked removed from the project. Knowledge › Inbox asks you to keep it as
  local or retire it.

Git must be able to see the file. A root `.gitignore` that ignores the
whole `.harness/` folder hides it, and Git cannot re-include a file from an
ignored folder. Sharing, `harness doctor` and Health say so and how to fix
the rule: ignore `.harness/*` and add `!.harness/knowledge.toml`, or drop
the rule, because `.harness/.gitignore` already keeps the database out.

## How to define work

Work is a list of tasks, grouped into blueprints, kept in a backlog file
(`docs/backlog.yaml` by default) and loaded with `harness tasks import`.
`harness tasks import --help` shows the format with an example.

A good task names its goal (the outcome and why), its scope (the paths it
may touch), its dependencies, and acceptance criteria that can be checked:
the agent completes a task only by reporting every criterion with
evidence. Blueprints say what a group of tasks is for and when it is done.
They were called milestones: backlog files with `milestones:` and
`milestone:` still import, and a project's database is migrated on first
use.

Agents take the next ready task (`task_next`), work on it and complete it
(`task_complete`). A claimed task stays claimed while the agent analyses it
and asks you what is unclear; the agent moves it to in progress when it
starts changing code and to review while it checks the acceptance criteria
and validation, then completes it. A task completed without a review step
says so in its audit trail (review skipped). You follow the queue in harness
ui (Work) or with `harness tasks list`. With the Claude Code or Codex hooks
installed, a task also lists the agent sessions that worked on it (Work ›
Tasks, `task_get`): which client, when each was first and last seen, and what
its last call did.

You can also start Claude Code or Codex on a task from harness ui (a task's
Agent sessions › Start an agent). It runs beside harness ui in its own
process, `harness-agents`, and goes on when the page or harness ui closes.
Pick its model from the list (Default is the agent's own choice, named
when harness knows it; Other… takes any model id) and its permission mode
next to it: Auto (the default) lets it do
what it knows to be safe and asks you for the rest; Manual asks for more, and
the modes marked unsafe ask for nothing. Its panel follows it live: send it a message, stop the turn it is running,
allow or deny a tool call it asks permission for, close it, and resume it
later with a new prompt. A session started elsewhere shows the end of its
transcript, read-only, with the command to resume it in a terminal.

Work can also start without the backlog file:

- **By hand:** `harness tasks add --title … --goal … --accept …`, or
  harness ui's Work › Tasks › New task. The task gets the next free id of
  your backlog's prefix and lives in the project's database;
  `harness tasks export` writes it into the backlog file, so the file stays
  the full list.
- **Proposed by agents:** an agent that finds work you have not planned
  proposes it (`task_propose`); it never creates tasks itself. Proposals
  wait in harness ui's Work › Inbox (or `harness tasks proposals`): approve
  one, restating it first if you want, and the task is made with the agent
  named as its proposer; reject it and nothing changes. A proposal may name
  its blueprint by id or by title; it keeps that blueprint when approved,
  even one not described yet.
- **Approved outside harness:** when the work was already approved
  elsewhere (a change board, a ticket, you in the conversation), the agent
  names that approver in `task_propose`'s or `task_blueprint_propose`'s
  `approved_by`. The proposal is then approved at once in their name, as an
  Inbox approval would do it, and never waits in the Inbox. The task's
  history and `harness tasks proposals --status approved` show it as
  "approved externally by …". Agents still propose by default and use
  `approved_by` only for an approval that really happened.

Until an agent claims a task, you can restate it in harness ui: Work ›
Tasks, the pencil in the task's row (disabled once an agent claims it)
opens the same form as New task; the id, validation and notes stay. An
agent may correct a task too, while it is ready or backlog (`task_edit`:
the fields it gives replace the task's, the others stay), and tells you
what it changed; the change is in the task's audit trail under the agent's
name. A new `depends_on` may move the task between backlog and ready. A
claimed, started, in review, blocked, deferred or done task it cannot
change. A task
that is also in the backlog file is restated from the file again at its
next import. Drag a task onto another blueprint's group to move it there;
the move is in its audit trail.

To put the blueprints in the order you work through them, drag a blueprint
before or after another (a bar shows where it lands), or use the up and
down arrows beside it: by its header in Work › Tasks while all blueprints
are shown, or as a whole card in Work › Blueprints under any filter (a move
among the cards shown keeps the hidden ones in their places). The order is
saved with the project, so every listing of the blueprints (both views,
`harness tasks blueprints`, the agents' `task_blueprints`) follows it, in
any browser and after a restart; importing the backlog does not change it.
A new blueprint, however it is made (here, `harness tasks blueprints add`,
an approved proposal, or a task naming one no blueprint has yet), goes
first, and the ordered ones move down by one; one you have not placed
comes after the ordered ones.

To set a task aside, open it and choose Defer…, then say why. You can defer
a ready, backlog or blocked task, not one an agent has claimed: if an agent
claimed it in the meantime, the dialog says so and nothing changes. Agents
are not given a deferred task, and the Board leaves it out. To get it back,
open it (Work › Tasks, the Deferred filter) and choose Bring back: it is
ready, or in the backlog while its dependencies are not done. Both are in the
task's audit trail under your name, as with `harness tasks defer` and
`harness tasks ready`.

To delete a task, use the bin at the end of its row: a dialog says what
goes (the task, its criteria, its dependencies and its audit trail) before
anything does. Deleting is refused while an agent holds the task or while
other tasks depend on it, naming them. An agent deletes a task
(`task_delete`, with the same refusals) only when you ask it to, quoting
your request; no command deletes one.

A task's goal and a blueprint's goal and notes may be written in markdown
(lists, emphasis, `code`, links, tables), as knowledge entries may:
harness ui renders them in the task's dialog, on the blueprint's card and
in the Inbox, and shows a one-line plain excerpt above a blueprint's tasks.
Agents are told they may use it.

A fenced code block is coloured, there as in the documentation and in
knowledge entries, when its fence names one of these languages (in any case;
some other names in brackets):

- Bat (`cmd`, `batch`), Make (`makefile`), PowerShell (`ps1`, `pwsh`) and
  Shell (`sh`, `bash`, `zsh`)
- C# (`cs`), Dart, Go (`golang`), Python (`py`) and Rust (`rs`)
- Javascript (`js`, `jsx`) and Typescript (`ts`, `tsx`)
- HTML, with its `script` and `style`, CSS, SCSS and XML (`axaml`, `csproj`
  and the like)
- JSON, TOML, YAML (`yml`) and SQL (`tsql`, `postgresql`, `mysql`)
- Docker (`dockerfile`), Diff (`patch`) and Git: a commit message
  (`gitcommit`) or the list of an interactive rebase (`git-rebase`); a `git`
  block is read as a rebase list when its first line that is no comment picks
  a commit, such as `pick 1a2b3c4`, and as a commit message otherwise

Any other block stays plain, as does a line of more than 2000 characters.

Blueprints are kept in harness ui too: Work › Blueprints › New blueprint
starts with the next free id (M17 after M16, or BP-001); the pencil on a
blueprint's card changes its name, goal, exit criteria, notes and colour,
not its id. The bin removes it after you confirm; for a blueprint with tasks it
also asks what happens to them: moved to another blueprint (or to none), or
deleted with their audit trail. Deleting is refused while an agent holds
one of the tasks, and a task elsewhere that depended on a deleted one loses
that dependency. A blueprint or task still in the backlog file comes back
at its next import: remove it there as well.

A task can wait for a task of another project on this machine, written
`<project>:<task id>` (the project by its short name, folder name,
parent/folder or id): in a backlog file, with `harness tasks add
--depends`, from an agent's `task_propose`, or in harness ui's New task,
whose dependency search offers the open tasks of the workspace's other
projects. The task stays in the backlog until the other one is done, and
goes back if it reopens; the other project is only read, never changed.

The same is done on the command line: `harness tasks blueprints add`,
`edit <id>` (what you do not give stays) and `remove <id>` (with
`--tasks move [--to <blueprint>]` or `--tasks delete` when it has tasks).
Agents read the blueprints (`task_blueprints`) but do not change them: they
propose a new blueprint or a change to one (`task_blueprint_propose`), and
the proposal waits in Work › Inbox, or `harness tasks proposals`, beside the
proposed tasks.

## What harness ui shows

Start it with `harness ui`, which serves it until you press Ctrl-C. With
`harness ui --detach` it runs in the background: the command returns once the
page answers, and you can close the console. `harness ui --stop` ends it.

The Avalonia application is embedded in the release executable and opens in your browser. The header's theme
menu lets you choose light, dark or the system setting. Use Ctrl+F (Command+F
on macOS) or the Find field to search text currently rendered on the page;
matched occurrences appear in a selectable preview. Keyboard navigation and
copyable text are supported, though the browser accessibility tree currently
exposes the drawing canvas rather than individual controls. The CLI remains
available for screen-reader workflows.

Each project opens on its Overview: rings for the tasks done and how well
`get_context` answered, each with its trend over the window; what is in
flight or next; and what needs a person, most urgent first. Then:

- **Architecture:** Structure (projects or packages and their smells),
  Layers (a dashed line is a project only built first, through
  `ReferenceOutputAssembly=false`; a NuGet package with a newer stable
  version or a known vulnerability is marked, see Package upgrades and
  vulnerabilities; graphs with more than 24 projects can switch to a dependency
  matrix, where rows reference numbered columns), Packages (the direct
  packages in one table, see Package upgrades and vulnerabilities),
  Complexity (every function by cyclomatic complexity, the most
  complex named; exact C# values from roslyn-backed-mcp where a sync measured
  them, see Exact C# complexity) and Change coupling. A repository with a
  Helm chart also gets Helm Chart (see Helm charts), and one with only Argo CD
  applications or Kubernetes manifests gets Deployment; without code of its own it
  shows only that and Structure.
- **Knowledge:** the memories by type (the team's marked PROJECT, with
  Share with project or Withdraw from project on each card), what applies
  to a path, and the Inbox: proposals to approve and memories a Git change
  removed from project knowledge.
- **Work:** Blueprints, Tasks and the Inbox of proposed tasks, blueprints
  and architecture work.
- **Board:** the tasks as a read-only board, a card per task in a column
  per status: backlog, ready, claimed, in progress, review, done and blocked.
  Deferred tasks are not on the Board; Work › Tasks lists them. A card shows the task's type, id and
  priority, its title, and its blueprint's title in the blueprint's colour.
  The task's id opens it as Work › Tasks does (with Edit and Delete where
  Work allows them).
  Sort the cards by priority, id, name, created or last changed, hide done
  tasks finished more than 1, 3, 7 or 14 days ago, and show one blueprint's
  tasks; the choices are kept for the project on this machine.
- **Agents:** how harness serves your agents and what you can change so it
  serves them better. Under Tools & providers, each provider used here has a
  **Statistics** fold over the report window: for each query type (a
  capability such as callers or impact) its calls, how they turned out (with
  items, truncated, empty, not found, error, timeout), the median and p95
  duration, the average items and answer size, and the last call. **Skipped**
  is what harness did not ask, with the reason: no running server holds the
  workspace yet, or the provider has no index of this repository (with how to
  index it). It is no call and no failure, so it counts in none of the other
  numbers. The calls
  harness makes itself (workspace load, reload and readiness, exact complexity
  during sync, overload lookups, each hop of an impact walk, index refreshes)
  are listed apart from the agents' questions. A chart shows the calls per day
  stacked by result, for all query types or one, and a list shows the recent
  calls with their query, result, duration and error. The counts are kept per
  day for each provider for over a year, so a busy provider does not push out
  the others' history; durations and recent calls come from each provider's
  last 2,000 calls, and the fold says when those reach back less than the
  window. A disabled provider has no card.

  **Packages** (badge *built-in*) is one card for the package providers that
  are part of harness: NuGet, npm and pub, those that serve this project. Its
  statistics name the ecosystem of each query type and each call. The agents'
  questions are their `package_api` calls. The calls harness makes itself are
  the registry requests of its own lookups (Architecture › Packages and the
  update tasks made there): `registry.versions` (a package's versions),
  `registry.vulnerabilities` (known vulnerabilities) and `registry.source` (a
  NuGet source's index), each with its outcome, duration and error. An answer
  from the package cache asks no registry and is no call. Of these lookups the
  last 500 per ecosystem are kept whole. They do not count in the card's
  failure rate or its degraded state. An ecosystem turned off
  (`[providers.npm] enabled = false`) is left out of the card, and a provider
  of your own named `nuget`, `npm` or `pub` keeps its own card.
- **Health:** the checks `harness doctor` runs; a check harness can fix
  itself has Fix it, and a stale index has Sync now.

A project that is not synced (never synced, HEAD moved or the branch changed
since the last sync, the last sync failed, or a provider's index refresh
failed or was still pending in it) shows a notice on its page with the reason and **Sync now**,
which runs `harness sync` for it. The notice says while the sync runs and
goes once the project is synced; a failed sync leaves the error, the end of
its output and what to do. The same sync is **Sync** in the context menu
(right-click, or the Menu key) of a project's row in the sidebar, for any
project and from any page; the row's state mark says why the project is not
synced. One sync per project runs at a time: asking again while it runs (from
the page, the sidebar, Health or another browser) joins it.

harness ui shows itself first and fills in the rest as it is read: the
sidebar with every project's name, then each project's state. A project that
takes longer than a second to read shows three quiet dots, or its state as
it was last seen, until it is read. It is not counted as waiting or failing
meanwhile, the other projects are not held up, and its own page can be
opened: its sections fill in as soon as harness has read it. A project whose
state cannot be read says why, in its row's tip and on its page, where
**Retry** reads it again. If the list of projects itself could not be
loaded, the page says why, also with **Retry**. Whether
codebase-memory's `auto_index` is on is asked once for all projects, so its
warning can join a project's count a moment after the list appears. A change
you make to that setting outside harness ui shows when you open Health, or
within about half a minute of using the pages.

Each blueprint has a colour, one of 16: its id and title are framed in it on
the Board and in Work › Tasks. A new blueprint gets the first colour no other
uses (once all 16 are, they start again from the first); pick another in its
edit dialog, with `harness tasks blueprints edit <id> --color <name>`, or as
`color:` in the backlog file.

The sidebar lists your workspaces, their projects and the projects outside
workspaces by name until you arrange it. Drag a row to place it: a project
among its workspace's projects or among PROJECTS, a workspace among the
workspaces. A line shows where it lands and the dragged row is dimmed; Esc
cancels the drag. Membership changes the same way: drop a project from
PROJECTS on a workspace (its row, highlighted while you hover it, or between
its projects) to add it; drag a workspace's project to PROJECTS, or onto the
drop zone that appears under it, to take it out, with Undo in the toast; drop
it on another workspace to move it there. With the keyboard, Alt+Up and
Alt+Down move the focused row one place. The order is kept on this machine
beside the global config (`ui.json`), so every browser and the desktop app
show the same; a new project or workspace comes last. **Sort by name**, beside
WORKSPACES, forgets the order.

A workspace has the same views over its members. Machine holds this page's
settings, the Board's defaults (the sort and done-age of a project that has
not chosen its own), Agents and providers (Claude Code, Codex, ripgrep, fd,
ripwire and codebase-memory-mcp as found on PATH: one that is detected but not
set up has a button that adds the harness MCP server to the agent's user
configuration or the provider's `[providers.<name>]` table to the global
config; one you do not use is not a warning; a provider started with `dnx` at
a pinned version, such as roslyn-backed-mcp, shows its package and version and,
when a newer stable one is published, **Update** pins it in the global config,
then **Restart** stops its running shared servers so the next question starts
the new version), the SCM connections (add, edit,
remove and test them),
the C# sessions (each shared server with Restart and Stop, or a stopped one with
Start, which starts it and loads its workspace in the background), and the switch for the opt-in developer telemetry. How harness itself performs (relevance per provider, latency)
is for the harness developer: it is not shown here, only sent in that
telemetry if you turn it on.

## Several checkouts of the same code

- **Worktrees** (`git worktree add`) of one repository share one project:
  one `.harness/` database, one memory, one task queue. This is the way to
  work on several branches at once.
- **Separate clones** are separate projects, each with its own `.harness/`.
  Their knowledge does not mix, except what you share through
  `.harness/knowledge.toml` (see Sharing knowledge with the team). To share knowledge between related
  repositories (a service and its library), put them in a workspace
  (`harness workspace`): workspace-level knowledge applies to all members,
  and searches can span them.

## Merge requests and pull requests on GitLab, Forgejo and GitHub

harness lets agents read and review the merge requests of a project hosted on
GitLab (REST API v4), Forgejo (REST API v1, also Gitea) or GitHub (github.com
or GitHub Enterprise Server; there they are pull requests, and agents treat a
PR as an MR, through harness rather than `gh`): list them, read the
details, diff and comments, comment on the whole request or on one changed
line, change the title or description, approve, and open new ones.

**Connect a server once per machine.** Only access tokens are supported: a
GitLab personal, group or project access token, a Forgejo access token, or a
GitHub fine-grained or classic personal access token. Give it only what the
agents should do; [Token permissions](#guide-token-permissions) lists the
scopes and permissions each harness operation needs, per SCM. A GitHub
connection's URL is `https://github.com`, or your Enterprise Server's address
(harness calls its `/api/v3`).

```
harness scm add work --type gitlab --url https://gitlab.example.com --token-stdin
```

and paste the token (`--token-env NAME` reads it from an environment variable
on every call instead of storing it). The type is always given. `harness scm
list` shows the connections with tokens masked, `harness scm set` changes one
and `harness scm remove` drops it. harness ui has the same under Machine › SCM
connections, where the token is a password field that is never shown again.
If your repositories are cloned from another name for the same server (an alias
host name, a proxy path, an SSH host alias from `~/.ssh/config`), add it as an
alias so their remotes still find the connection: `harness scm alias add work
ssh-alias` (or `https://git-alias.example.com`), or in the SCM's dialog in
harness ui. Aliases only match remotes; harness always calls the URL.
Both store them in `scm.toml` beside the global `config.toml`, written so that
only you can read it, with each stored token encrypted by keys in `scm-keys/`
next to it: keep the two together in backups and on other machines (see the
reference's SCM connections for what the encryption does and does not protect).

**Create the token.** harness knows which scopes a GitLab or Forgejo token
needs, so you do not have to:

1. In harness ui, Machine › SCM connections › Add, enter the type and URL and
   choose what agents may do: **Read only** (read merge requests, their changes
   and comments) or **Read and write** (also comment, edit, approve and create
   them).
2. Press **Create token**. The server's token page opens in a new tab with the
   form filled in; sign in if it asks you to. Set an expiry date if the server
   has one, and create the token.
3. Copy the token and paste it into the dialog. harness tests it at once and
   says what it can do. If it lacks rights for what you chose, **Create token**
   is offered again.

Editing a connection offers the same for replacing its token. On the command
line, `harness scm add` (or `set`) without a token prints the link and the
scopes; then run it again with the token:

```
harness scm add work --type gitlab --url https://gitlab.example.com --access read-only
harness scm add work --type gitlab --url https://gitlab.example.com --token-stdin
```

- **GitLab**: the form gets the name, a description and the scopes: `read_api`
  and `self_rotate` for Read only, `api` for Read and write. `self_rotate` only
  lets the token renew itself, so that it can be replaced before it expires. It
  is optional: a token without it is accepted, and GitLab before 17.9 does not
  have it.
- **Forgejo** 15 and later: the form gets the name, access to all repositories
  and the scopes `read:user`, `read:repository` and `read:issue`, or
  `read:user`, `write:repository` and `write:issue`. An older Forgejo and Gitea
  have no such form: choose **Open the token page** and select the scopes that
  the dialog lists. A token's name can be used only once, so change it when you
  already have a token named `harness`.
- **GitHub**: create the token yourself, with the permissions in
  [Token permissions](#guide-token-permissions).

**Check it.** `harness scm test` (or Test connection in harness ui) shows the
server's version and the token's user, or what failed: unreachable, TLS,
token rejected, not permitted, wrong server type, each with its fix. It also
says what the token is good for, for example "Read only: works for reading.
Cannot comment or create merge requests: `api` is missing", and when it
expires ([What a test finds out](#guide-token-permissions) has the details).
It changes nothing on the server. `harness scm add` and `set` and harness ui
test a connection when they save it. `harness doctor` does the same for every
connection, warns if `scm.toml` can be read by others, and says which SCM and
project the current repository is on and whether the token reaches it.

**When a token expires.** harness keeps the expiry date a test found beside the
token, so `harness scm list`, `harness doctor` and harness ui show it with the
days left even when the server cannot be reached. Doctor and harness ui warn
from 14 days before that date, and when the token has expired. Renew a stored
GitLab token before then; for any other token, and for an expired one, create a
new token (Edit the connection in harness ui, or `harness scm set <name>` for
the link) and store it with `harness scm set <name> --token-stdin`. "No expiry
date" means that the server says the token has none; "expiry date unknown"
that no test could tell yet.

**Renew a GitLab token.** Choose **Renew** beside the expiry date in harness ui
(Machine › SCM connections), or run:

```
harness scm renew work                       # asks first; expires in 364 days
harness scm renew work --expires 2027-06-30  # a date of your own
```

GitLab replaces the token with a new one that has the same rights, and harness
saves it and tests the connection. You never see or copy the new token.

- **The old token stops working at once, everywhere it is used**: on other
  machines, in scripts and in CI too. Only harness on this machine gets the new
  one. So renew only a token that harness uses alone; you are asked to confirm
  this.
- The token needs the `self_rotate` scope (GitLab 17.9 and later) or `api`, an
  expiry date, and must not have expired. A token from an environment variable
  and a fine-grained one cannot be renewed. harness says so before it changes
  anything, and what to do instead.
- GitLab allows at most a year, or less when its administrator set a shorter
  limit. When it refuses the date, you see its reason and the old token stays in
  use.
- If GitLab's answer is lost, or the new token cannot be saved, harness says that
  the connection needs a new token and gives the link of the token page. Do not
  renew the old token again: GitLab takes that for a stolen token and revokes the
  new one as well.

Agents cannot renew a token, and `harness doctor` only names the command.

**Which project.** A project needs no setup: harness takes the repository's
git remotes (`origin` first), finds the connection whose host (and path, for
an instance under one) the remote's URL is on, and takes the rest of the URL as
the project: `git@gitlab.example.com:group/sub/repo.git` is `group/sub/repo`.
`harness status` shows it. When the remotes do not say (a mirror, an SSH host
alias), set it in the project's `.harness/config.toml`:

```toml
[scm]
name = "work"
project = "group/sub/repo"
```

**Several connections for one server.** You may add the same server more than
once, with different tokens (your own and a review bot's, say). harness then
cannot tell which one a project should use, and says so. Choose it for this
machine on the project's Agents › Tools & providers page, where the SCM card
under Used here lists the connections serving the project (Automatic goes back
to detecting it), or with:

```
harness scm use bot          # this repository uses SCM bot on this machine
harness scm use --auto       # detect it from the remotes again
harness scm which            # which SCM and project, and how it was chosen
```

The choice is kept in `scm.toml` on your machine, not in the repository:
teammates name their connections as they like. A `[scm] name` in the project's
`.harness/config.toml`, which is shared, still wins over it. The same card tests
the connection and whether the project is reachable with its token, and shows
how often agents called the `scm_` tools and how many calls failed.

**Agentic code review.** Ask your agent to review a merge request, for example
"review merge request 42" or "review PR 42". It reads the request (`scm_get_merge_request_details`),
its diff (`scm_get_merge_request_diff`) and the discussion so far
(`scm_get_merge_request_comments`), reads the code around the changes in the
working tree, then leaves one comment per finding on the line it is about
(`scm_add_merge_request_diff_comment`) and a summary
(`scm_add_merge_request_comment`). Agents change a title or description,
approve, or open a merge request only when you ask: those act as the token's
user. If an agent says no SCM matches the project, `harness doctor` tells why.

**Opening a merge request.** Ask your agent to open one once its branch is
pushed, for example "open a merge request from this branch into main and ask
bob to review it". It calls `scm_create_merge_request` with the source and
target branch, a title and description, and optionally assignees and reviewers
(usernames as the SCM shows them). harness refuses, without creating anything,
when a branch is missing, both branches are the same, a username is unknown, or
an open merge request already merges the same branches (it names that one's
number and link). If the merge request is created but the SCM refuses an
assignee or reviewer (no access to the project, say), the agent gets the new
merge request with a warning naming who was not added and why.

## Token permissions

harness acts as the token's user, so the token decides what agents can do.
Give it the least that covers what you want them to do: a read-only token lets
agents read and review privately (they report findings to you), a writing one
lets them comment, edit, approve and open merge requests. The tables below say
what each harness operation calls and needs; the token's user also needs the
role or access in the project that the SCM itself requires for that action.
They were checked against each provider's documentation in November 2026
(sources under each table).

The operations: **test** is the connection test (`harness scm test`, harness
ui, `harness doctor`); **projects** is `scm_get_projects`; **read** is listing
and reading merge requests, their diffs and comments
(`scm_list_merge_requests`, `scm_get_merge_request_details`,
`scm_get_merge_request_diff`, `scm_get_merge_request_comments`, and finding the
project's SCM project); **comment** is `scm_add_merge_request_comment` and
`scm_add_merge_request_diff_comment`; **edit** is
`scm_set_merge_request_title` and `scm_set_merge_request_description`;
**approve** is `scm_approve_merge_request`; **create** is
`scm_create_merge_request` with its assignees and reviewers.

What a connection test finds out about the token, without creating or changing
anything on the server:

| SCM | What the token allows | Expiry date |
|---|---|---|
| GitLab | Read from the token's own scopes: **Read and write** with `api`, **Read only** with `read_api`; without either the test fails. Not verified for fine-grained tokens, and when GitLab does not show the token's details (an older version, or a group or project token it refuses) | shown |
| Forgejo | Tried out: each missing scope is named. Not verified for writing on Gitea and on Forgejo before 7 | its tokens have none |
| GitHub | Not looked at | shown when GitHub's answers name it; otherwise unknown |

A token that cannot read all that agents need fails the test; one that can only
read passes it. The test looks at the token only: the user's role in a project
(the last column of the GitLab table, for example) can still limit what works.

**GitLab** (personal, group and project access tokens):

| Operation | Calls | Scope | Role in the project |
|---|---|---|---|
| test | `GET /version`, `GET /user`, `GET /personal_access_tokens/self` (the token's scopes and expiry date; any scope) | `read_api` | none |
| projects | `GET /projects?membership=true` | `read_api` | member |
| read | `GET /projects/:id/merge_requests`, `…/:iid`, `…/approvals`, `…/diffs` (or `…/changes`), `…/discussions` | `read_api` | Reporter (Guest cannot see the code of a private project) |
| comment | `POST …/notes`, `POST …/discussions` | `api` | Reporter (Planner and up can comment) |
| edit | `PUT /projects/:id/merge_requests/:iid` | `api` | Developer (or the merge request's author) |
| approve | `POST …/approve` | `api` | Developer by default; with approval rules (Premium, Ultimate), an eligible approver |
| create | `GET /users?username=`, `POST /projects/:id/merge_requests` (`assignee_ids`, `reviewer_ids`); on refusal `GET …/merge_requests?state=opened`, `GET …/repository/branches/:branch` | `api` | Developer (to push the source branch and set assignees and reviewers) |

- `read_api` is read-only: it covers test, projects and read; everything that
  writes needs `api`, which also grants all other API writes the user may do.
- A personal access token acts as you with your roles. Group and project
  access tokens act as a bot user, created with the token, that has the role
  chosen for the token (pick Reporter for reading, Developer to comment, edit,
  approve and create); a project token reaches only its project, a group token
  the group's projects. `read_user` (personal tokens only) covers just the
  token's user, not the rest of the API: use `read_api` or `api`.
- On GitLab.com, group and project access tokens need Premium or Ultimate; on
  GitLab Self-Managed and Dedicated they come with any license.
- GitLab drops assignees and reviewers it cannot add without an error (users
  outside the project; on the Free tier only one assignee is kept): harness
  reports them as warnings.

Sources: [token scopes](https://docs.gitlab.com/security/tokens/access_token_scopes/),
[project access tokens](https://docs.gitlab.com/user/project/settings/project_access_tokens/),
[group access tokens](https://docs.gitlab.com/user/group/settings/group_access_tokens/),
[roles and permissions](https://docs.gitlab.com/user/permissions/),
[merge request approvals](https://docs.gitlab.com/user/project/merge_requests/approvals/),
[merge requests API](https://docs.gitlab.com/api/merge_requests/).

**Forgejo** (and Gitea) access tokens: each scope is `read:` (GET only) or
`write:` (also POST, PATCH and DELETE, and includes read).

| Operation | Calls | Scopes |
|---|---|---|
| test | `GET /version`, `GET /user`, `GET /repos/search`, `GET /repos/issues/search`; `POST /repos/-/-/pulls` and `…/issues`, to see whether the write scopes are refused: no such repository can exist, so nothing is written | `read:user`, `read:repository`, `read:issue` |
| projects | `GET /repos/search`, `GET /user/repos` | `read:repository`, `read:user` |
| read | `GET /repos/{owner}/{repo}/pulls…` (pulls, reviews, review comments, `.diff`), `GET /repos/{owner}/{repo}/issues/{index}/comments` | `read:repository`, `read:issue` |
| comment | `POST /repos/…/issues/{index}/comments` (general), `POST /repos/…/pulls/{index}/reviews` (diff line) | `write:issue`, `write:repository` |
| edit | `PATCH /repos/…/pulls/{index}` | `write:repository` |
| approve | `POST /repos/…/pulls/{index}/reviews` | `write:repository` |
| create | `GET /users/{username}`, `POST /repos/…/pulls` (`assignees`), `POST /repos/…/pulls/{index}/requested_reviewers`; on refusal `GET /repos/…/pulls`, `GET /repos/…/branches/{branch}` | `write:repository`, `read:user` |

- So a read-only token is `read:user`, `read:repository` and `read:issue`; a
  full one is `read:user`, `write:repository` and `write:issue`.
  `read:organization` is not needed: harness reads repositories through the
  repository routes and requests reviews from users, not teams.
- The token's user needs read access to the repository to read and comment,
  and write access to edit others' pull requests, assign, request reviews and
  open pull requests from the repository's branches. Branch protection decides
  whose approvals count.
- Forgejo refuses the whole pull request when an assignee cannot be assigned;
  harness then opens it without assignees and reports them as a warning.

Source: [Forgejo token scopes](https://forgejo.org/docs/latest/user/token-scope/)
(Gitea uses the same scopes).

**GitHub fine-grained personal access tokens** (repository permissions; choose
the repositories, and the organization as resource owner for its
repositories):

| Operation | Calls | Permissions |
|---|---|---|
| test | `GET /meta`, `GET /user` | none |
| projects | `GET /user/repos`, `GET /search/repositories` | Metadata: read |
| read | `GET /repos/{owner}/{repo}`, `…/pulls`, `…/pulls/{n}` (also as diff), `…/pulls/{n}/reviews`, `…/pulls/{n}/comments`, `…/issues/{n}/comments` | Metadata: read, Pull requests: read, Contents: read (the diff) |
| comment | `POST …/issues/{n}/comments` (general), `POST …/pulls/{n}/comments` (diff line) | Pull requests: read and write |
| edit | `PATCH …/pulls/{n}` | Pull requests: read and write |
| approve | `POST …/pulls/{n}/reviews` | Pull requests: read and write |
| create | `GET /users/{username}`, `POST …/pulls`, `POST …/issues/{n}/assignees`, `POST …/pulls/{n}/requested_reviewers`; on refusal `GET …/pulls?head=&base=`, `GET …/branches/{branch}` | Pull requests: read and write, Contents: read; Issues: read and write is an alternative for the assignees |

- Read-only: Metadata, Contents and Pull requests read. To write, raise Pull
  requests to read and write. Metadata read is always part of a fine-grained
  token. GitHub accepts Pull requests or Issues permission for the issue
  routes of a pull request (general comments, assignees).
- An organization can require approval of fine-grained tokens that reach its
  repositories: until an owner approves it, the token is pending and reads
  only public resources (an owner's own token is approved at once). An
  organization can also block fine-grained tokens; then use a classic token.
  Outside collaborators of an organization's repositories must use classic
  tokens.
- Assignees need the token's user to have push access; GitHub ignores others
  without an error, and harness reports them as warnings. Reviewers must be
  collaborators.
- GitHub Enterprise Server has fine-grained tokens from 3.10 (a beta there);
  older versions take only classic tokens, and an enterprise or organization
  may require approval or block them as above.

**GitHub classic personal access tokens:** `repo` for private repositories
(everything above), or `public_repo` when every repository is public; no
scope at all reads only public information. A classic token reaches every
repository its user can; in an organization with SAML single sign-on,
authorize the token for it.

Sources: [permissions required for fine-grained tokens](https://docs.github.com/en/rest/authentication/permissions-required-for-fine-grained-personal-access-tokens),
[managing personal access tokens](https://docs.github.com/en/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens)
(and its [Enterprise Server 3.10 version](https://docs.github.com/en/enterprise-server@3.10/authentication/keeping-your-account-and-data-secure/managing-your-personal-access-tokens)),
[assignees API](https://docs.github.com/en/rest/issues/assignees),
[pull requests API](https://docs.github.com/en/rest/pulls/pulls),
[OAuth scopes](https://docs.github.com/en/apps/oauth-apps/building-oauth-apps/scopes-for-oauth-apps).

## Updating harness

`harness update --check` says whether GitHub has a newer release; the
Machine page of `harness ui` shows the same, with the release notes' link
and an Update button. `harness update` (or that button) installs it: it
downloads the archive for your platform, checks its SHA-256 against the
release's `SHA256SUMS` (a mismatch stops it with nothing changed), and moves
the new executables in beside the running `harness`, the old ones moved
aside and restored if anything fails. The desktop app is updated with it
when it is installed in the same folder. Your files there and your data are
never touched. Restart `harness ui` and the desktop app to use the new
version. The Machine page asks GitHub by itself at most once a day; with
`[update] check = false` in the global config it does not ask by itself.
`harness update --check`, and **Check for updates** on the Machine page (the
update state beside its heading, when pointed at or focused), ask GitHub
every time. `prerelease = true` counts prereleases.

After updating (or replacing the binaries by hand), run `harness migrate`
once, from anywhere. It brings the machine up to date first: the global
`config.toml`, the user and workspace knowledge databases, and the MCP entries and client hooks harness
installed for you. Then it brings every registered project up to date
(`harness projects list`), several at a time (`--jobs`). Each project gets
what `harness init` would do: its config and its database, migrated after a
backup. The harness section in AGENTS.md / CLAUDE.md, the Git and client hooks
and the MCP entries it already has are restated as this version writes them.
Finally every worktree that still exists is synced. Nothing is installed that
was not there. A project whose folder is gone is skipped, never forgotten, and
the summary says how to restore or forget it. `--dry-run` shows what would
change, and `--json` gives the result per project. You no longer need to run
`harness init` and `harness sync` in every project by hand.

## Text and file search

Harness searches the working tree itself whenever ripgrep (`rg`) and `fd`
are installed: agents get live text and file search with nothing to
configure, and no separate rg-fd-mcp server is needed. Install them once
per machine.

**Windows** (x64), with winget:

```powershell
winget install BurntSushi.ripgrep.MSVC
winget install sharkdp.fd
```

or with Scoop (`scoop install ripgrep fd`) or Chocolatey
(`choco install ripgrep fd`). winget puts the commands on `PATH` through
`%LOCALAPPDATA%\Microsoft\WinGet\Links`, which only new terminals see.

**Linux** (x64 and arm64):

| Distribution | Command |
|---|---|
| Debian, Ubuntu | `sudo apt install ripgrep fd-find` (fd is installed as `fdfind`; harness finds it) |
| Fedora, RHEL (EPEL) | `sudo dnf install ripgrep fd-find` |
| Arch | `sudo pacman -S ripgrep fd` |
| Alpine | `sudo apk add ripgrep fd` |

**macOS** (Apple silicon), with Homebrew:

```sh
brew install ripgrep fd
```

Anywhere with a Rust toolchain, `cargo install ripgrep fd-find` works too.
Check the install with `rg --version` and `fd --version` (`fdfind
--version` on Debian and Ubuntu), then run `harness doctor`: its `search`
line says which tools it found. Harness looks for the tools once per
process, so restart harness ui and your agent sessions (which start
`harness mcp`) after installing.

Without fd, file search still works through `rg --files`. Without either,
`harness doctor`, `harness report` and `provider_status` say so with the
command above. Searches honour `.gitignore` and `.ignore` as rg and fd do.
The reference (Providers) has the settings and how to turn it off.

## Projects with their own nuget.config

`package_api` (search a package, its versions and vulnerabilities, its
public types and their definitions, and the agent skills it ships) is
answered by harness itself in every C# repository: no server to start,
nothing to install. It reads packages
from the sources the repository's NuGet configuration resolves to, as
`dotnet restore` does: the `nuget.config` files from the repository up,
then your user-level `NuGet.Config`, with `<clear/>`, disabled sources,
package source mapping and `packageSourceCredentials`. A repository that
clears nuget.org for a private feed, or maps its packages to one, therefore
needs nothing in `config.toml`; keep feed credentials in the NuGet
configuration or in environment variables it names, never in
`config.toml`. Without any `nuget.config`, nuget.org is used.

Answers are kept in the same NuGet cache as the package marks in
Architecture (24 h), and a package whose version is restored on the
machine (`~/.nuget/packages`) is read from there without a download.
`HARNESS_NUGET_OFFLINE=1` answers from the cache alone, and
`[architecture.packages] enabled = false` turns NuGet lookups off, this
one included. To turn only `package_api` off:

```toml
# .harness/config.toml
[providers.nuget]
enabled = false
```

Architecture › Structure and Layers read .NET, Go, TypeScript/JavaScript and
Dart projects. A Flutter app shows the folders below `lib`, with each
`lib/sections/<name>` or `lib/features/<name>` a unit of its own; a pub
workspace shows its packages. The reference's *Dart and Flutter structure*
says how units, references and layers are read.

A Flutter app, one with a `pubspec.yaml`, is recognised as a Dart project:
the Gradle build in its `android` folder does not make it Java,
`*_test.dart` files count as tests, and generated files such as `*.g.dart`
and `*.freezed.dart` are left out of findings. A provider's `languages` key
accepts `dart`. Repeated code and complex functions are found in Dart too;
`[architecture.complexity.dart]` sets its own thresholds, and the reference's
*Dart repeated code and complexity* says what counts.

In a TypeScript/JavaScript repository, including a .NET one with a front
end such as `src/App/ClientApp/package.json`, the built-in npm provider
answers `package_api`'s `search` and `info` for npm packages the same way,
from the registries your `.npmrc` files name (a scope's own registry and
token included). Pass `ecosystem = "npm"` (or `"nuget"`) when a name exists
in both; without it, `info` asks the ecosystem whose manifests reference
the package. `[providers.npm] enabled = false` turns it off.

In a Dart or Flutter repository the built-in pub provider does the same
from pub.dev (`ecosystem = "pub"`, or `pub:http`; `[providers.pub]
enabled = false` turns it off). A search gives names only, so ask for
`info` next. A package that your `pubspec.yaml` or `pubspec.lock` takes only
from Git, a path, the SDK, another package server or the repository itself
is asked about nowhere: `package_api` says so instead of sending its name to
pub.dev, NuGet or npm.

Earlier versions started NugetMcpServer with `dnx` for this; `harness init`
and `harness migrate` remove a `[providers.nuget]` table that only set that
server up, and `harness migrate` names the keys of one you changed, which
harness now ignores. The reference (Providers › Projects with their own
nuget.config) has the details.

roslyn-backed-mcp (compiler-exact C# callers, references and impact) is
started with `dnx` too, at a pinned version, so it needs only the .NET 10
SDK and no install. Switch it on for this machine in harness ui, without
editing a file: Machine › Tools lists **Roslyn-Backed-MCP** (*Not installed*
until `dnx` is found), and Architecture › Side effects (listed for projects with
C# code) has an **Enable** button while no provider answers it. Both write
`[providers.roslyn-backed-mcp]` with `enabled = true` to the global
configuration, which takes the pack's version. After a sync, harness asks it
about the C# files that changed (exact complexity, side effects and dead code) in the
background, giving way to agents' questions, with no agent session open; Architecture › Side effects shows how
far it is and can stop it. It starts in the repository, so its first start
downloads the package through the repository's NuGet configuration; if
that configuration cannot reach nuget.org, give it the source the same
way:

```toml
# .harness/config.toml
[providers.roslyn-backed-mcp]
command = "dnx"
args = ["Darylmcd.RoslynMcp@5.6.0", "--yes", "--source", "https://api.nuget.org/v3/index.json"]
```

Its settings (the folders it may read, how long a load may take, how many
calls it answers) are checked against the repository and what the provider
was measured doing: `harness doctor` reports **roslyn-config** before a
question fails, and its Fix (in Health, or `harness doctor --fix
roslyn-config`) writes the values it proposes, then offers to restart the
running server. The reference (Providers › Roslyn-Backed-MCP settings) lists
them.

Harness loads the repository's solution into it in the background when an
agent session starts, so the first C# question does not wait for the load,
and reloads it after a checkout, merge or pull that changed a solution or
project file. The shared server stops after `idle_minutes` (120) without a
question; it then starts again, and loads the solution, in the background on
the next sign of work: any harness MCP call of a session on the repository, or
a sync (the Git hooks or `harness sync`). The call that started it does not
wait for it. Its state (loading, ready, what the server says is missing, or
the error of a failed load) is the **workspace** check in Health and
`harness doctor`, and is shown on each shared server in Machine › Tools; a
failed load has a Fix that loads it again, and Restart. The reference
(Providers › Roslyn-Backed-MCP workspace) explains each state.

When a harness release pins a newer version, `harness update` (and
`harness migrate`) moves a pin like this one, which names the version an
earlier harness pinned, to the new one; a version you chose yourself is kept
and reported, and Machine › Agents and providers offers its update.

## Package upgrades and vulnerabilities

Architecture marks each package a manifest references directly: the NuGet
packages of each `.csproj`, the npm packages of each `package.json` (a
ClientApp beside the .NET projects included) and the pub packages of each
`pubspec.yaml`, in Architecture › Packages,
in the Layers side panel's package list (.NET) and in a workspace's Version
drift table for the members' own NuGet packages:

- **ⓘ** (the info colour): a newer stable version is published, e.g.
  "Newer stable version 9.0.3 available (you use 8.0.1)". Pre-releases are
  never offered; a package on a pre-release is compared with the stable
  versions above it.
- **⚠** (gold for low and moderate, red for high and critical): the version
  in use falls into a known advisory's range. The tooltip names the
  severity, the advisory's link, the affected versions and the first fixed
  version when known.
- **deprecated** (npm): the registry deprecates the version in use; the
  tooltip gives its message.
- **deprecated** (pub): the package is discontinued; the tooltip names the
  package that replaces it, when pub.dev does.
- **retracted** (pub): the publisher withdrew the version in use; move to
  another one. A retracted version is never offered as the newer one.

Both marks can be reached with Tab and read by screen readers. Versions
managed centrally (`Directory.Packages.props`) count; a version harness
cannot resolve (`$(Property)`, `1.*`, an open range) gets no mark, and
transitive packages are not looked at (`dotnet list package --vulnerable
--include-transitive` covers those). A pub package is looked up at the
version `pubspec.lock` records, and only when it comes from pub.dev; one from
the SDK, Git, a path or another server gets no marks, and its name is not
sent anywhere. An npm package is looked up at the
version its lock file installs (`package-lock.json`, `npm-shrinkwrap.json`,
`yarn.lock` of Yarn 1 or Yarn 2+, or `pnpm-lock.yaml` of pnpm 3 to 12, with
lockfileVersion 5.x, 6.0, 6.1 or 9.0, but not the `v13` format of pnpm 13,
experimental in pnpm 12); without one it shows the range `package.json` declares
and no marks, and says why (no lock file, or a workspace, file, git or URL
dependency that does not come from the registry).

The data comes from the package sources your NuGet configuration resolves
to (nuget.config from the repository up, then the user-level NuGet.Config,
with `<clear/>`, disabled sources and package source mapping), nuget.org
when nothing else is configured. A private feed is read with the
credentials of its `packageSourceCredentials` (a `ClearTextPassword` may
name an environment variable, `%FEED_TOKEN%`; an encrypted `Password` is
read on Windows only). Answers are cached on this machine for a day, so the
view draws at once and the marks follow; offline, the view stays as it is
with a short note. npm packages come from the registries each package
folder's npm configuration names (`.npmrc`, with its tokens and the CA
certificates of `ca` and `cafile`, trusted beside the system's for npm
registries alone); see the reference's *npm registries*. pub packages come
from pub.dev alone, without a login; see the reference's *pub.dev*.

When a source cannot be read, Architecture › Packages names it with its URL,
says why and how to fix it, for example:

> **https://npm.example.com/ (registry) could not be read**
> TLS failed, the certificate's issuer is not trusted: npm.example.com
> presents a certificate issued by "Example Root CA", which is not in this
> computer's trust store
> Fix: if that is your organization's CA, or one you trust, add its root
> certificate to the Windows trust store: …; or, for npm registries alone,
> name its PEM file in .npmrc: cafile=<ca.pem>, …

The reason tells a refused certificate (an issuer that is not trusted,
another host's name, an expired one) from a host name that cannot be
resolved, a refused connection, no answer in time, a proxy, a refused
credential and an address that is no NuGet feed or npm registry; the
reference's *When a package source cannot be read* lists them. `harness
doctor` (`package-sources`, `npm-registries`, `pub-registry`), Machine › Agents and
providers and `package_api` give the same reason and fix.

NuGet's package source mapping can leave packages without any source:
typically the user-level `NuGet.Config` maps `*` to `nuget.org`, while the
repository's `nuget.config` clears the sources and adds its own feed, but not
the mapping. `dotnet restore` refuses such packages (NU1100), so harness reads
no source the mapping excludes. Architecture › Packages says instead how many
packages have no source, which file the mapping comes from and how to fix it,
and `harness doctor` (`package-sources`) warns with the same text:

> **12 packages have no source**
> package source mapping in C:\Users\you\AppData\Roaming\NuGet\NuGet.Config gives
> Acme.Core, Acme.Http, Acme.Json and 9 more no source; it names nuget.org
> (not a source here)
> Fix: add `<packageSourceMapping><clear /></packageSourceMapping>` to the
> repository's nuget.config, or map the packages to one of its sources there

To map them instead, add this to the repository's `nuget.config`, with the key
of one of its sources:

```xml
<packageSourceMapping>
  <packageSource key="your-feed"><package pattern="*" /></packageSource>
</packageSourceMapping>
```

When the mapping is in the repository's own file, add the pattern there. A
mapping that names a disabled source says so, with `dotnet nuget enable
source`. Packages that are mapped to a source keep their marks.

Architecture › Packages lists every package referenced directly once per
ecosystem, with the versions its manifests use; when the repository has
packages of several ecosystems, each row names its ecosystem under the
package, so equal names stay apart. A row shows a tick when the newest
stable version is used, else an exclamation mark with that version, a
*deprecated* pill for a deprecated npm version or a discontinued pub package,
a *retracted* pill for a retracted pub version, and the known advisories
with their severity (high and critical stand out). Clicking a vulnerability
badge (or Enter or Space on it) copies its advisory's link to the clipboard and
says so; harness does not open the link. *Create task* on a row,
or *Create task for all*, makes one ARCH task to update the outdated or
vulnerable packages, with the versions in use, the version to move to, the
advisories (and a deprecation or retraction) in its goal and the manifests using
them in its notes and scope; the packages link to it (through their
`vulnerable-package` and `outdated-package` findings), so the row shows the
task's id, which opens it.

What the package sources answer is kept for 24 hours, so opening the page
usually asks nobody. *Last checked 6 h ago* above the table is the age of the
oldest answer behind the marks (its tooltip gives the exact local time);
*No successful check yet* means that no source has answered. **Check now**
asks the sources again for the packages on the page, whatever the age of the
answers, and updates the marks and the time in place. If a source fails or
nothing comes within 30 seconds, the page says why and keeps the earlier
marks with their time. An ecosystem kept offline by `HARNESS_NUGET_OFFLINE`,
`HARNESS_NPM_OFFLINE` or `HARNESS_PUB_OFFLINE` is not asked, which the page
says too. Package findings follow at the next sync, which reads only what is
kept.

A vulnerable package, NuGet, npm or pub, is also an architecture finding
(`vulnerable-package`: a warning for low and moderate, a problem for high
and critical, keyed by its manifest and name), with the usual marks (by
design, review); a sync builds these findings from the package cache alone
and never waits for a source or registry. Turn on `outdated = true` under
`[architecture.packages]` to get an info finding per outdated package too,
or `enabled = false` to read no package source at all (then there is no
*Check now* either).

## Helm charts

Architecture › Helm Chart draws what a chart of the repository deploys. harness
renders the chart itself, without `helm`, a cluster or the network, and never
changes it. The section is listed when the repository has a `Chart.yaml`: last,
or first and opened by default when there is no code beside the chart.

- **Environment:** the combo above the graph lists the environments harness
  finds from the chart's value files, `default` being the chart's own values. A
  *layer over* another one is a folder of values that is only a part and is
  read together with it. With several charts, another combo chooses the chart. Both
  choices are in the address, so a link opens the same graph, and the last ones are
  remembered for the project.
- **Graph:** a row each for entry, services, workloads, configuration and
  storage. The buttons above it show or hide a kind and give its count; access
  (accounts and roles) and other kinds are off until you turn them on. Tab
  reaches the graph, the arrow keys, Home and End move in it, and Enter selects. In
  a large graph the lines show for the resource in focus only, and *Show only
  what is linked with it* reduces the graph to one application.
- **A resource:** select one to see its images, replicas, ports and hosts, what it
  uses and what uses it, its template and its YAML. A Secret shows its keys and
  never its values. The release's name and the namespace `default` are
  assumed: the real ones are not in the repository.
- **Compare with** marks the resources that are added, removed or changed against
  another environment; select one for the changed fields. The page says when a
  failed template or a missing chart may be the reason for a difference, and
  names the Secrets of which only the keys were compared.
- **Missing charts:** a chart may need others that are not in the repository.
  They are listed, and **Download** fetches them after it has shown you the charts
  and the hosts it would ask. They go into harness's own cache, not into the
  repository. Opening the page asks no chart repository.
- **Files that could not be rendered** are listed with the reason beside what did
  render: the chart itself stops there, it needs a chart that is not here, or
  harness's renderer cannot do it yet, which is no fault of the chart.

### Argo CD applications and Kubernetes manifests

The same section shows the Argo CD applications and the plain Kubernetes
manifests of a repository. It is called Helm Chart when there is a chart too, and
Deployment when there is none. **Show** chooses what you see:

- **Overview** has a box for everything: the applications in a row per sync wave,
  in the order Argo CD syncs them, then the charts and the folders with
  manifests. An application names its source with the version, and where it deploys to;
  a green edge marks what comes from this repository. Point at one to see which
  folder or chart it deploys, select it to open it.
- **An application** shows its order, destination, sync policy and sources above
  the graph of what it deploys: manifests and charts of this repository at once, a
  chart of a registry after **Download**, with the values the application gives.
  *Show its YAML* hides those values, as they may be secret. When the chart is one of
  another project harness knows on this machine, a button opens that project's
  Helm Chart.
- **What is somewhere else,** such as another Git repository, is named and not
  drawn: harness never fetches it. An ApplicationSet is listed, but
  not the applications its generators make.
- **Manifests** are grouped by folder and drawn like the resources of a chart. A Secret
  shows its keys only. Chart templates, value files, workflows, compose files,
  kustomizations and folders of tests and examples are not among them.

### Problems

**Problems of a chart** are smells in Architecture › Structure, found by each
sync: a template that fails, a dependency without a fixed version, a chart that
would be packaged with the whole repository, a plain credential in a value file (named
by its key, never shown), a reference to something that is not there, an image
without a fixed tag, a container without requests, limits or a readiness probe.
Applications and manifests are looked at in the same way; an application whose chart
has no exact version (`*`, `1.x`) is one more. Mark one by design or make a task
of it as usual. Harness changes none of them. `[architecture.deployment]` sets the levels.

The reference's *Helm charts: environments, resources and links*, *Argo CD
applications and manifests*, *Problems of Helm charts* and *Helm chart dependencies* have the rules and limits.

## When something seems off

- `harness doctor` checks the installation, the database, the clients'
  configuration and every provider, and says how to fix what it finds.
- `harness status` shows the project's state; harness ui shows the same
  per project, with the agents' tool calls and how well `get_context`
  answered. Health's Fix it runs a check's fix when harness can do it
  itself.
- `harness report` lists what you can change so harness serves your agents
  better (providers, hooks, instructions, knowledge), each with what to
  do.
- If agents do not use harness, check that CLAUDE.md (or AGENTS.md for
  Codex) holds or imports the harness section (`harness instructions`
  adds it) and that the session-start hook is installed
  (`harness hooks install --kind claude-code`).
- If the desktop app (`harness-ui-app`) closes by itself, look in
  `harness-ui-app.log` in the folder `harness/ui-app` of your local
  application data: `%LOCALAPPDATA%` on Windows, `~/.local/share` on Linux,
  `~/Library/Application Support` on macOS. It holds the time, the version
  and the error with its stack, not what the server answered, so no tasks
  or knowledge. It starts over at 512 KB, keeping the one before as
  `harness-ui-app.previous.log`. Windows' Event Viewer has the same error
  under .NET Runtime.
- If the desktop app says that something listens on its address but has not
  answered yet, wait: it goes on by itself once a busy harness ui answers. If
  it gives up after 60 seconds, stop the harness ui on that address and open
  the app again, or start the app with another address:
  `harness-ui-app 127.0.0.1:17478`.
- "no answer within 100 s" in harness ui means the server took longer than
  the page waits. What the page shows stays; use Retry, or do nothing: the
  next change loads it again. A change you made may still have been done, so
  look before you repeat it.
