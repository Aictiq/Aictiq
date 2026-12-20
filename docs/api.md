# Aictiq REST API

The versioned public API lives under `/api/v1`. Its machine-readable contract is
`/openapi/v1.json`; the interactive [Scalar](https://scalar.com/) reference is `/docs`.
The reference is the source of truth for endpoint-specific fields and examples. This guide
explains the conventions that apply across the API.

## Authentication

Browser clients use the `aictiq.at` httpOnly session cookie. A state-changing cookie request
must also send `X-Aictiq-Request: 1`; the API rejects requests without it to protect against
cross-site request forgery. Do not try to read, copy, or place the cookie in JavaScript.

Automation should create a personal access token in **Settings → Access tokens**, then send it
on every request:

```sh
curl https://aictiq.example.com/api/v1/orgs/acme/projects \
  -H "Authorization: Bearer $AICTIQ_TOKEN"
```

PAT scopes (`read`, `write`, `admin`, and `mcp`) and an optional organization binding are
enforced in addition to membership and project roles. Use the narrowest scope practical. A
token for one organization cannot be used to discover another organization.

## Filtering, search, and pagination

List endpoints document their available query parameters. Work-item `filter` is space-separated
and all terms must match. Supported terms include `state:active,resolved`, `type:task`,
`priority:>=high`, `assignee:@me`, `assignee:none`, `label:bug,frontend` (any),
`label:bug+frontend` (all), `-label:wontfix`, `sprint:current`, `blocked:true`,
`estimate:>4`, `remaining:none`, and `claimed:any|none|@me|@agent|<userId>`. Use `q` for
free-text search and `sort` only from the values documented by that endpoint.

Project search (`/orgs/{slug}/projects/{key}/search`) with `types=items` also supports
ticket autocomplete: an empty `q` returns recent items, and key or number prefixes
(`ACME-12`, `12`, or `#12`) return matching tickets with exact identifiers first.
Title fragments are supported too. Results stay inside that project and respect `limit`.
Organization search and searches that include comments or pages require a nonempty `q`.

Paged endpoints use one-based `page` and `pageSize` query parameters and return a
`PagedResult` with the current page, page size, total count, and items. Page size is clamped to
the endpoint's documented maximum (normally 100). Do not infer more pages from item count: use
the returned total and request the next page only while it remains in range.

## Concurrency

Mutable resources return a numeric `version`. Echo the most recently read version in every
`PATCH`, `PUT`, transition, and claim request. A `409 Conflict` means another writer won first:
read the resource again, reconcile intentionally, then retry. Never retry a stale write blindly.

`PATCH /api/v1/orgs/{slug}/items/{key}` is a partial update: a property left out of the body
keeps its value, so `{ "points": 4, "version": 7 }` changes the points and nothing else. An
explicit `null` clears `assigneeId`, `teamId`, `parentId`, `points`, `estimateHours`,
`remainingHours`, `completedHours` or `dueDate`; on `type`, `title`, `descriptionMarkdown`,
`stateId` and `priority` a `null` also means unchanged. `labelIds` replaces the labels when
given, and `[]` removes them all. A new `teamId` takes the item out of its sprint; to change
the sprint use `POST .../items/{key}/move`.
A new `type` is validated against the fields the item keeps, so turning a Bug with hours into
a Story needs `"remainingHours": null` (and the other hour fields) in the same body. `version`
is required; a body without it is a 400.

## Rate limits

The default budget is 300 requests per minute per IP address, or per PAT when a bearer token is
present. Authentication routes are limited to 10 requests per minute per IP. Installations may
configure different limits. A rejected request returns `429`; wait for the next one-minute window
before retrying and use bounded exponential backoff for transient failures.

## Errors

All errors use `application/problem+json` (RFC 9457). The response contains `type`, `title`,
`status`, `detail` when safe to disclose, and `traceId`; validation errors also contain an
`errors` object keyed by field name. Preserve the trace ID when asking for support.

| Status | Meaning | Client action |
| --- | --- | --- |
| 400 / 422 | Invalid request or validation failed | Correct the supplied fields. |
| 401 | Missing, expired, or invalid credentials | Re-authenticate or replace the token. |
| 403 | Missing scope, role, or organization access | Request the necessary access; do not retry. |
| 404 | Resource absent or intentionally hidden | Treat it as unavailable. |
| 409 | Stale `version` or domain conflict | Re-read and reconcile before retrying. |
| 429 | Rate budget exhausted | Back off until the next window. |
| 500 | Unexpected server error | Retry only if the operation is safe; include `traceId` in a report. |

## Versioning and deprecation

`v1` is additive: we may add endpoints, optional request fields, response fields, enum values,
and new documented capabilities without a URL-version change. We do not rename or remove fields,
change a field's meaning or type, make an optional input required, or alter existing success/error
semantics within v1.

Before a future breaking change, Aictiq will publish a new major API version and leave the old one
available for a documented migration window. Deprecated endpoints and fields are marked in the
OpenAPI document and responses carry `Deprecation: true` plus a `Sunset` date and `Link` header
to migration guidance where applicable. Clients should tolerate unknown response fields and enum
values, and should surface deprecation notices during development rather than waiting for sunset.

## Notification destinations

`GET /api/v1/me/notifications` includes `organizationId` on each entry. Resolve this ID
using the caller’s organizations from `GET /api/v1/orgs`, and combine its slug with the
entry’s `itemKey` to link to `/o/{slug}/p/{projectKey}/items/{itemKey}`. Derive the project
key from the item key’s prefix before the final hyphen. Use `/inbox` for entries without
item context or when the organization is no longer accessible.

Sprint notices (`sprintStarted`, `sprintEnding`, `sprintCompleted`) carry `sprintId`,
`teamId` and `projectKey`: link to `/o/{slug}/p/{projectKey}/teams/{teamId}/sprints/{sprintId}`.
`projectKey` is null when the caller can no longer see the project.

Run-completion updates also include an optional `runId`. When the notification’s
organization grants `canOperateFactory`, link to `/o/{slug}/factory/runs/{runId}`;
otherwise open the related item. Older notifications have no run ID.

Each entry also says who did what on which item:

- `actor` (`id`, `displayName`, `avatarKey`, `isAgent`) is who acted: a person, or the agent
  of a finished run. It is null on notifications written before actors were recorded, and
  for an agent when the caller may not operate the factory in that organization. Without an
  actor, show `message`, the plain sentence every entry carries.
- `itemTitle`, `itemType` (`epic`, `feature`, `story`, `task`, `bug`) and `itemState` (the
  workflow state's name) describe the item as it is now. They are null when the caller can
  no longer see the item's project. For an entry without an item, `itemTitle` is the sprint
  name or wiki page title.
- `fromState` and `toState` are a transition's states as they were named when it happened.
  `emoji` is the reaction on a `reacted` entry.

Email and chat messages are unchanged.

## Notification preferences and chat channels

`GET`/`PUT /api/v1/me/notification-preferences` exchange one entry per kind:

```json
{ "kind": "runFailed", "inApp": true, "email": "off",
  "telegram": "immediate", "slack": "digest", "discord": null }
```

Kinds: `assigned`, `mentioned`, `commented`, `transitioned`, `claimed`, `sprintStarted`,
`sprintEnding`, `sprintCompleted`, `wikiMentioned`, `inviteAccepted`, `replied`, `reacted`,
`runSucceeded`, `runFailed`, `runNeedsInput`, `runRefined`. Modes are `off`, `immediate` and `digest`.
A `null` chat mode follows the organization default and then `email`. `PUT` writes every
field of each entry it sends, so a client that omits the chat fields clears them back to
`null`. With `inApp: false`, the kind is not sent on any channel.

Personal channels, at most one per platform:

| Method | Path | |
|---|---|---|
| `GET` | `/api/v1/me/notification-channels` | `{ telegramAvailable, telegramBotUsername, channels }` |
| `POST` | `/api/v1/me/notification-channels` | `{ "type": "slack" \| "discord", "webhookUrl": "…" }` or `{ "type": "telegram" }`. Replaces an existing channel of that type. |
| `POST` | `/api/v1/me/notification-channels/{id}/test` | Sends a test message now: `200 { ok: true }` or `422 { error }`. A success clears `broken`. |
| `DELETE` | `/api/v1/me/notification-channels/{id}` | `204`. |

A channel is `{ id, type, status, target, lastError, connectedAt, createdAt }`. `status` is
`pending` (a Telegram channel waiting for its code), `active` or `broken`. `target` is
masked, for example `hooks.slack.com/…a1b2`. The webhook URL or chat id is never
returned. `POST` responds with `{ channel, connectCode, connectUrl, expiresAt }`; the
code and its `t.me` link are only returned for Telegram, and only in that response.
Slack URLs must start with `https://hooks.slack.com/services/` and Discord URLs with
`https://discord.com/api/webhooks/`. Other URLs get `400` with `errors.webhookUrl`.
Telegram gets `400` when `telegramAvailable` is false.

Organization channels and defaults (org admins; `read` scope for `GET`, `admin` for writes):

| Method | Path | |
|---|---|---|
| `GET` | `/api/v1/orgs/{slug}/notification-channels` | `{ telegramAvailable, telegramBotUsername, kinds, channels }`. `kinds` lists the org-wide kinds. |
| `POST` | `/api/v1/orgs/{slug}/notification-channels` | `{ type, name, webhookUrl? }`. The Telegram link is a `startgroup` link. |
| `PATCH` | `/api/v1/orgs/{slug}/notification-channels/{id}` | `{ name?, modes?: { "<kind>": "<mode>" } }`. Only org-wide kinds are accepted; a missing kind is `off`. |
| `POST` | `/api/v1/orgs/{slug}/notification-channels/{id}/test` | As above. |
| `DELETE` | `/api/v1/orgs/{slug}/notification-channels/{id}` | `204`. |
| `GET`/`PUT` | `/api/v1/orgs/{slug}/notification-defaults` | `[{ kind, email, telegram, slack, discord }]` with nullable modes. `PUT { "defaults": [...] }` replaces the set. Kinds left out, or with every mode `null`, have no default. |

The org-wide kinds are `transitioned`, `sprintStarted`, `sprintCompleted`, `runSucceeded`,
`runFailed`, `runNeedsInput`, `runRefined` and `retroCompleted`. `retroCompleted` (a retro was closed; see
[Retrospectives](#retrospectives)) is for shared channels only and is off on every channel until
an admin turns it on.

### Who runs sprints

Creating, editing, deleting, starting and completing a sprint, and changing its capacity,
are for a project Admin (organization Owners and Admins are one implicitly) and the team's
lead, the same people who change the team's settings and board. Anyone else who can see the
project gets `403`; someone who cannot see it gets `404`. A team with no lead is run by its
project Admins. Planning stays open to Members: they add items to a sprint, take them out
and move them on its taskboard. `GET .../projects/{key}/teams/{teamId}` returns `canManage`,
whether the caller may run that team now; it is false while the project is archived or the
organization read-only. Tokens, the CLI and the MCP sprint tools are held to the same rule
as the identity they sign in as, and an agent to its owner's: it may run a team's sprints
when its owner may and it can write in the project itself, whatever its own lead flag says.
Only someone who may write in the project can be named a team's lead; anyone else is a `422`.
A Jira import creates sprints only when the person who started it may run the project's
default team when the import runs; otherwise its issues stay in the backlog and the job
reports one failure saying so.

### Sprint notices

A team's members hear that its sprint started (what was committed, the last day and the
goal), that it is about to end (the items and points still open), and that it completed
(committed, completed and carried over, and the goal), in their inbox, by email and on their
chat channels as their preferences say. The person who started or completed the sprint is
not told. The ending reminder goes out once per sprint, from 09:00 on the day before the
sprint's last day in the team's time zone (the organization's when the team has none); a
sprint started that day gets none. Moving an active sprint's end re-arms it for the new end. Start and completion also go to the organization's
shared channels that listen for them. Teams that estimate in hours hear item counts only.

Each notice can be turned off per team with `PATCH .../projects/{key}/teams/{teamId}`:
`sprintStartNotice`, `sprintEndingReminder` and `sprintCompletionSummary` (all `true` by
default; an absent field is left alone). Turning one off silences it everywhere, shared
channels included.

## Retrospectives

A sprint has at most one retrospective (retro). Its routes follow the sprints': reading needs
the `read` scope and starting or changing one the `write` scope. Whoever can see the project
can see its retros; anyone else gets `404`, as for sprints. An archived project's retros stay
readable and refuse every change with `409 project-archived` (`409 org-read-only` while the
organization is read-only).

| Method | Path | |
|---|---|---|
| `GET` | `/api/v1/orgs/{slug}/retro-templates` | `[{ key, name, columns }]`: the built-in templates, `went-well` (the default) first, then `start-stop-continue`, `mad-sad-glad` and `four-ls`. |
| `POST` | `/api/v1/orgs/{slug}/sprints/{sprintId}/retro` | `{ template?, templateId? }`, body optional: a built-in template's key, or the id of a saved template of the sprint's team or project. `201` with the new board, or `200` with the existing one: starting again, even concurrently, opens the sprint's retro. A planned sprint is a `409`; an unknown template, a template of another team or project, or both fields at once a `422`. |
| `GET` | `/api/v1/orgs/{slug}/sprints/{sprintId}/retro` | The sprint's retro, as `GET .../retros/{retroId}` returns it; `404` when the sprint has none or the caller cannot see it. |
| `GET` | `/api/v1/orgs/{slug}/teams/{teamId}/retro-templates` | `{ templates: [{ id, key, scope, teamId, name, columns, votesPerPerson, maxVotesPerTarget, canManage, version }], canCreateTeamTemplate, canCreateProjectTemplate }`: what the team's retros can start from. `scope` is `builtIn` (with a `key`, no `id` or `version`), `team` or `project`; built-in ones first, then the team's, then the project's, each by name. |
| `POST` | `/api/v1/orgs/{slug}/projects/{key}/retro-templates` | `{ teamId?, name, columns, votesPerPerson?, maxVotesPerTarget? }`: saves a template for one team of the project, or for every team when `teamId` is absent. `201` with the template. |
| `PATCH` | `/api/v1/orgs/{slug}/retro-templates/{templateId}` | `{ name?, columns?, votesPerPerson?, maxVotesPerTarget?, version }`: an absent field stays as it is; its team or project never changes. Returns the template. |
| `DELETE` | `/api/v1/orgs/{slug}/retro-templates/{templateId}?version=` | Deletes the template; retros started from it keep their columns. `204`. |
| `GET` | `/api/v1/orgs/{slug}/teams/{teamId}/retros` | `[{ id, sprintId, sprintName, sprintStartsOn, sprintEndsOn, phase, facilitator, cardCount, actionCount, openActionCount, createdAt, completedAt }]`, newest sprint first. `openActionCount` counts the actions whose item is not completed or removed, when the list is read; `completedAt` is null until `done`. |
| `GET` | `/api/v1/orgs/{slug}/retros/{retroId}` | The board. |
| `GET` | `/api/v1/orgs/{slug}/retros/{retroId}/export?format=md\|csv` | The caller's board as a file to download (`Content-Disposition: attachment`), Markdown (`text/markdown`, the default) or CSV (`text/csv`, UTF-8 with a byte order mark). Another `format` is a `422`. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/facilitator` | `{ userId, version }`: hands the facilitator role on. Returns the board. |
| `PUT` | `/api/v1/orgs/{slug}/retros/{retroId}/columns` | `{ columns: [{ id?, name }], version }`: the whole column list, in order. A listed `id` keeps that column (renamed if the name changed), an entry without one adds a column, and a column left out is removed. Setup phase only. Returns the board. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/phase` | `{ phase, version }`: moves the retro forward. Returns the board. |
| `PUT` | `/api/v1/orgs/{slug}/retros/{retroId}/timer` | `{ seconds, version }`: starts the countdown (`30` to `3600` seconds) or stops it (`null`). Returns the board. |
| `PATCH` | `/api/v1/orgs/{slug}/retros/{retroId}` | `{ isAnonymous?, hideCardsWhileWriting?, moodCheck?, votesPerPerson?, maxVotesPerTarget?, version }`: the facilitator's settings; an absent field stays as it is. Returns the board. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/cards` | `{ columnId, text }`: adds the caller's card. `201` with the board. |
| `PATCH` | `/api/v1/orgs/{slug}/retros/{retroId}/cards/{cardId}` | `{ text, version }`: rewrites the caller's own card. Returns the board. |
| `DELETE` | `/api/v1/orgs/{slug}/retros/{retroId}/cards/{cardId}` | Deletes the caller's own card. Returns the board. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/cards/{cardId}/group` | `{ targetCardId, expectedGroupId, expectedTargetGroupId }`: groups the card with another card of its column. Returns the board. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/cards/{cardId}/ungroup` | `{ expectedGroupId }`: takes the card out of its group. Returns the board. |
| `PATCH` | `/api/v1/orgs/{slug}/retros/{retroId}/groups/{groupId}` | `{ title, version }`: retitles a group. Returns the board. |
| `PUT` | `/api/v1/orgs/{slug}/retros/{retroId}/votes` | `{ cardId?, groupId?, count }`: sets how many of the caller's votes one ungrouped card or one group holds; `0` takes them back. Returns the board. |
| `GET` | `/api/v1/orgs/{slug}/retros/{retroId}/mood` | `{ enabled, open, voters, myVoteCast, minVoters, average, distribution }`: the mood check as the caller sees it. |
| `PUT` | `/api/v1/orgs/{slug}/retros/{retroId}/mood` | `{ score }`: records or replaces the caller's mood score, `1` to `5`. Returns the mood check as `GET` does. |
| `GET` | `/api/v1/orgs/{slug}/retros/{retroId}/actions` | `{ actions, previousRetro, previous }`: the retro's actions, oldest first, and the open actions of the team's previous retro. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/actions` | `{ cardId?, groupId?, title, type?, parentKey?, assigneeId?, dueDate?, sprint? }`: makes an action's item. `201` with the action. |
| `DELETE` | `/api/v1/orgs/{slug}/retros/{retroId}/actions/{actionId}` | Unlinks the action from the retro; the item stays. `204`. |
| `GET` | `/api/v1/orgs/{slug}/retros/{retroId}/discussion` | `{ retroId, phase, isAnonymous, canWrite, threads }`: the comments and reactions on the retro's groups and ungrouped cards, as the caller may see them. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/comments` | `{ cardId?, groupId?, text }`: adds the caller's comment. `201` with the discussion. |
| `DELETE` | `/api/v1/orgs/{slug}/retros/{retroId}/comments/{commentId}` | Deletes the caller's own comment. Returns the discussion. |
| `PUT` | `/api/v1/orgs/{slug}/retros/{retroId}/reactions` | `{ cardId?, groupId?, emoji, reacted? }`: puts the caller's reaction on the target (`reacted` true, the default) or takes it back (`false`). Returns the discussion. |
| `POST` | `/api/v1/orgs/{slug}/retros/{retroId}/summary` | Rewrites a done retro's wiki page from the retro as it is now, without a chat message. `202`; the page follows a moment later. |
| `GET` | `/api/v1/orgs/{slug}/projects/{key}/wiki/retros/{retroId}` | The retro's wiki page, `{ id, slug, title, parentId, position, updatedAt }` as the wiki tree lists it; `404` until it is written, or when the caller cannot read it. |

**Who may do what.** Starting a retro needs a project Member, as creating an item does; a
Guest gets `403`. The person who starts it is its facilitator, so an agent cannot start one
(`403`). The facilitator, a project
Admin or the team's lead can hand the role on, in any phase; anyone else gets `403`. The new
facilitator must be a person (not an agent) who is a Member of the project, or the request is
a `422`. A stale `version` is a `409`.

**Templates.** Anyone who can see the project lists a team's templates; anyone else gets
`404`, for a template's `PATCH` and `DELETE` too. A team's templates are managed by whoever
manages the team, a project Admin or the team's lead; a project-wide one by a project Admin;
anyone else gets `403`. A `teamId` that is not a team of the project is a `422`. A template
has a name of 1 to 80 characters (trimmed), unique in its team or, without a team, in its
project, ignoring case (a `422` on `name` when taken), the column rules below and the vote limits of
`PATCH .../retros/{retroId}` (5 and 3 when absent); anything else is a `422`. `PATCH` and
`DELETE` need the `version` the caller read (`422` when `DELETE` has none, `409` when stale),
and an archived project or a read-only organization refuses every change with `409` (the
list's `canManage` and `canCreate...` flags are then all `false`). Starting a sprint's retro
again opens it whatever template the request names, even one deleted since.

**Columns and phases.** A retro starts with its own copy of a template's columns (and a saved
template's vote limits), so changing a template never changes an existing retro. Only the facilitator changes the columns or the
phase (`403` for anyone else). A retro has 2 to 6 columns, each named with 1 to 60
characters (trimmed), no two with the same name; anything else is a `422`. The database
enforces the 2 to 6 count too and answers `409` if a race ever got past the endpoint.
Columns change only in `setup`; later they are a `409 retro-phase`. Phases move forward
only, and skipping is allowed: moving back or to the same phase is a `409 retro-phase`.
`done` is final: every later change is a `409 retro-done`, except handing the facilitator
role on. A phase change ends any running timer, and moving to `done` records when the retro
was completed.

**The timer.** Only the facilitator sets it (`403` for anyone else), in any phase but `done`
(`409 retro-done`). `seconds` outside `30` to `3600` is a `422`; a stale `version` is a
`409`. The server sets `timer: { endsAt, seconds }` with `endsAt` = its own now + `seconds`,
and every board carries `serverNow`, so each client counts down on the server's clock
rather than its own. Reaching `endsAt` changes nothing: the timer never moves the phase.
Setting it again restarts it from the server's now.

**Cards and privacy.** Any project Member writes cards, in the `write` phase only (`409
retro-phase` before or after it). A card has 1 to 500 characters of text (trimmed) and goes
in one of the retro's own columns; anything else is a `422`. Only a card's author can edit or
delete it, until the retro moves on from `write`; for anyone else, the facilitator and admins
included, the card does not exist (`404`). Editing is a compare-and-swap on the card's
`version`. Once the retro is `done`, every card write is a `409 retro-done`. The facilitator
chooses two settings, in `setup` only (`409 retro-phase` later, unless the value sent is the
current one; `409 retro-done` in any case once done; `403` for anyone else):

- `hideCardsWhileWriting`, on by default: while writing, each person's board holds only their
  own cards, and `cardCount` per column is the only sign of everyone else's. Moving to
  `group` reveals every card. Off, everyone sees every card as it is written.
- `isAnonymous`, off by default: no response names a card's author, not even to the author.
  `mine` still tells each person which cards are theirs.

A card is `{ id, columnId, groupId, text, author, mine, canEdit, votes, myVotes, version }`.
`author` is null in an anonymous retro. An anonymous retro lists cards in id order, which is
random, rather than in the order they were written, and gives `version` `0` on every card that
is not the caller's own. A person writes at most 50 cards on a retro and a retro holds at most
500; past either limit, adding a card is a `422`.

**Mood check.** The facilitator turns it on or off with `moodCheck` in the settings `PATCH`
(off by default), in `setup` only, under the same rules as the two privacy settings; turning
it off deletes every score in the same transaction. The board carries `moodCheck`. While the
check is open (`open`: on, and the retro in `setup` or `write`), any project Member who is a
person scores with `PUT .../mood` (`403` for a Guest or an agent; `422` for a `score` outside
`1` to `5`; `409 retro-mood-closed` when the check is off or closed, `409 retro-done` once
done). Scoring again replaces the caller's score; there is no `version`. A trigger refuses a
score outside the open phases too, so a score racing a phase move or the check being turned off
is never kept. No response carries a score, the caller's own included: `myVoteCast` says
whether they scored, and `voters` how many people did. `average` (rounded to two decimals) and
`distribution` (how many gave each score, `1` to `5` in that order) are `null` until the check
has closed (from `group` on) and at least `minVoters` (3) people scored; they are computed in
the database. `distribution` is the set of scores given, without who gave which. Anyone who
can see the retro reads `GET .../mood`. A score pushes no `retro.changed`; turning the check off
and moving the phase do. `voters` is live while the check is open, so polling it shows when
people score (never what).

**Groups.** In the `group` phase any project Member can group cards, anyone's (`409
retro-phase` in any other phase, `409 retro-done` once done; `403` below Member). A card is
grouped with another card of the same column: the card joins the target's group, or the two
form a new, untitled one. A target in another column, an unknown one or the card itself is a
`422`; the database also refuses a group that would span columns. A card leaving a group
(ungrouped, or grouped elsewhere) that would leave a single card behind dissolves the group.
Grouping a card with one already in its group, or ungrouping a card in no group, changes
nothing. Group and ungroup are compare-and-swaps on the groups the caller saw:
`expectedGroupId` is the card's group (null for none) and `expectedTargetGroupId` the
target's; when either has changed in the meantime the request is a `409` and the client
refetches. (A card's `version` is not used, since an anonymous retro does not show it for
other people's cards.) Of two cards dropped on the same ungrouped card at once, one forms
the group and the other gets a `409`; dropping it again joins the group. Concurrent drops never
lose a card or put one in two groups. A group's `title` is 0 to 120 characters (trimmed;
blank clears it, longer is a `422`), and renaming is a compare-and-swap on the group's
`version` (`409` when stale, `404` once the group is gone). A group is `{ id, columnId,
title, votes, myVotes, version }` and each card carries its `groupId`; nothing records who
grouped or titled. From `vote` on, groups no longer change.

**Votes.** Each person has `votesPerPerson` votes (default 5) and puts at most `maxPerTarget`
(default 3) on one card or group. The facilitator sets both through the settings `PATCH`
(`votesPerPerson` 1 to 20, `maxVotesPerTarget` 1 to `votesPerPerson`, else `422`) in
`setup`, `write` or `group`; from `vote` on they are a `409 retro-phase` unless the values
sent are the current ones. In the `vote` phase any project Member votes (`409 retro-phase`
in any other phase, `409 retro-done` once done; `403` below Member). A vote names exactly one
target: `cardId`, an ungrouped card of the retro, or `groupId`, one of its groups. A card in
a group is a `422` (vote for its group), and so is an unknown target, both or neither, or a
`count` outside `0` to `20`. `count` replaces the caller's count on that target; there is no
`version`, and sending the current count changes nothing. A count over `maxPerTarget`, or
one that would give the caller more than `votesPerPerson` votes in all, is a `409
retro-vote-limit`. The database enforces every limit and the phase itself (a trigger that
locks the retro row, so votes of one retro are applied one at a time), so concurrent votes
never get past them.

While voting, the board fills only the caller's own votes: `myVotes` on each card and group
and `voting.remaining`. `votes` (the totals) stays `null` for everyone, the facilitator
included, and `ranking` is `null`. From `discuss` on, `voting.totalsVisible` is true, every
card and group carries its `votes` total, and `ranking` lists `{ groupId, cardId, votes }`
for every group and ungrouped card, most votes first; ties keep the board's order (by column,
then where the entry stands in its column, a group where its first card is; in an anonymous
retro that is id order, never writing order). No response says who voted for what: other
people's votes only ever appear summed, and only from `discuss` on. `remaining` is `null` for
someone who cannot take part.

**Actions.** From `discuss` on, and once `done`, the facilitator turns a card or a group into
an action (`409 retro-phase` before `discuss`; `403` for anyone else; `409` in an archived
project or a read-only organization). An action is a real work item of the retro's team,
created exactly as `POST /projects/{key}/items` creates one (numbered, ranked, watched by the
facilitator and the owner) and labelled `retro-action` (the label is created on first use),
so it shows in the team's backlog and board, in search, in `filter=label:retro-action` and in
the MCP `search_items` tool. The item, its label and the link to the retro are written in one
transaction. Name exactly one source, `cardId` (any card of the retro) or `groupId`, else
`422`. `type` is `story` (the default) or `task`; a task needs `parentKey`, a story or bug of
the project, and a story may name an epic or feature; anything else is a `422`. `assigneeId`
must be someone who can see the project (`422`), `dueDate` is optional, and `sprint: "next"`
puts a story into the team's earliest planned sprint, logged in that sprint's scope like any
other planning (`422` when the team has no planned sprint, and for a task, which follows its
parent; `409` when that sprint is started or deleted while the action is being made). The
item's description is the card's text (or the group's title and its cards'
texts) and a link back to the retro; it never names who wrote a card, in any retro, and the
item's creator, history and notifications name the facilitator. An action is `{ id, itemId,
itemKey, type, title, stateName, stateCategory, assignee, dueDate, sprintId, cardId, groupId,
createdAt }`, read from the item each time, so it always shows the item's current state,
owner and due date. Deleting the item deletes the action; unlinking an action leaves the
item. Everyone who can see the retro reads its actions, and the team's list counts them
(`actionCount`, and `openActionCount` for those whose item is not completed or removed).

**Agents.** The MCP tools `get_retro`, `list_retro_actions` and `add_retro_card` and the
CLI's `aictiq retro` commands run these same handlers, so an agent sees exactly the board the
calling identity would see and writes cards under the same rules (Write phase only, project
Member). They also leave out `mine`, `canEdit` and the card `version`s, which mark the
caller's own cards, so in an anonymous retro an agent's answer never says who wrote anyone
else's card. See [agents.md](agents.md#retros).

**Previous actions.** In every phase, `GET .../actions` also carries what the team's previous
retro left open. `previousRetro` is `{ id, sprintId, sprintName }` of the team's most recent
retro whose sprint started before this one (a sprint without a retro is skipped; ties, which a
team's non-overlapping sprints cannot have, break by sprint id), or `null` when there is none.
It is chosen by sprint dates, not by when a retro was started, and never comes from another
team or project.
`previous` lists that retro's actions whose item is not in a completed or removed state, in
the same shape as `actions` and read from the item each time, so an item closed since drops off
and one reopened comes back. Only the immediately previous retro counts: an action still open
from two retros ago is not carried. Whoever can see the retro can read both lists.

**Discussion.** From `discuss` on, the groups and ungrouped cards (the `ranking`'s entries)
can be commented on and reacted to. Anyone who can see the retro reads the discussion
(before `discuss` it has no threads); writing needs a project Member, person or agent, as
for cards (`403` below Member, `409` in an archived project or a read-only organization),
and only in `discuss` (`409 retro-phase` before it, `409 retro-done` once done). The database
enforces the phase and the target (`work.check_retro_discussion()`), so no comment or
reaction is added or deleted in any other phase. A comment or reaction names exactly one
target, `cardId` (an ungrouped card of the retro) or `groupId` (one of its groups): a grouped
card, an unknown target, both or neither is a `422`. A comment is 1 to 1000 characters of
plain text (trimmed; never rendered as Markdown) with no mentions and no notifications; a
person writes at most 200 comments on a retro and a retro holds at most 2000 (`422` past
either). Comments are never edited. Only a comment's author deletes it; for anyone else, the
facilitator included, it is a `404`. `emoji` is one of the item comments' six reactions
(`422` otherwise); there is no `version`, and putting a reaction that is already there, or
taking back one that is not, changes nothing. Each write that changes something pushes
`retro.changed` once committed; nothing else (no audit row, no outbox message, no webhook).

`threads` lists `{ cardId, groupId, comments, reactions }` for each target with at least one
comment or reaction. A comment is `{ id, text, author, mine, canDelete, createdAt }`, oldest
first; a reaction is `{ emoji, count, reactedByMe, users }`, in the picker's order. **The
discussion follows the retro's anonymity.** In an anonymous retro `author` and `createdAt`
are null on every comment, the caller's own included, `mine` is the only sign of the caller's
own, and `users` is null: reactions are counted in the database and only `count` and
`reactedByMe` leave it. In a named retro `author` and `createdAt` are filled and `users` lists
who reacted. Comment ids are random (v4) UUIDs in every retro.

**Sprint facts** on the retro page come from the existing `GET /sprints/{sprintId}/report`
and `GET /teams/{teamId}/velocity`; there is no retro-specific route. Not every number in the
report is a snapshot. Committed work is recorded when the sprint starts, and completed and
carried-over work when it completes; those stay as recorded. The added, removed and cancelled
totals are worked out on each read from the sprint's scope log and the items as they are now:
their current estimates, and for cancelled work their current state. Re-estimating or
reopening such an item later changes those totals.

**Export.** `GET .../export` renders the caller's own board (the same projection as `GET
/retros/{retroId}`) and the retro's actions, and reads nothing else, so a file never holds
more than the caller's screen: a Guest can export what a Guest reads, nobody else gets `404`,
hidden cards stay out while writing (only a count per column shows), totals and ranks are
empty before `discuss`, and an anonymous retro's file names nobody, its CSV having no `author`
column. It works in every phase; the retro page offers it from `discuss` on. The CSV has one
row per card the board shows: `column, group, card, card_votes, group_votes, rank,
card_actions, group_actions[, author]`, in board order (a group's cards together, where its
first card is). `rank` is the place of the card's group, or of the card on its own, in
`ranking`; the action columns list item keys separated by `; `. Every cell is quoted, and one
starting with `=`, `+`, `-`, `@`, a tab or a line break gets a leading apostrophe so a
spreadsheet opens it as text. The Markdown lists the facts, then from `discuss` on every group
and card in `ranking` order with its column, total and actions (before it, the board by
column), then the actions; every piece of user text is escaped, so a card's Markdown stays
text. The file name is `retro-{projectKey}-{sprint}.md` or `.csv`, where `{sprint}` is the sprint's name lower-cased, its letters (any script, sent in `filename*`) and digits kept and every other run of characters one hyphen (`sprint` when nothing is left). The Markdown puts a multi-line sprint, column or person name on one line. Like every API response it
is `Cache-Control: no-store`.

**The board** is `{ id, projectKey, teamId, sprintId, sprintName, sprintState, phase,
facilitator, isAnonymous, hideCardsWhileWriting, voting: { votesPerPerson, maxPerTarget, remaining, totalsVisible },
timer, serverNow, viewer: { canParticipate, isFacilitator, canHandOff, readOnlyReason },
columns, groups, ranking, version, createdAt, completedAt }`; `completedAt` is null until `done`. `phase` is `setup`, `write`, `group`,
`vote`, `discuss` or `done`, in that order. `viewer` is what the caller may do now, and
`readOnlyReason` is `none`, `archived`, `orgReadOnly` or `done`. The board is built per
viewer: every read and every write response comes from the same projection, so what one
person sees never depends on which route answered.

A change to a retro pushes `retro.changed` with `{ id, teamId, sprintId }` to the project's
realtime subscribers. It names no actor. A vote pushes nothing: while voting nobody else's
board changes, and the voter's own board is the response; moving on to `discuss` pushes as any
phase change does. Retros are not delivered to webhooks, not written
to the audit log, and not included in project archives yet (their wiki pages are, as ordinary
pages).

**Summary.** Moving a retro to `done` writes its summary to the project's wiki and posts it to
the organization's shared chat channels; both happen in the workers, shortly after the
response. The page is `Retro: {sprint} ({team})`, under a top-level `Retros` page made the
first time (one per project, recognised by a flag rather than its title, so renaming or moving
it is fine). It lists the sprint's facts as the sprint report has them, the retro's facts (team,
dates, facilitator, how many cards, the mood result when the retro shows one), the five topics
with the most votes with their cards' text, and the actions with their owners. It names no
card's author in any retro, anonymous or not, and leaves out the discussion's comments and
reactions; an action's owner is its item's assignee. One
page per retro: adding or unlinking an action once done, or the facilitator's `POST .../summary`
(`403` for anyone else, `409 retro-phase` before `done`, `409` in an archived project or a
read-only organization), rewrites the same page as a new revision, and an unchanged summary
adds none. Rewriting replaces any hand edit of the page; its title and slug stay as first
written. A change to an action's item (its state or owner) does not rewrite the page by
itself; use `POST .../summary`. The page is read under the wiki's own access rules, like any
other page.

The chat message goes only to shared channels with the `retroCompleted` kind turned on (it is
off by default), once per close however often the event is retried, never on a later update.
It holds the sprint and team names, the number of cards, topics and actions (and how many are
open), the mood average when the retro shows one, and a link to the retro: no card's text, no
group title, no person. It needs `Email:BaseUrl` for the link.

## Comment mentions

`@Name` in a comment tags a person who can see the project. The token is their display
name with everything but letters, digits and hyphens removed (`@AnaKovač` for "Ana
Kovač"), or their first name alone when that fits only one person. The author is never a
candidate. When two people share a name, add a hyphen and the first eight hex digits of
the person's user ID (`@AnaKovač-5d7f9d82`); the web app's `@` list writes this for you.
A token that still fits more than one person tags nobody. `POST` and `PATCH` on a comment
return it in `ambiguousMentions`, so the author can pick the right person and edit the
comment. The field is filled only in those two responses.

## Comment reactions

Comments and replies support the fixed set 👍 👎 ❤️ 🎉 👀 ✅. Use
`PUT /api/v1/orgs/{slug}/items/{key}/comments/{commentId}/reactions` with
`{"emoji":"👍"}` to add a reaction, and
`DELETE /api/v1/orgs/{slug}/items/{key}/comments/{commentId}/reactions/{emoji}`
with a URL-encoded emoji to remove it. Both operations are idempotent and require the
same item visibility and `write` scope as commenting; archived projects are read-only.
These operations do not require a version. Guest roles can comment and react.

The comments response includes `reactions`, with `emoji`, `count`, `reactedByMe`, and
`users` (reactor IDs, display names, avatar keys, and agent flags). Removed reactions
are excluded. Each comment also has `canReact`, false for read-only credentials,
archived projects, and deleted comments. A user can add multiple different emojis,
each once per comment.
Deleting a comment clears its reactions, including its internal toggle history.

The first addition of each emoji by another user sends the comment author a `reacted`
Inbox notification and email. Removing or re-adding that same reaction sends nothing;
self-reactions never notify. Notification preferences accept `reacted`: disabling Inbox
suppresses both channels, and Email Off suppresses email independently. Immediate and
daily digest email modes use the existing delivery settings. No reaction commands are
added to the CLI or MCP tools.
