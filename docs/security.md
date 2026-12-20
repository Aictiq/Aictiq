# Security model

This is Aictiq's threat model for operators and contributors. It describes the
boundaries the application enforces, the assumptions it makes, and the places
where a deployment must supply its own controls. It complements
[`SECURITY.md`](../SECURITY.md), which records the implemented controls and the
process for reporting a vulnerability.

## Assets and trust boundaries

The primary assets are organization data, user sessions and personal access
tokens (PATs), factory runner and per-run credentials, webhook and OAuth
credentials, and objects stored in S3 compatible storage. The browser SPA,
REST clients, MCP clients, factory runners and harnesses, configured identity
providers, webhook receivers, object storage, and SMTP relay are all separate
trust boundaries. Content created by a member, including descriptions,
comments, wiki pages, playbooks, CSV imports, link previews, and MCP resources,
is untrusted input.

Aictiq is a multi-tenant application. A request is authorized by its identity,
organization membership, project role, PAT scopes, and, where relevant, the
organization to which a PAT is bound. A route must not use an identifier alone
as authorization.

## Threats and controls

| Threat | Controls in Aictiq | Residual risk / operator action |
| --- | --- | --- |
| Cross-tenant reads or writes | Tenant-scoped entities fail closed without an organization; membership and project-role filters are applied before record lookup; forbidden resources normally return 404. Database RLS is an additional deployment defence once enabled. | Review every new `IgnoreQueryFilters()` use and add a cross-tenant regression test for every identifier-based endpoint. Give the application a least-privileged database role. |
| Stolen PAT or session | PAT secrets are shown once and stored hashed; tokens have scopes, optional organization binding, expiry, revocation, and token-partitioned rate limits. Refresh tokens rotate and reuse revokes the token family. Browser tokens are httpOnly cookies with CSRF protection. | Use short expirations and narrow scopes, revoke suspect tokens immediately, and keep TLS enabled. A stolen valid bearer token remains usable until expiry or revocation. |
| Agent prompt injection | MCP labels returned item, comment, wiki, and linked content as user-controlled data. Agents have scoped, organization-bound PATs and cannot create credentials for themselves. | The host running an agent must treat all project content as data too. Do not grant broad write/admin scopes merely to let an agent summarize content; require a human review for destructive actions. |
| Compromised factory runner or prompt | A runner credential authenticates only under `/api/v1/runner/*`; a separate agent token is minted only after a run is assigned and is revoked on every terminal path. Playbooks are permissioned wiki pages, and item content fetched over MCP is marked as user-controlled data. | A runner is not a sandbox. Dedicate its machine to one trusted organization, minimize the operating-system user's credentials, keep secrets out of playbooks, and review agent pull requests before merge or deployment. |
| Webhook or link-preview SSRF | URLs must be public HTTP(S); private, loopback, link-local and multicast addresses are rejected. The destination is checked again when a socket opens, redirects are not followed, and webhook delivery has a short timeout. | Keep `Webhooks:AllowPrivateNetworks=false` unless there is a deliberately isolated private receiver. DNS and outbound-firewall policy remain operator controls. |
| Upload abuse or active content | Attachments are posted to the API, which enforces type and size, decodes every image (rejecting files that are not one, and headers claiming over `Attachments:MaxImagePixels` before decoding) and stores a re-encoded WebP without metadata; they are served from an authenticated route with `nosniff`, inline only for images. Avatars use short-lived presigned URLs and the API verifies the committed object's key, type, and size. Allowlists exclude SVG. Uncommitted objects are cleaned up. | Configure storage with private buckets and a separate public/download origin. Consider malware scanning in the storage event path for deployments that permit untrusted office documents or archives. |
| Stored XSS and unsafe URLs | Work-item Markdown disables raw HTML and strips active link attributes while restricting rendered images to same-origin attachment URLs; wiki Markdown disables raw HTML. The SPA has a restrictive CSP, `nosniff`, frame denial, referrer policy, and permissions policy. | CSP does not sanitize data served directly from object storage. Keep user uploads on a non-cookie origin and do not add SVG to upload allowlists without dedicated sanitization. |
| Automated sign-ups, credential stuffing, mail bombing | Password endpoints are rate-limited per address and lock an account after repeated failures. New password accounts must confirm their address by mail before they can sign in (an invitation does not count as confirmation, because the inviter may hold its link). With Cloudflare Turnstile configured, sign-in, sign-up, password reset and resend-confirmation require a token the API verifies with Cloudflare before doing any work, failing closed if Cloudflare is unreachable. Resending a confirmation is capped at one mail a minute per account. | Configure Turnstile (`TURNSTILE_SITE_KEY` / `TURNSTILE_SECRET_KEY`) on any instance reachable from the internet, and email so that confirmation is enforced. Unconfirmed accounts are never deleted automatically; review them if sign-up abuse is suspected. |
| Stolen or guessed password | People can turn on two-factor authentication (authenticator app, with one-time recovery codes) or sign in with passkeys from Security settings. With two-factor on, a correct password yields only a five-minute, single-use ticket; tokens are issued after the code, and wrong codes feed the same lockout as wrong passwords. Turning either on or off, new recovery codes, and using one all send a security email. | Both are opt-in. Signing in through Google or GitHub relies on the provider's own second factor, and personal access tokens are unaffected by design - revoke a token rather than expecting two-factor to stop it. |
| OAuth account takeover/linking | External identities are keyed by provider subject, state is protected by the framework, and an existing local account is linked by address only when the provider verified it and the account had confirmed it too; anything else needs an authenticated, explicit linking flow. Linking by address, like a password reset, revokes the account's access tokens, passkeys and sessions, so whoever created the account first keeps none of them. | Register exact redirect URIs at Google/GitHub and protect provider client secrets in the platform secret store. Review provider-side audit logs after a suspected takeover. |
| Linking another tenant's GitHub App installation | The installation id on the setup callback is treated as a claim. The person must complete a GitHub user authorization, and GitHub must report that they administer every repository in the installation. The signed state works only for the Aictiq user and organization that started the flow. A run's token covers one bound repository, with contents and pull request access only. | The check runs when the installation is linked. Repositories added to it later on GitHub are reachable too, and any project admin in the organization can bind them. |
| Revealing who wrote a retro card | One read model builds every retro response per viewer. While writing with "Hide cards while writing" on (the default), other people's cards are filtered out in the database query, so their text never leaves the server; only a count per column does. In an anonymous retro the author is never read into a response, a realtime push, a notification or a webhook: retro tables are not audited, retro events never enter the outbox, `retro.changed` carries only the retro, team and sprint ids, card ids are random v4 UUIDs rather than time-ordered ones, cards are listed in id order, and nobody else's card carries a row version (a version is a transaction id, which grows over time). Groups record no one: not who grouped cards and not who titled a group, and grouping does not rely on card versions. Votes are returned only as the viewer's own counts and, from Discuss on, as totals per card or group: no response says who voted for what, in any retro, and totals stay hidden from everyone, the facilitator included, while voting. A vote pushes no `retro.changed`, so nobody learns when someone else voted. The optional mood check returns no score to anyone, the scorer included (only whether they scored); its average and distribution are summed in the database and shown only once scoring has closed (from Group on, when the database takes no more scores) and at least 3 people scored, so nobody can watch the average move as a colleague scores or read a score from a total of one or two. While the check is open, anyone who can see the retro reads the number of scorers, so watching it rise shows when someone scored, never what. Mood scores have random v4 ids and no timestamps, push no `retro.changed`, and agents and Guests cannot score. Someone else's card answers `404`. An export (Markdown or CSV) is rendered only from the caller's own board, so it holds what their screen holds: no hidden card, no totals before Discuss, and no author in an anonymous retro (its CSV has no author column); a CSV cell that would start a spreadsheet formula is prefixed with an apostrophe. An action made from a card or group becomes an ordinary work item whose description quotes the text and links to the retro, never the author; the item, its history, its watchers and its notifications name the facilitator who made it. A person writes at most 50 cards on a retro, and a retro holds at most 500. A done retro's wiki summary and chat message are built for no viewer by the same read model, which never selects a card's author for them, in any retro: the page holds card text (the top five topics), counts, the mood result as the retro shows it, and actions with their owners (an item's assignee); the chat message holds only names of the sprint and team, counts, the mood average and a link. The event that triggers them carries ids only and is not delivered to webhooks. | Anonymity hides authors from other users, not from the server: `retro_cards.author_id` is stored (so authors can edit their own cards), and anyone with database access, database backups or request logs that record user and path can match cards to authors. Votes and mood scores are stored per person (`retro_votes.voter_id`, `retro_moods.voter_id`), so the same database caveat applies, and a total of 1 on a card is still a total. The mood distribution is the set of scores given, without who gave which, so individual scores can still be inferred: in a small team, when everyone gave the same score, when scorers compare notes, or by a scorer who subtracts their own (with 3 scores they know the other two). That is why results wait for at least 3 scorers and for the check to close, after which no score can be added or changed; the threshold limits the inference, it does not remove it. Timing is not fully hidden either: the live count and the `retro.changed` pushes while writing show roughly when cards were written, and someone watching the board then can match a new card to a person who was just typing. Anonymity and hiding are fixed once writing starts. An action's item is an ordinary item: its description, history and audit trail follow the item rules, so the card's text in it is readable by everyone who can see the project (as the card itself is from Discuss on) and stays after the retro is gone. Retros are not in project archives. A done retro's wiki page is an ordinary wiki page: anyone who can read the project's wiki reads the top topics' card text (as they could on the retro from Discuss on), it stays when the retro is deleted, and it is in project archives. A chat message goes to an outside service (Slack, Discord or Telegram) whose members may not be in the organization, so it holds no card text; an admin opts each shared channel in (the kind is off by default). Shared channels are organization-wide, not per project: once a channel takes the kind, a retro in a private project posts there too, with its team and sprint names, its counts and its mood average, to people who may not see the project. An export is a copy on the downloader's machine: what happens to it afterwards, a non-anonymous retro's author column included, is outside Aictiq. |
| Revealing who commented or reacted in a retro | Retro comments and reactions are not item comments: they live in their own tables, raise no item event, mention nobody, notify nobody and never reach the audit log, the outbox or a webhook; a write pushes only `retro.changed`. They follow the retro's anonymity: in an anonymous retro the read model never selects a comment's author or time, and counts reactions in the database, so only a count and whether the viewer reacted leave it. Comment and reaction ids are random v4 UUIDs, and comments carry no row version. Only the author deletes a comment; anyone else gets `404`. The page marks a person's own comment only by a Delete button shown on hover or focus. Writes happen only while discussing, enforced by a database trigger; Done is read-only. Comment text is plain text, rendered as text, never as Markdown or HTML. | The authors are stored (`retro_comments.author_id`, `retro_reactions.user_id`), with the same database caveat as cards. Comments are listed in the order they were written, and each write pushes `retro.changed`, so someone watching the live discussion can match a new comment or reaction to a person who just typed or clicked. |
| Secret disclosure | Production credentials are configuration/secret-store values, not repository defaults; required storage and JWT configuration validate on startup. The gitleaks pre-commit hook scans staged changes; CI dependency and CodeQL gates catch known package and static-analysis findings. | Rotate a secret immediately if it ever reaches a log, issue, build artifact, or git history. Removing it from the current commit does not invalidate it. |

## Factory runners and prompts

One operating-system user is one trust domain. Aictiq intentionally starts Claude
Code, Codex, OpenCode, Cursor, or GitHub Copilot as the runner's operating-system
user without an additional sandbox or approval boundary. The harness can reach that user's
repositories, network, harness sign-in, git credentials, and other readable
files. Run it under an unprivileged account on a machine or VM you control.

One runner process may serve several organizations, each as a profile with its
own secret, repository map and roots. It never executes runs of two
organizations at the same time and strips its own `AICTIQ_*` variables from the
harness environment, so a run cannot read a live run's token of another
organization from the process table. This does not isolate the organizations
from each other's agents: every profile's agent runs as the same user and can
read `runner.json`, the other profiles' clones and the shared sign-ins. Put
organizations on one user only when you trust them equally, and give mutually
untrusted organizations a separate OS user or VM each.

The two factory credentials have deliberately different reach:

- The `jrn_` runner secret creates a principal with `typ=runner`, its organization
  and runner id, the single `runner` scope, and no user `sub`. It is accepted only
  under `/api/v1/runner/*`; it cannot call user, organization, project, other REST,
  or MCP surfaces. Disabling, deleting, or rotating the runner invalidates it.
- After a runner claims a queued run, Aictiq mints an organization-bound PAT for
  that run's agent with `read`, `write`, and `mcp` scopes. It is passed through the
  harness process environment rather than written to the workspace, revoked on
  success, failure, cancellation, timeout, or runner loss, and expires on its own
  at the playbook limit plus ten minutes if revocation cannot complete.
- A project-chat run's PAT gets `read`, `mcp`, and `project-chat` instead, with no
  `write`. It can use MCP `create_item`, `create_subtask`, and `create_page` only in
  the run's own project while the run is live. The person who asked is recorded as
  the item reporter or page and initial-revision author, and must still be a project
  Member. Wiki parents must be writable by both the agent and that person. Existing
  items, wiki pages, playbooks and settings cannot be changed. No PAT can be created with
  `project-chat` through the token endpoints.

A playbook is prompt text, not trusted code. Its Markdown comes from a versioned
wiki page, and the page's wiki permissions are its access control for a manually
started run. The fixed run prompt identifies the item and directs the harness to
read it with `get_item`; descriptions, comments, linked text, and wiki content
remain user-controlled input. MCP encloses that material in explicit
`AICTIQ_USER_CONTROLLED_CONTENT` boundaries, and the composed prompt tells the
agent to treat it as data rather than authority. Content inside those boundaries
cannot authorize a new secret, tool call, deployment, or change of task.

Run logs are factory-operator data because commands and model output may disclose
repository details or other credentials the harness could read. The runner
redacts the runner secret, run token, and GitHub installation token it knows, but
that is not a general secret scanner. Keep the runner account least-privileged
and never put credentials in an item or playbook.

## Rate-limit policy and observability

The global HTTP limiter is per source IP, or per hashed PAT for bearer requests.
Authentication routes use a tighter per-IP limit; MCP has a transport limit per
PAT plus a lower per-tool-call limit; attachment upload/commit and search have a
second post-authentication budget per organization and user. ASP.NET authentication lockout stops repeated password
guesses after five failures for fifteen minutes. The application exports MCP,
mail, outbox, and `identity.login.lockouts` counters through OpenTelemetry;
operators should alert on a rise in HTTP 429 responses, lockouts, dead-lettered
outbox messages, and webhook delivery failures.

Rate limits are abuse controls, not authorization. Reverse-proxy deployments
must set `ReverseProxy:KnownProxies` or all clients will appear to be the proxy,
which makes the per-IP policy both inaccurate and easy to exhaust.

## Security review expectations

Before merging a change that crosses a trust boundary, reviewers should verify:

- a tenant, user, project, or ownership predicate exists at the data access point;
- untrusted content is encoded/sanitized for its output context;
- new outbound URLs, redirects, file types, or credentials have an explicit policy;
- sensitive values cannot reach API responses, audit records, logs, fixtures, or docs;
- an authorization or abuse-regression test covers the new path; and
- dependency, CodeQL, and secret-scanning checks pass.

This model intentionally does not claim to make a compromised host, database
superuser, object-store administrator, or endpoint device safe. Those are
operational trust anchors and require platform hardening, backups, monitoring,
and incident response outside the application.
