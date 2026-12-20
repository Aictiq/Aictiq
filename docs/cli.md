# The `aictiq` CLI

`@aictiq/cli` is the command-line client for a Aictiq instance. It talks to the same
`/api/v1` surface the web app uses, prints tables for people and `--json` for scripts, and
carries a stdio MCP server so a coding agent can reach the instance without a bearer token
in its configuration file.

```bash
npm install -g @aictiq/cli     # or: pnpm add -g @aictiq/cli
aictiq auth login --url https://aictiq.example.com
```

## Authenticating

The CLI authenticates with a **personal access token**, not a password. Create one in the
web app under *Settings → Access tokens*; a token used only for reading needs `read`, one
that creates and updates work needs `write`, and `aictiq mcp` needs `mcp` **and** a token
bound to a single organization.

```bash
aictiq auth login --url https://aictiq.example.com          # prompts for the token
echo "$AICTIQ_TOKEN" | aictiq auth login --url https://…    # or pipe it (CI)
aictiq auth login --url https://… --org acme                # pick a default organization
aictiq auth status
aictiq auth logout
```

The token is stored in `~/.config/aictiq/config.json` (`$XDG_CONFIG_HOME` is honoured),
written `0600` inside a `0700` directory. There is deliberately **no OS keychain
integration**: keytar and its successors ship prebuilt native binaries, and a tool whose
whole job is to hold one bearer token should not widen its install surface that far. If
your policy forbids a token on disk, set `AICTIQ_TOKEN` per invocation and never run
`auth login`.

Configuration precedence is **flags → environment → config file**:

| Setting | Flag | Environment | Config key |
| --- | --- | --- | --- |
| Instance URL | `--url` | `AICTIQ_URL` | `url` |
| Token | `--token` | `AICTIQ_TOKEN` | `token` |
| Organization slug | `--org` | `AICTIQ_ORG` | `org` |

`--org` can be left unset when the token is bound to one organization, or when the account
belongs to exactly one; with several visible organizations the CLI asks rather than guesses.

## Commands

```bash
aictiq project list [--archived]

aictiq item list -p ACME --filter "state:active assignee:@me" [--json]
aictiq item view ACME-123 [--comments] [--links]
aictiq item create -p ACME --type story --title "…" [--parent ACME-100] [--body-file f.md]
aictiq item update ACME-123 --priority high --labels backend,+urgent
aictiq item move ACME-123 --column "In testing" [--force]   # by board column
aictiq item move ACME-123 --state "In Review"
aictiq item move ACME-123 --sprint next [--after ACME-120]   # current, next, backlog or <sprintId>
aictiq item claim ACME-123 / aictiq item release ACME-123 / aictiq item heartbeat ACME-123
aictiq item comment ACME-123 -m "starting"
aictiq item comment ACME-123 --body-file proof.md --attachment <id> [<id>...]  # attach pending uploads
aictiq item subtask ACME-123 --title "Write docs" --estimate 3
aictiq item link ACME-123 https://example.com/spec   # or --pr https://github.com/o/r/pull/7
aictiq item branch ACME-123            # prints acme-123-short-slug

aictiq board view ACME-123             # the item's team board: columns, their states, WIP, card counts

aictiq attachment get <id> [-o path] # bytes to stdout, or a private local file
aictiq attachment upload --item ACME-123 shot.png [more.png]  # pending uploads: prints id + Markdown

aictiq sprint list -t <teamKey> -p ACME     # or -t <teamId>
aictiq sprint view <sprintId> [--taskboard]
aictiq sprint create -t <teamKey> -p ACME -n "Sprint 8" --starts 2027-01-04 --ends 2027-01-18  # --ends is exclusive
aictiq sprint start <sprintId>
aictiq sprint complete <sprintId> [--to next|backlog|<sprintId>]
aictiq sprint reopen <sprintId> [--pull-back]  # a sprint completed by mistake; --pull-back brings carried-over work back
aictiq sprint report <sprintId>

aictiq retro list -t <teamKey> -p ACME      # or -t <teamId>: a team's retros, newest sprint first
aictiq retro view <retroId>                 # or --sprint <sprintId>: columns, cards, groups, ranking
aictiq retro actions <retroId> [--open]     # the actions' items, and what the previous retro left open

aictiq wiki tree -p ACME
aictiq wiki get ACME specs/login
aictiq wiki put ACME specs/login --file page.md

aictiq run start ACME-123 [--playbook <name|id>] [--agent <name|id>]
aictiq run list [-p ACME] [--status running] [--agent <id>] [--item ACME-123] [--json]
aictiq run view <runId>
aictiq run logs <runId> [--follow]
aictiq run cancel <runId>

aictiq mcp                            # stdio MCP server, see below
aictiq skills install [--force]       # the Aictiq skill for coding harnesses, see cli/README.md
```

`--labels` takes either a plain list, which **replaces** the item's labels, or `+name` /
`-name` adjustments, which add and remove. Mixing the two is refused rather than guessed at.

`item claim` is a compare-and-swap: it sends the version it read, so two agents racing for
the same item produce one claim and one `409` (exit code 3). Hold a claim by calling
`item heartbeat` periodically - a claim whose heartbeat goes stale is reclaimable.

`retro view` and `retro actions` show what the retro shows you in the web app: while cards are
hidden in the Write phase only your own, a count of the rest, and in an anonymous retro no
author. `retro view --json` leaves out `mine`, `canEdit` and card versions, which mark your own
cards. Retros are run in the web app; the CLI only reads them.

### Output and exit codes

Every command prints a plain-text table by default and RFC-shaped JSON with `--json`.
Tables use two spaces between columns and never truncate the last one, so `grep` and `cut`
keep working. Errors print the problem's `title` and each field error to stderr.

| Code | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Unexpected failure (network, 5xx) |
| 2 | The request was rejected, or the command line was wrong |
| 3 | Conflict (409) - someone else saved first, or the item is already claimed |
| 4 | Not found (404), including anything outside your access |
| 5 | Not authenticated, or the token lacks the scope |

Code 3 is the one worth acting on: re-read the item and retry with the fresh version.

## `aictiq mcp` - the stdio MCP bridge

Aictiq's MCP server is Streamable HTTP at `/mcp`. `aictiq mcp` is a stdio server that
forwards every list and call to it, for clients that only speak stdio or whose
configuration file you would rather not put a token in.

```json
{
  "mcpServers": {
    "aictiq": { "command": "aictiq", "args": ["mcp"] }
  }
}
```

The bridge holds no catalogue of its own - tools, prompts and resources are whatever the
instance advertises - so a tool added to the API is reachable through an unchanged CLI.
Point a client straight at `/mcp` with an `Authorization` header instead if you prefer;
see [agents.md](agents.md).

The `/mcp` endpoint requires the `mcp` scope **and** a token bound to one organization. A
token missing either is refused with a `403`, and the CLI says which to fix.

## `aictiq run` - dispatching and watching factory runs

A run hands a work item to an agent under one of the project's playbooks (phase 10). The
`run` group is the terminal's view of the same thing the item page offers, with the same
rules: the caller must be a project Member, a **factory operator** (Owners and Admins
always are; a Member has the flag or not), and the project must not be archived.
For the end-to-end setup, playbook, and outcome workflow, see the
[factory guide](factory.md).

```bash
aictiq run start ACME-123                          # the project's default playbook
aictiq run start ACME-123 --playbook review --agent worker
aictiq run list -p ACME --status running
aictiq run view <runId>
aictiq run logs <runId> --follow
aictiq run cancel <runId>
```

`start` takes a playbook by name (matched case-insensitively among the project's playbooks,
the project being the item key's prefix) or by id, and an agent by display name or id. A
name that matches several is refused with the candidate ids rather than guessed at. It
prints the run's id, status, agent and playbook; `--json` prints the whole run. An item that
is already claimed, or already has a live run, answers `409` - exit code 3 - and a caller
who may not operate the factory gets `403 factory-not-permitted` (exit code 5).

`list` is newest first and filters by project, status (`queued`, `assigned`, `running`,
`succeeded`, `failed`, `cancelled`, `timedOut`), agent id and item key; `view` shows one run
with its timings, outcome, pull request, exit code, cost and token counts. Whoever can see
the item can see its runs.

`logs` prints the run's output from the beginning, `stderr` lines prefixed `[stderr]` and
harness events `[event]`. With `--follow` it polls `GET /runs/{id}/log?after=<last seq>`
every 2 s (the hub is not used from the CLI) and stops once the run is in a terminal state
and one final page has been drained. `(log truncated)` marks a log the server capped. The log
- like the prompt snapshot and the failure reason - needs the factory-operator flag; a
member without it gets `403`.

`cancel` asks the run to stop: the runner ends the harness and the run records `cancelled`
whatever the harness reports. Cancelling a run that has already finished is a `409`, exit
code 3.

## `aictiq runner` - executing factory runs

A runner is a machine that executes agent runs dispatched from the Factory (phase 10). It
authenticates with a `jrn_` runner secret from **Factory → Runners**, stored in its own
`~/.config/aictiq/runner.json` (0600) - never in `config.json`, because a runner's
credential is not a person's.
See the [factory guide](factory.md#3-register-and-start-the-runner) for the complete VPS,
`runner.json`, repository mapping, and systemd setup.

```bash
aictiq runner register --url https://aictiq.example.com --token jrn_… [--name factory-vps]
                                      # another organization's secret adds a profile
aictiq runner root ~/src [--org <slug>]  # use the web UI path hint for clones under ~/src
aictiq runner root ~/src --remove [--org <slug>]
aictiq runner map ACME ~/src/aictiq [--org <slug>]  # project key → local clone; wins over the path hint
aictiq runner map ACME/frontend ~/src/frontend [--org <slug>]  # an additional repository (alias) of a multi-repository project
aictiq runner map ACME --remove [--org <slug>]
aictiq runner remove <org>            # stop running for one organization on this machine
aictiq runner status                  # every registration, detected harnesses, mapped repositories and roots
aictiq runner start [--parallel 2] [--tag gpu-enabled] [--idle-exit <minutes>] [--keep-workspaces] [--workspace-root <dir>] [--no-auto-update]
aictiq runner enroll --url <url> --token <jfe_token> [--name <name>] [--tag <tag>] # fleet mode: an ephemeral runner registers itself
aictiq runner usage [--claude-oauth on|off] # stored 5-hour and weekly usage; opt in to the live Claude poll
aictiq runner update                  # install the latest @aictiq/cli now and report old → new
aictiq runner install-service [--parallel 2] [--platform linux|macos|windows] # systemd unit, launchd agent or Task Scheduler installer
```

`start` detects `claude`, `codex`, `opencode`, Cursor's `agent` (or `cursor-agent`) and
`copilot` on `PATH` and reports them, so the instance only hands over runs the machine can execute.
Before each probe it appends the per-user directories harness installers use and a service
never gets from a shell profile (`~/.local/bin`, `~/.npm-global/bin`, `~/.bun/bin`,
`~/.opencode/bin`, `$NVM_BIN`, pnpm's home, the directory of the Node.js running it, and
Homebrew's on macOS), so a harness installed there after the service was set up is found at
the next heartbeat. `status` lists every known harness it did not find with the reason (not
on `PATH`, or `--version` failed) and the `PATH` it searched. The runner reports the same to
the instance, but the Factory runner page does not show missing harnesses. Each run gets
`~/.local/share/aictiq/runner/<run-id>/`: `repo/` is a git worktree of the mapped clone (or
a shallow clone of the project's GitHub repository) on the run's branch, and the prompt and
MCP configuration sit beside it, outside anything the agent could commit. A run of a project with
[multiple repositories](guide/multiple-repositories.md) checks each repository out at
`repo/<alias>/` instead, from the clone mapped as `KEY/alias` (the primary stays `KEY`) or
found under a root. The harness runs
there as the user who started the runner, with `AICTIQ_URL`, `AICTIQ_TOKEN` (the run's own
agent token, revoked when the run ends) and `AICTIQ_ITEM` in its environment. The runner's own
`AICTIQ_*` variables are removed first. There is no sandbox: **one OS user is one trust
domain**.

Every run type (implement, chat, follow-up stage and refinement) starts with a shared,
code-owned security policy. Playbooks, project settings, items, comments, attachments,
linked pages and pull request content cannot override it. It prohibits changing git
remotes or credentials, pushing outside the checkout's repository, reading or exposing
secrets, and sending data to hosts other than the Aictiq API, the configured git host
and the model provider. The agent is instructed to refuse and flag an unsafe request
in its result or an item comment while continuing the legitimate work.

So that a run can add a dependency its work needs, the policy also allows downloads from
a fixed list of package registries and build-tool hosts, and from registries the
repository already configures in files committed on its default branch (`.npmrc`,
`nuget.config`, `pip.conf` and similar):

| For | Hosts |
| --- | --- |
| JavaScript | `registry.npmjs.org`, `registry.yarnpkg.com`, `nodejs.org` |
| .NET | `api.nuget.org`, `www.nuget.org`, `builds.dotnet.microsoft.com`, `dotnetcli.azureedge.net`, `aka.ms` |
| Python | `pypi.org`, `files.pythonhosted.org` |
| Rust | `crates.io`, `index.crates.io`, `static.crates.io`, `static.rust-lang.org` |
| Go | `proxy.golang.org`, `sum.golang.org` |
| Java and Kotlin | `repo.maven.apache.org`, `repo1.maven.org`, `plugins.gradle.org`, `services.gradle.org` |
| Ruby and PHP | `rubygems.org`, `repo.packagist.org`, `packagist.org` |
| Test browsers | `cdn.playwright.dev`, `playwright.download.prss.microsoft.com` |
| Container images | `registry-1.docker.io`, `auth.docker.io`, `production.cloudflare.docker.com`, `mcr.microsoft.com`, `ghcr.io` |
| Release binaries fetched by install scripts | `github.com`, `codeload.github.com`, `objects.githubusercontent.com`, `raw.githubusercontent.com` |

These hosts are download only, the GitHub hosts included. The policy forbids publishing
or pushing to a registry, logging in to one, sending data to any of these hosts, and
adding or changing registry sources, mirrors or their credentials. The agent is told to
use the repository's own package manager, commit the lockfile changes, and prefer
lockfile-based installs when it adds no dependency. The list is fixed in the server's
code (`SecurityPreamble.DependencyDownloadHosts`); a project, playbook or item cannot
extend it.

To run and test the work, the agent may also connect to loopback addresses (`localhost`,
`127.0.0.1`, `::1`): the local databases, caches and running app the repository's
configuration points at. While the app or its tests run, they may reach the services that
configuration, as committed on the default branch, already uses, such as its storage or
monitoring; the agent may not change those destinations or call them itself. It may read a
configuration file for a port or a database name but must not print, copy or commit the
credentials in it. Put the services a run needs, and the browsers for its e2e tests, on the
runner machine: no other address on the network is allowed.

The policy is an instruction to the agent, not a network block: nothing on the runner
stops a connection to another host. Installing a package also runs its install scripts
as the runner's OS user, so the list limits where packages come from, not what they do.

The claim response supplies this policy separately as `systemPrompt` and also at the
start of `prompt` for older runners. Claude receives the fixed policy through
`--append-system-prompt`, with playbook and item text on stdin. Codex receives it first
on stdin, above the playbook. The runner reapplies it for resumed sessions and comment
follow-ups. These are prompt rules; they reduce injection risk but do not enforce an
OS sandbox or network restrictions. Upgrade both the server and the CLI runner (0.13.1
or later) for system-prompt delivery and policy reapplication on resumed runs. Older
runners receive the prefix on fresh runs, but can replace it with continuation text.

Cursor reads MCP servers only from a `.cursor/mcp.json` file, so for a `cursor` run the runner
adds the Aictiq server to the checkout's `.cursor/mcp.json` while the harness runs and puts the
file back afterwards. The file names the `AICTIQ_*` variables (`${env:AICTIQ_TOKEN}`), never
their values, and git is told to ignore it for the run (`.git/info/exclude`, or
`--skip-worktree` when the repository tracks its own `.cursor/mcp.json`), so no commit picks
it up. Cursor runs with `-p --force --trust --approve-mcps`; usage is billed to the Cursor
account or `CURSOR_API_KEY` the runner's user signed in with.

GitHub Copilot CLI runs as `copilot --output-format json --allow-all --no-ask-user
--additional-mcp-config @<run dir>/mcp.json --usage-output-file <run dir>/copilot-usage.json`
with the prompt piped on stdin, so the prompt text is never in argv. `--allow-all` allows all
tools, paths and URLs, like the other harnesses' bypass modes, and covers the attachments
directory; `--add-dir` is not used because it would also load `.github/skills` and agents from
the uploaded attachments as trusted configuration. The Aictiq server comes from the same 0600
`mcp.json` the runner writes outside the checkout for Claude Code. Copilot passes its own
environment to local MCP servers, so the token stays in the process environment and nothing is
written into the checkout (`--secret-env-vars` is not used, because it would strip
`AICTIQ_TOKEN` from the MCP server too). The runner picks the session id up front
(`--session-id=<uuid>`, or `--resume=<session>` when continuing), so a run that stops halfway
can still be resumed; sessions live in `~/.copilot/session-state`. Token usage is read from the
usage file after the harness exits. Copilot CLI needs an active GitHub Copilot plan, and every
prompt uses premium requests from the quota of the account the runner's user signed in with
(`copilot login`, or `COPILOT_GITHUB_TOKEN` / `GH_TOKEN`).

One machine can run for several organizations. Each has a profile in `runner.json` with its
own secret, `workspaces` and `repoRoots`, and `--org` picks the profile for `map` and `root`
once there is more than one. `start` polls every profile. Runs of different organizations never
execute at the same time, and `--parallel` applies within one organization. `start` reads
`runner.json` every few seconds, so a profile added with `register` connects, and one dropped
with `remove` stops, without a restart. See
[one machine, several organizations](factory.md#one-machine-several-organizations).

Committed item attachments (including comment attachments) are downloaded with the run's
short-lived agent token into `<run-dir>/attachments/`, outside `repo/`. `prompt.md` names
each local file, source, type, size and original download URL; image attachments are called
out for inspection. Defaults are 25 files and 25 MiB per run, configurable in `runner.json`
as `attachments.maxCount` and `attachments.maxBytes`; skipped or failed downloads are events,
never failed runs. Files are `0600`, directories are `0700`, and are removed with the workspace.

The runner streams the log (tokens redacted), heartbeats the run and the item, stops the
harness on a cancel or at the run's time limit (SIGTERM to its process group, SIGKILL ten
seconds later), and reports the outcome with the last pull request URL the harness printed
(or `gh pr view` of the branch). The first SIGINT/SIGTERM stops claiming and waits for runs
in flight; a second cancels them. A disabled, deleted or rotated runner stops that
organization's profile; the process exits with code 5 once no profile works.

`start` keeps itself up to date. When it starts, and every 6 hours after that, it compares
its version with the `latest` dist-tag of `@aictiq/cli` on the npm registry (or
`npm_config_registry`) and logs the result. If a newer version is out, it stops claiming
runs, waits for the runs in flight to finish, installs that version globally with the
package manager it came from (`npm install --global` or `pnpm add --global`), and restarts:
a service exits with code 75, which every `install-service` definition restarts on, and a
runner in a terminal starts itself again with the same arguments. Nothing happens when the
running version is already the latest or newer (a local build). If the registry is
unreachable, the install fails (for example, no permission to write the global prefix; the
runner never prompts or uses sudo; a global npm prefix it cannot write, as after
`sudo npm install -g`, is refused before it stops claiming), or the CLI is not a global
npm/pnpm install, the runner logs a warning, goes back to work on its current version, and
tries again at the next check. A failed upgrade also shows on the runner's card in Factory →
Runners until a later check succeeds.
Turn installing off with `--no-auto-update` or `"autoUpdate": false` in `runner.json`; the
check and its log line still happen. `aictiq runner update` runs the same check and install
on demand. A running `start` picks up the new version at its next check.

`start` keeps Codex current too, since a new Codex release can break an older one. Before a
Codex run, at most every 6 hours (5 minutes after a registry failure), it compares
`codex --version` with the `latest` dist-tag of `@openai/codex`. If a newer version is out
and `codex` is a global npm install, it runs `npm install --global @openai/codex@<latest>`
first and logs `Updated Codex <old> → <new>`; the next heartbeat reports the new version.
The check is skipped while another Codex run of this runner is in flight, because the
install replaces the binary under it, and Codex runs that arrive during an install wait for
it. Codex installed any other way (Homebrew, the standalone installer, pnpm), a global npm
prefix this user cannot write, an unreachable registry, or a failed install is only logged:
the run goes ahead on the installed version. With auto-update off, a newer Codex is only
logged. Each Codex run also passes `-c check_for_update_on_startup=false`, so Codex's own
update notice can never hold a run up. Other harnesses are not updated.

## Development

```bash
cd cli
pnpm install
pnpm lint && pnpm typecheck && pnpm test && pnpm build
```

`src/api/schema.d.ts` is generated from the API's OpenAPI document by `openapi-typescript`,
and both it and the source document (`cli/openapi/v1.json`) are committed - CI has no API
to point at, and a contract change should be a readable diff. Regenerate after changing
any endpoint:

```bash
dotnet run --project backend/src/AppHost          # in another terminal
cd cli && AICTIQ_URL=http://localhost:5177 pnpm gen:api
pnpm gen:api --offline                            # types only, from the saved document
```

The document describes paths, parameters and **request** bodies; the API's minimal-API
endpoints return untyped `IResult`, so response shapes are declared by hand in
`src/api/views.ts` mirroring the `*View` records in `backend/src/Modules/**/Endpoints`.
When the document gains response schemas, `views.ts` should be replaced with
`components["schemas"][…]`.
