# SCM integration

Source: [`src/Harness.Scm`](../../src/Harness.Scm).
Harness.Scm is a provider-neutral library for SCM servers (GitLab, Forgejo, GitHub):
the contracts that providers implement, the shared models and errors, and the
matcher that maps a repository's git remote URL to a configured SCM. It has no
project references, so any harness assembly allowed to reference it can use SCM
features without pulling in storage, MCP or the web stack.

| Assembly | Responsibility | Project dependencies |
| --- | --- | --- |
| Harness.Scm | Contracts, models, errors, remote URL parsing and matching | None |
| Harness.Scm.Gitlab | GitLab REST API v4 provider | Harness.Scm |
| Harness.Scm.Forgejo | Forgejo REST API v1 provider | Harness.Scm |
| Harness.Scm.Github | GitHub REST API provider (github.com, Enterprise Server) | Harness.Scm |

Mcp may reference Harness.Scm (its tools take the contracts), Infrastructure
implements its configuration store (so Agents, through Infrastructure, sees it
too), and Cli composes the providers. `Directory.Build.targets` enforces this graph like the rest of
harness's assemblies.

```mermaid
flowchart TD
    Gitlab[Harness.Scm.Gitlab] --> Scm[Harness.Scm]
    Forgejo[Harness.Scm.Forgejo] --> Scm
    Github[Harness.Scm.Github] --> Scm
    Mcp --> Scm
    Infrastructure --> Scm
    Cli --> Gitlab
    Cli --> Forgejo
    Cli --> Github
    Cli --> Scm
```

## Contracts

`IScmProvider` is one SCM implementation, keyed by `ScmKind` (`gitlab`,
`forgejo`, `github`). `Connect(ScmConnection)` returns an `IScmClient` bound to one
server and token. `ScmProviderRegistry` holds the providers and connects
through the one of a connection's kind. A client offers:

- `TestConnectionAsync`: the server's version, the token's user, what the
  token's scopes allow (`ScmTokenAccess`) and when it expires
  (`ScmTokenExpiry`), or a categorised failure; it never throws for a failed
  check (see [Token check](#token-check));
- projects: list (search, visibility) and get one;
- merge requests: list by state (opened, merged, closed), details, comments,
  a general comment, a comment on one diff line (path, line, `new` or `old`
  side), the diff within a byte budget, title, description and approval;
- `CreateMergeRequestAsync(project, ScmNewMergeRequest)`: opens a merge request
  (source and target branch, title, description, assignee and reviewer
  usernames) and returns `ScmCreatedMergeRequest`, the new `MergeRequest` with
  warnings for assignees or reviewers the server refused once it existed.

A project is named by the full path the API uses (`group/sub/repo` on GitLab,
`owner/repo` on Forgejo and GitHub); a merge request by its project-scoped
number (GitLab iid, Forgejo pull request index, GitHub pull request number). Models (`ScmProject`, `MergeRequest`,
`ScmComment` with an optional `ScmDiffPosition`, `ScmFileDiff`,
`ScmMergeRequestDiff`, `ScmApproval`) are plain records; a provider maps its
server's JSON into them with source-generated System.Text.Json metadata, so the
libraries stay trimmable and Native AOT clean. `ScmLimits` bounds every call:
timeout, pages followed, page size and the longest Retry-After waited once.

## Errors and tokens

Failures throw `ScmException` with an `ScmErrorKind`: `unreachable`, `tls`,
`unauthorized`, `forbidden`, `not_found`, `wrong_server` (the URL does not
answer like the configured type), `invalid` (the server refused the content,
e.g. a line outside the diff), `rate_limited` and `server`. `ScmErrors` maps
HTTP statuses and transport failures to kinds and gives each kind a fix hint.

Only token authentication is supported. `ScmEndpoint` (name, kind, base URL)
is what may be shown and matched; `ScmConnection` adds the token and prints
it only masked (`ScmTokens.Mask`: `****` and the last four characters).
Exception messages never contain the token; providers pass any server text
through `ScmErrors.Redact` before using it. The scopes and permissions each
operation needs per SCM are in the user guide's Token permissions section
(`src/Harness.Web/Documentation/guide.md`, `harness docs guide-token-permissions`).

`ScmMergeRequestCreation` holds what creating does the same way on every SCM.
`Normalize` trims the request and refuses, as `invalid` and before any call, a
missing branch or title and a merge request into its own branch; usernames
lose a leading `@`, blanks and duplicates. Each provider checks every username
first and refuses unknown ones by name (`UnknownUsers`), so nothing is created
for a typo. When the server refuses the create with `invalid` or `not_found`,
`ExplainAsync` looks for an open merge request from the same source into the
same target (the error names its number and URL) and then for a missing source
or target branch; lookups that fail leave the server's error as it was. An
assignee or reviewer the server refuses or silently drops after the merge
request exists becomes a warning (`Warning`, `Missing`), never a failure.

## Matching a remote

`ScmRemoteUrl.TryParse` accepts `https://` and `http://`, `ssh://[user@]host[:port]/path`
(also `git+ssh://`), `git://` and scp-like `[user@]host:path` remotes, with or
without `.git` and a trailing slash. Windows drive paths (`C:\repo`), other
local paths and `file://` are not remotes.

`ScmMatcher.Match(endpoints, remote)` chooses the configured SCM for a remote:

1. the host must equal the SCM's base URL host, ignoring case;
2. an http(s) remote must use the same port (default ports count as equal);
   ssh and git remotes may use any port and user, since SSH is served apart from
   the web server;
3. the SCM's base path (an instance under `https://host/gitlab`) must prefix an
   http(s) remote's path; an ssh remote may include it or not, as GitLab's SSH
   clone URLs leave the relative URL root out;
4. the rest of the path is the project: at least `namespace/repo` on GitLab
   (nested groups allowed), exactly `owner/repo` on Forgejo and GitHub;
5. of the SCMs that match, the one with the longest base path wins; equally
   long matches are reported as ambiguous instead of guessed.

An SCM may also have aliases (`ScmEndpoint.Aliases`, parsed by `ScmAlias`):
other host names or base URLs under which its server is reached, for
repositories cloned through an alias FQDN, a proxy path or an SSH host alias
from `~/.ssh/config` while the connection's `url` is the canonical API address.
Aliases only match remotes; API calls always go to the `url`. Each alias is
scored like the URL, and the SCM takes its best score:

- a host name alone (`ssh-alias`, `git-alias.example.com`) matches that host
  over every protocol and port, with the URL's base path, as in rules 2-3;
- an `https://` or `http://` base URL matches like the URL does, its own path
  standing for the URL's base path (`https://proxy.example.com/scm` serves
  `https://proxy.example.com/scm/group/repo` as project `group/repo`);
- an `ssh://[user@]host[:port][/prefix]` base URL matches only ssh and git
  remotes, on its port when it names one, and its path prefix is required.

Aliases are normalised (lower-case host and scheme, no default port, no user,
no trailing slash). An alias that two SCMs share makes the remote ambiguous
like any other equal match, so it is never chosen silently.

A result without a match carries the reason (the remote's host and path and the
SCMs configured), so callers can tell the user what to change.

## Token check

A connection test also says what the token is good for. `ScmTokenAccess` holds
a verdict (`Yes`, `No`, `NotVerified`) for reading and for writing, the missing
scopes by name and the sentence every front end shows (`Summary`): **Read only**
or **Read and write**. A token that cannot read what agents need fails the test
as `forbidden`; a read-only one passes. It is about scopes only, so a passed
test adds that the user's role in a project can still limit what works
(`RoleNote`). `ScmTokenExpiry` is an instant or `Never`; unknown is null.

The test never creates or changes anything on the server. How each provider
finds out:

- **GitLab**: `GET /personal_access_tokens/self` answers a token with any scope
  its `scopes` and `expires_at` (midnight UTC as that day starts). It is also
  asked when `GET /version` or `/user` is refused with 403, so the missing
  scope can be named. A fine-grained token (`granular`) and a token whose
  details GitLab refuses are not verified, never a failure.
- **Forgejo**: a call that lacks a scope is refused with 403 "token does not
  have at least one of required scope(s): …". Reading asks for one item of
  `/repos/search` and `/repos/issues/search`. Writing sends an empty object to
  `POST /repos/-/-/pulls` and `/repos/-/-/issues`: `-` is not a valid user
  name and a reserved repository name, so that repository cannot exist, and the router checks
  the scope (the `/repos` group's middleware) before it looks the repository up
  (the inner group's), so the answer is 403 without the scope and 404 with it.
  Read in `routers/api/v1/api.go` of Forgejo 7 and 11 to 17 (17.0.2 included);
  on other servers (Gitea, an older Forgejo) a 404 counts as not verified. Forgejo's
  tokens have no expiry date (17.0.2).
- **GitHub**: the scopes are not looked at. The answers to a token with an
  expiry date carry `github-authentication-token-expiration`
  (`2027-03-01 09:30:00 UTC`, or an offset instead of `UTC`); without the
  header the expiry is unknown.

`ScmProviders.TestAsync` and `ScmDoctor.TestAllAsync` keep the expiry a test
found with `IScmConfiguration.RecordExpiryAsync`, which stores it only while the
SCM of that name still has the tested type, URL and token. So every test of a
saved SCM (harness ui, `harness scm test`, doctor) refreshes it, and `harness scm
add` and `set` and harness ui's form test what they saved. A test that cannot
tell the expiry leaves the stored one.

## Creating a token

`IScmProvider.NewToken(endpoint, level)` says how the user creates a token for
`ScmTokenLevel` `ReadOnly` or `ReadWrite`: `ScmNewToken` holds the link to the
server's form with everything filled in, the plain token page, the scopes and a
note; null (GitHub) means there is no such link. It is the only place that
builds these links, for harness ui and the command line alike. They are built
from the normalised base URL (http or https, its path kept, no user name) by
`ScmNewToken.Address`, which percent-encodes the values, and never see a token.

- **GitLab** (documented): `/-/user_settings/personal_access_tokens` with
  `name`, `description` and `scopes` (`read_api,self_rotate` or `api`).
  `self_rotate` (17.9) lets a token renew only itself. The token check never
  asks for it.
- **Forgejo 15 and later** (not documented; `NewAccessTokenGetForm` and
  `access_token_edit.tmpl` of 17.0.2): `/user/settings/applications/tokens/new`
  with `name`, `resource=all` and one `scope` per scope. The version is not asked
  for, since a server may refuse it without a token. So the scopes and the plain
  page `/user/settings/applications` are always shown too, for Forgejo before 15
  and Gitea, which have no such form.

`harness scm add` without a token fails as before and adds these lines to the
message; `set` writes them to standard error, so `--json` output stays as it is.

## Renewing a token

`ScmRenewals` (Cli) renews a stored GitLab token for `harness scm renew` and
harness ui's Renew. `IScmProvider.Renewer(connection)` gives the provider's
`IScmTokenRenewer`; null (Forgejo, GitHub) means that it cannot. It is not part of
`IScmClient` or `IScmConfiguration`, which is what the MCP tools work with, so
nothing an agent calls can reach it. Doctor only names the command.

GitLab's `POST /personal_access_tokens/self/rotate` (`rotate_service.rb`) revokes
the old token and creates the new one in one transaction: a refusal leaves the
old one valid. It needs `api`, or `self_rotate` from 17.9, takes `expires_at` (at
most 365 days ahead, 400 behind a feature flag, less by an administrator's
setting) and answers the new token once. A rotation asked for with a token that
was already rotated makes GitLab revoke the whole family, the new token included
(`auth_finders.rb`), so the order is strict (`ScmConfigurationFile.ReplaceTokenAsync`):

1. Take `scm.toml.lock` and keep it to the end. Another writer gives up after
   10 s with nothing changed.
2. Read the file again: the token must still be the one the renewal started with,
   so the second of two renewals stops here.
3. `GET /personal_access_tokens/self`: scopes, expiry, not fine-grained. This
   request has no such effect, whatever the token.
4. Prove that the new token can be saved: encrypt and decrypt a probe, and write
   the file as it is through the same steps.
5. Send the POST once. From here on nothing is cancelled.
6. Save the new token, twice at most; reading it back decides whether it is saved.

`ScmHttpClient.PostOnceAsync` sends step 5: no retry after 429, no redirect
(`DirectHandler`), and content that fails when anything below sends it again. Only
a JSON answer with a client error, or a 429, counts as a refusal. Everything else
after the first byte was sent (a timeout, a lost connection, a 5xx, a proxy's page,
an answer without a token) has `ScmException.OutcomeUnknown`, and its message never
quotes the answer. `ScmRenewal.State` tells the ends apart: `Renewed`, `Refused`
(nothing changed) and `TokenLost` (the user needs a new token; with the token page).

A renewal goes on when the page or the command that asked for it is gone. harness
ui waits for it before it exits (`ScmRenewals.SettledAsync`), and `harness ui
--stop` waits for the lock before it kills a server that does not stop.

## Machine configuration

SCM connections are machine-wide: `IScmConfiguration` (in Harness.Scm) lists,
finds, adds, updates and removes them, and `ScmConfigurationFile`
(Infrastructure, `src/Harness.Infrastructure/Scm`) implements it over
`scm.toml` beside the global `config.toml`, one `[scm.<name>]` table per SCM
with `type`, `url`, optional `aliases` (an array of strings) and
`token_protected` (the token encrypted) or `token_env`. A file without
`aliases` reads as before. `token_expires` (a date, a UTC time or `never`) is
the token's expiry as the last test found it; a missing or unreadable one is
unknown. It is dropped when the token, its variable, the type or the URL
changes. Beside `token_env`, `token_expires_for` holds half of a SHA-256 of the
token it was read for, and the date shows only while the variable holds that
token; beside a plain `token` it is ignored.
`ScmEntryRules` validates
names (1-64 letters, digits, `-`, `_`, `.`; unique ignoring case), types,
base URLs, aliases (each a host name or an http(s)/ssh base URL without query,
fragment or web password, none twice and none the SCM's own URL or its URL's
host), tokens and variable names, and failures throw
`ScmConfigurationException`. Aliases are checked on every add, update (against
the URL as changed) and read; `UpdateAliasesAsync(name, edit)` changes them under
the file lock for `harness scm alias add|set|remove` (`ScmAliasEdits`), and
`ScmEntryChange.Aliases` replaces them all (harness ui). A rename keeps them
and removing the SCM removes them.

Entries come back as `ScmEntry`: endpoint, token source and the token masked,
plus whether a stored token is still unencrypted (`PlainText`) or cannot be
decrypted (`TokenError`, with the fix). Only `Resolve(name)` returns an
`ScmConnection` with the token, decrypted from the file or read from the named
environment variable at that moment; a token that cannot be decrypted throws
`ScmConfigurationException` naming the SCM and `harness scm set <name>
--token-stdin`. Writes take the
machine-file lock (`scm.toml.lock`), write a temporary file restricted to the
owner before any token is in it (an owner-only, non-inherited ACL on Windows,
mode 600 elsewhere), and replace the file atomically, so a file whose
permissions were widened is tightened by the next write. `Inspect()` reports
whether the file exists, parses and is owner-only, and the same for the key
folder, for doctor.

### Token encryption

`ScmTokenProtector` (Infrastructure) encrypts stored tokens with ASP.NET Core
Data Protection (`DataProtectionProvider.Create`, package
`Microsoft.AspNetCore.DataProtection.Extensions`): authenticated encryption
(AES-256-CBC with HMAC-SHA256) under a key ring in `scm-keys/` beside
`scm.toml`, with the application name fixed to `harness` and the purpose
`Harness.Scm.Token.v1`, so payloads do not depend on where harness is installed.
The same code and format serve Windows, Linux, macOS and containers, with no
keyring daemon.

- **Key folder**: created owner-only (an owner-only, non-inherited ACL inherited
  by the key files on Windows; mode 700 elsewhere, key files 600). On Windows
  the keys are themselves protected with DPAPI (`ProtectKeysWithDpapi`); on
  Linux and macOS the key files hold the master key in plain text, guarded only
  by their permissions.
- **Who makes keys**: only writes, which hold `scm.toml.lock`, may create or
  rotate a key (Data Protection rolls keys every 90 days; expired keys still
  decrypt). Every write also tightens a key folder others could open. Reads
  (`List`, `Find`, `Resolve`, the `scm_` tools, doctor, harness ui) run with
  `DisableAutomaticKeyGeneration` and never create the folder, so harness
  processes started side by side do not each add a key.
- **Migration**: a plain `token` written before encryption is still read (and
  reported as unencrypted); the next write of the file (any `harness scm add`,
  `set` or `remove`, or a change in harness ui) saves every stored token as
  `token_protected`. Tokens are never written in plain text.
- **What it protects against**: a copy of `scm.toml` on its own (a backup, a
  synced dotfiles folder, a support bundle) no longer reveals the tokens; on
  Windows neither does the key folder outside the user's account. It does not
  protect against processes running as the same user (agents, MCP servers,
  malware can decrypt as harness does), nor, on Linux and macOS, against anyone
  who can read the whole configuration folder (root, an unencrypted disk).
- **Losing keys**: without the key folder the tokens cannot be decrypted;
  `scm.toml` and `scm-keys/` must be backed up, moved and mounted (in a
  container, on the same volume) together. A token that cannot be decrypted is
  stored again with `harness scm set <name> --token-stdin`.

Native AOT: Data Protection publishes without trim or AOT warnings; only the
`harness` executable decrypts tokens, so the other executables trim it away.

`harness scm list|add|set|remove` (`src/Harness.Cli/Scm`) drives the store;
`--token-stdin` reads the token from standard input so it stays out of shell
history, and output shows tokens only masked.

## Shared HTTP plumbing

`ScmHttpClient` (Harness.Scm) is what every provider calls through: relative
API paths against the connection's base URL (so instances under a sub-path
work) or the API root a provider names (GitHub's `api.github.com`), the
provider's token header on each request, an Accept media type a call may ask
for instead of JSON (GitHub's diff), a per-request timeout
(`ScmLimits.Timeout`, reported as `unreachable`), caller cancellation passed
through as `OperationCanceledException`, one retry after a rate limit when the
server's `Retry-After` (or GitHub's `x-ratelimit-reset`) is within
`ScmLimits.MaxRetryWait`, and paging that follows full pages (and GitLab's
`X-Next-Page` or the `Link` header's `rel="next"`) up to `ScmLimits.MaxPages`.
A rate limit is HTTP 429, or a 403 with `Retry-After` or
`x-ratelimit-remaining: 0` (GitHub's primary and secondary limits); it fails as
`rate_limited`, not `forbidden`.
JSON is read with each provider's source-generated `JsonSerializerContext`;
an answer that is not the expected JSON (an HTML login page, a proxy) is
`wrong_server`. A failed status becomes an `ScmException` naming the method,
path and status with the server's `message`, the token removed.
`SharedHandler` pools connections for the whole process; tests pass a fake
`HttpMessageHandler` instead.

`UnifiedDiff.Locate` finds a line in a file's hunks: an added line has only a
new number, a removed one only an old number, and a context line both, which
GitLab needs for a comment on an unchanged line. `UnifiedDiff.SplitFiles`
splits a whole `git diff` into files. `ScmDiffBudget.Apply` keeps a merge
request's diff within the caller's byte budget without dropping files: a file
that does not fit keeps what fits, cut at a line end, and is marked truncated;
once the budget is spent the remaining files keep only their paths, marked
truncated and counted as omitted.

## GitLab

`GitlabProvider` (`src/Harness.Scm.Gitlab`) speaks REST API v4 with the token
in the `PRIVATE-TOKEN` header. A project is addressed by its URL-encoded full
path (`api/v4/projects/group%2Fsub%2Frepo`), a merge request by its iid.

| Operation | GitLab call |
| --- | --- |
| Test connection | `GET /version` (a missing API is `wrong_server`), `GET /user`, `GET /personal_access_tokens/self` |
| Renew token | `GET /personal_access_tokens/self`, then `POST /personal_access_tokens/self/rotate` with `expires_at` ([once](#renewing-a-token)) |
| Projects | `GET /projects?membership=true&visibility=&search=`, paged |
| Merge requests | `GET /projects/:id/merge_requests?state=opened\|merged\|closed`, paged |
| Details | `GET .../merge_requests/:iid` and `.../approvals` (left unknown when the token cannot read it) |
| Comments | `GET .../discussions`, flattened oldest first; system notes are marked, diff notes keep their position and thread |
| General comment | `POST .../notes` |
| Diff comment | `POST .../discussions` with a `text` position from the merge request's `diff_refs` (base, start, head SHA), both paths of the file, and the old and/or new line `UnifiedDiff.Locate` finds; a file or line outside the diff is refused before posting |
| Diff | `GET .../diffs` (GitLab 15.7+), else `GET .../changes`; `too_large` files are marked truncated |
| Title, description | `PUT .../merge_requests/:iid` |
| Approve | `POST .../approve` |
| Create | `GET /users?username=` per assignee and reviewer (unknown ones refused), then `POST /projects/:id/merge_requests` with `source_branch`, `target_branch`, `title`, `description`, `assignee_ids`, `reviewer_ids`; users missing from the answer's `assignees` or `reviewers` are warnings. A refused create looks up `GET .../merge_requests?state=opened&source_branch=&target_branch=` and `GET .../repository/branches/:branch` |

## Forgejo

`ForgejoProvider` (`src/Harness.Scm.Forgejo`) speaks REST API v1 (also served
by Gitea) with the token in `Authorization: token <t>`. A project is
`owner/repo`; a merge request is a pull request, addressed by its index.

| Operation | Forgejo call |
| --- | --- |
| Test connection | `GET /version` (a missing API is `wrong_server`, which is what a GitLab URL answers), `GET /user`, then the scopes (see [Token check](#token-check)) |
| Projects | `GET /repos/search?q=&private=true`, paged by `page`/`limit`; without a search also `GET /user/repos`, merged by id |
| Merge requests | `GET /repos/{o}/{r}/pulls?state=open\|closed`, paged |
| Details | `GET .../pulls/{i}` and `.../pulls/{i}/reviews` |
| Comments | `GET .../issues/{i}/comments`, review bodies, and `GET .../pulls/{i}/reviews/{id}/comments` for reviews with inline comments |
| General comment | `POST .../issues/{i}/comments` |
| Diff comment | `POST .../pulls/{i}/reviews` with event `COMMENT`, the head commit and one comment with `path` and `new_position` or `old_position` |
| Diff | `GET .../pulls/{i}.diff`, split per file |
| Title, description | `PATCH .../pulls/{i}` |
| Approve | `POST .../pulls/{i}/reviews` with event `APPROVED` on the head commit |
| Create | `GET /users/{username}` per assignee and reviewer (404 refused), then `POST /repos/{o}/{r}/pulls` with `head`, `base`, `title`, `body`, `assignees` (refused as a whole when an assignee cannot be assigned: created again without them, with a warning), then `POST .../pulls/{i}/requested_reviewers` (a failure is a warning). A refused create looks up the open pulls and `GET .../branches/{branch}` |

Where it differs from GitLab:

- **States**: Forgejo knows only open and closed. `merged` asks for closed
  pull requests and keeps those with `merged: true`; `closed` keeps the others.
- **Visibility**: a repository is private, or public; one of a `limited`
  (signed-in users only) owner has `internal: true`, which harness reports as
  `internal`. The API cannot filter by it, so projects are filtered after
  they are read.
- **Approvals**: Forgejo has no approval rules API, so `Approved` stays unknown
  (null); `ApprovedBy` lists the users whose latest approving or
  change-requesting review approves and is neither dismissed nor stale (made
  stale by later commits). Approving creates such a review.
- **Comments**: a review's body is listed as a general comment (id
  `review-<id>`, prefixed with its state); its inline comments are diff
  comments, with the review as their thread. `position` is a line of the new
  file and `original_position` one of the old file. There are no system notes.
- **Diffs**: read from the `.diff` patch, so binary, renamed, added and deleted
  files are recognised from its headers; the patch is cut at 20 MiB before the
  caller's byte budget applies.
- **Drafts**: a pull request is a draft when the server says so or its title
  starts with `WIP:` or `[WIP]`.

## GitHub

`GithubProvider` (`src/Harness.Scm.Github`) speaks the REST API (version
`2022-11-28`, sent as `X-GitHub-Api-Version`) with the token in
`Authorization: Bearer <t>`. The configured URL is the web address remotes use;
`GithubProvider.ApiRoot` maps it to the API: `https://github.com` to
`https://api.github.com`, a GitHub Enterprise Cloud `<name>.ghe.com` to
`api.<name>.ghe.com`, anything else (Enterprise Server) to `<url>/api/v3`.
A project is `owner/repo`; a merge request is a pull request, addressed by its
number.

| Operation | GitHub call |
| --- | --- |
| Test connection | `GET /meta` (an answer without GitHub's metadata, or a 404, is `wrong_server`), then `GET /user`, whose headers may name the expiry |
| Projects | `GET /user/repos?visibility=all&affiliation=owner,collaborator,organization_member`; with a search `GET /search/repositories?q=<search> in:name`; both paged by `per_page`/`page` and `Link` |
| Merge requests | `GET /repos/{o}/{r}/pulls?state=open\|closed&sort=updated`, paged |
| Details | `GET .../pulls/{n}` and `.../pulls/{n}/reviews` |
| Comments | `GET .../issues/{n}/comments`, review bodies from `.../reviews`, and `GET .../pulls/{n}/comments` (every review comment), all paged |
| General comment | `POST .../issues/{n}/comments` |
| Diff comment | `POST .../pulls/{n}/comments` with `commit_id` (the head SHA), `path`, `line` and `side` (`RIGHT` new, `LEFT` old); a file or line outside the diff is refused before posting |
| Diff | `GET .../pulls/{n}` with `Accept: application/vnd.github.diff`, split per file |
| Title, description | `PATCH .../pulls/{n}` |
| Approve | `POST .../pulls/{n}/reviews` with event `APPROVE` on the head commit |
| Create | `GET /users/{username}` per assignee and reviewer (404 refused), then `POST /repos/{o}/{r}/pulls` with `head`, `base`, `title`, `body`, then `POST .../issues/{n}/assignees` (users GitHub silently leaves out are warnings) and `POST .../pulls/{n}/requested_reviewers` (a failure is a warning). A refused create looks up `GET .../pulls?state=open&head=owner:branch&base=` and `GET .../branches/{branch}` |

Where it differs:

- **States**: like Forgejo, only open and closed; a closed pull request with
  `merged_at` is `merged`.
- **Visibility**: the repository's `visibility` (`public`, `private`,
  `internal` on Enterprise), else its `private` flag. Projects are filtered by
  it after they are read. A search goes through GitHub's repository search, so
  it can also find public repositories the user is not a member of.
- **Version**: github.com has none to report (the test says `github.com`);
  Enterprise Server reports its `installed_version`.
- **Approvals**: no approval rules API, so `Approved` stays unknown (null);
  `ApprovedBy` lists the users whose latest approving, change-requesting or
  dismissed review is an approval.
- **Comments**: a review's body is a general comment (id `review-<id>`,
  prefixed with its state). A review comment sits at `line` on its `side`;
  once outdated, `line` is gone and its `original_line` is kept. Replies share
  the first comment's id (`in_reply_to_id`) as their thread. There are no
  system notes.
- **Diffs**: GitHub refuses the diff of very large pull requests (HTTP 406,
  reported as `server`); otherwise the patch is cut at 20 MiB before the
  caller's byte budget applies.
- **Rate limits**: answered with 403 or 429 (see Shared HTTP plumbing); an
  exhausted hourly limit names a reset too far away to wait for, so it fails
  at once as `rate_limited`.

## A project's SCM

`ScmProjectResolver` (Infrastructure) tells which configured SCM and project a
repository belongs to, without running git (a git process costs about 150 ms on
Windows). `GitConfigFile` reads the repository's `config` from its common git
directory, so linked worktrees resolve like their main working tree and each
workspace member against its own repository. Remote URLs (and push URLs) are
rewritten by `url.<base>.insteadOf` rules from that file and the user's global
git config (`GIT_CONFIG_GLOBAL`, else `$XDG_CONFIG_HOME/git/config` and
`~/.gitconfig`). The remotes are cached per repository until one of those
files changes; the SCMs are read from `scm.toml` on each call, so a changed
connection is seen at once.

`ScmProjectMatcher` (Harness.Scm) then decides:

1. the project's `[scm]` configuration first: `name` restricts matching to that
   SCM, `remote` to that remote, and `name` with `project` fixes the project
   without matching; a name or remote that does not exist is `invalid`;
2. without `[scm] name`, the SCM chosen for the repository on this machine
   (`ScmProjectOverride.Choice`) restricts matching the same way, with `[scm]
   project` and `remote` still applied; a choice naming a removed SCM, or one
   that serves none of the remotes, is `invalid` with the fix ('harness scm use
   <name>' or '--auto') rather than silently dropped;
3. otherwise the remotes, `origin` first and then the others in config order,
   each URL and then its push URLs through `ScmMatcher`; the first match wins;
4. a remote that matches several SCMs equally is `ambiguous` and stops the
   search rather than falling through to a later remote;
5. otherwise `no_scm` (nothing configured), `no_remote` or `no_match`, with a
   reason naming the remotes seen and the SCMs configured.

Every resolution carries its `Source` (`auto`, `machine` or `config`) and its
`Candidates`: the SCMs that serve the first matching remote equally (one server
configured under several names and tokens), whichever was chosen.

The machine's choice lives in `scm.toml` beside the connections, one
`[project."<common git dir>"]` table with `scm = "<name>"` per repository
(`IScmConfiguration.ChoiceFor` and `SetChoiceAsync`), so worktrees share it and
it is never committed with the project. It is written under the same lock as
the connections: renaming an SCM renames the choices that name it, removing it
removes them. `ScmProjectResolver` looks the choice up by the repository's
common directory, so status, doctor, the `scm_` tools and harness ui all apply
it. `harness scm use <name>|--auto` and `harness scm which` (Cli,
`ScmCommandRunner.Project`) set and show it; `ScmProjectChoice`, shared with
harness ui, refuses an SCM that does not serve the repository instead of
storing it.

Remote URLs are shown without the password or token an http(s) remote may
embed (`ScmRemoteUrls.Safe`). `HarnessStateSession` implements
`IScmProjectContext`, so MCP tools resolve the session's project;
`project_overview` and `harness status` (`scm` in `--json`, an `SCM` line in
text) show the resolution once an SCM is configured.

## harness ui

Machine › SCM connections lists, adds, edits, removes and tests the machine's
SCMs through `/api/scm` (see [web](web.md)); the last test of each saved SCM
is kept while harness ui runs. Each row lists the SCM's aliases, and the add/edit
dialog edits them as a list of rows (add, change, delete); the dialog sends
them as `aliases` (an array) to `POST /api/scm` and `/api/scm/{name}/edit`,
where the store validates them like the CLI, and a refusal is shown in the
dialog. `ScmProviders` (Cli) holds the provider registry
and the connection test the UI, `harness scm test` and doctor share, with a
15 s request timeout so a dead server does not hold a page. An entry's `expiry`
(state, date, days left, `warn` from 14 days before, and the text) comes from
the file; a test's `access`, `note` and `expiry` from the server. After a save
the page tests the connection, which stores its token's expiry.

`renew_until` is the default date of Renew, null where Renew is not offered (only
a stored GitLab token with an expiry date has it). `POST /api/scm/{name}/renew`
(`expires_at`) answers `state` (`renewed`, `refused` or `token_lost`), `message`
and `page`, never a token. The dialog asks for the date, then has the user confirm
that the old token stops working everywhere. A refusal stays in the dialog for
another date; any other end closes it, so that it cannot be sent again.

For GitLab and Forgejo the dialog asks what agents may do and offers Create
token. It reads the links of both levels from `GET /api/scm/new-token?type=&url=`
when the type or URL changes, before the click, because a browser opens a new tab
only straight from one, and offers them only while the form still has that type
and URL. `Links.Open` opens them through the same launcher as other links. A
pasted token is tested at once (one being typed is not), and when its scopes do
not cover the chosen level, Create token is offered again below the result.

A project's Agents › Tools & providers page has an SCM card under Used here,
loaded on its own from `GET /api/projects/{id}/scm?days=N`: the resolution
(`Describe()`), how it was chosen, the machine's choice, `[scm] name` when the
project's configuration fixes it, the candidates with their token source
(masked), the last test, and the `scm_` tool calls of the project's database over
the selected days (per tool from `TelemetryStore.Metrics`, per day from
`TelemetryStore.ToolDays`). `POST /api/projects/{id}/scm/choice` (`name`, empty
for automatic) sets the choice through `ScmProjectChoice` and answers the new
card; `POST /api/projects/{id}/scm/test` runs the connection test and doctor's
`scm project` check (`ScmDoctor.ProjectCheckAsync`) for the project's SCM. Both
are harness ui writes, with their origin and header checks.

## Doctor and harness scm test

`ScmDoctor` (Cli) turns SCM state into doctor's `HealthCheck`s: `scm` (scm.toml
readable, else a failure; owner-only, else a warning with the fix; nothing
configured is `info`), `scm keys` when a token is stored in the file (a token
still unencrypted warns; a missing key folder fails; a key folder others can
open warns; each with its fix), `scm:<name>` per SCM (its token present and
decryptable, its connection
test passing, else the failure kind and hint; with what the token allows and
its expiry date, stored or just read, warning from 14 days before it) and `scm project` (the
resolution, and for a match one `GetProjectAsync` with that SCM's token;
unmatched remotes warn with the reason, no remote is `info`). SCMs are tested
in parallel through `ScmProviders` with its 15 s timeout; `doctor --all` tests
them once and adds each project's `scm project` check. `harness scm test` runs
the same tests for one SCM or all of them and exits 1 when one fails. Tests
inject a fake server through `ScmHttpOptions`.

## MCP tools

The `scm_` tools (see [mcp](mcp.md)) reach SCMs through `IScmSession` (Harness.Scm):
the project's resolution, the machine's `IScmConfiguration` for tokens and the
`ScmProviderRegistry`. `HarnessStateSession` implements it; `harness mcp` gives it
the GitLab, Forgejo and GitHub providers, so Mcp needs neither Infrastructure nor the
providers. The generated agent instructions (`AgentGuidance`) tell agents that a
pull request is a merge request, to use these tools for either rather than `gh`, how to
review one with them, and to change, approve or open one
(`scm_create_merge_request`) only when the user asks.
