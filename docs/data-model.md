# Data model

One Postgres database, one schema per module, one migration history per schema. This page
is the map; the migrations in `backend/src/Modules/*/Migrations` are the truth.

## Conventions

- `snake_case` names, UUID v7 primary keys, `timestamptz` timestamps.
- Every tenant-owned table carries `organization_id uuid NOT NULL` and derives from
  `TenantEntity`, which is what applies the organization query filter and the row-level
  security policy. Composite uniqueness on such a table always includes `organization_id`.
- `xmin` is mapped as `Version` and round-trips through the API as the optimistic
  concurrency token; a stale write answers 409.
- `created_at/by` and `updated_at/by` are written by `AuditingInterceptor`, which also
  keeps sensitive columns (password and token hashes) out of the audit log.
- Modules never create cross-schema foreign keys. A reference that leaves its schema -
  an assignee, an agent, a trigger state - is validated on write instead.

## identity

ASP.NET Identity's tables plus what Aictiq needs on top, and the two shared
infrastructure tables every module uses.

| Table | Holds |
| --- | --- |
| `AspNetUsers` | people and agents - ASP.NET Identity's own table, extended with `is_agent`, `agent_owner_user_id` (an agent has an owner, a person does not), `avatar_key`, `time_zone`, `is_active` |
| `AspNetUserLogins` | Google and GitHub sign-in, unique per (provider, provider key) |
| `refresh_tokens` | SHA-256 hashes only; a rotation family is one session, and replaying a spent token revokes the family |
| `AspNetUserPasskeys` | WebAuthn credentials (public key, signature counter, name), keyed by credential id |
| `auth_challenges` | the state between the two requests of a sign-in step - "password OK, code pending" or a WebAuthn challenge - hashed, five minutes, single-use |
| `user_security_tokens` | password-reset, email-change and account-confirmation links, hashed; one live token per person per purpose |
| `personal_access_tokens` | hashed secret, 8-character prefix in the clear, scopes, expiry, revocation, optional organization binding |
| `user_onboarding` | product-tour and getting-started progress |
| `audit.audit_log` | append-only; UPDATE and DELETE are refused by trigger |
| `shared.outbox_messages` | integration events, written in the transaction that raised them |

## tenancy

The tenant boundary: who exists, where they belong and what they may do.

| Table | Holds |
| --- | --- |
| `organizations` | slug (permanent; a deleted one is retired in `retired_slugs`), name, plan, settings |
| `organization_members` | role (Owner, Admin, Member, Guest) and `can_operate_factory`; a trigger guarantees an organization always has an Owner |
| `invitations` | hashed token, role, optional project and project role, the factory flag; one live invitation per address per organization |
| `projects` | key (permanent, 2–10 uppercase), name unique per organization case-insensitively, visibility, `archived_at` |
| `project_members` | explicit project role; the implicit half comes from the organization role and the project's visibility |
| `teams` | sprint length, working days, estimation unit, time zone; exactly one default team per project |
| `team_members` | `is_lead`, capacity per day |

## work

| Table | Holds |
| --- | --- |
| `workflows`, `workflow_states`, `workflow_transitions` | per-project workflow; states carry a category (Proposed, Active, Resolved, Completed, Removed) |
| `items` | key, type (Epic, Feature, Story, Task, Bug), state, priority, assignee, team, sprint, parent, lexorank, estimates, claim fields, generated `tsvector` |
| `project_sequences` | the item number, incremented atomically in the insert's transaction, and the durable `templates_seeded` marker that prevents deleted or renamed built-ins from being seeded again |
| `labels`, `item_labels` | per-project labels |
| `comments`, `comment_revisions` | revisions are append-only |
| `item_history` | append-only field-level history; survives archival and retention |
| `attachments` | object key, size, checksum, owner (item, comment or wiki page); row first, object second |
| `item_relations`, `item_links` | related/blocks/duplicates, and commits, branches and pull requests |
| `item_templates`, `watchers`, `comment_reactions`, `saved_views` | per-project templates, per-item watchers, comment reactions and saved filters |
| `csv_import_jobs` | import runs and their per-row outcome |
| `sprints`, `sprint_scope_log`, `sprint_capacity` | one active sprint per team, no overlapping date ranges (a GiST exclusion constraint) |
| `boards` | column-to-state mapping, WIP limits, default grouping |
| `retro_columns` | a retro's own columns, copied from a template when it starts; 2 to 6 per retro, checked at commit by a deferred constraint trigger (`work.ensure_retro_column_count()`) that first locks the retro row `FOR NO KEY UPDATE` (so it queues behind other column changes to the same retro but not behind the foreign-key checks of column inserts); names 1 to 60 characters |
| `retros` | one per sprint (`ux_retros_sprint`), cascading with it; team, project, facilitator, phase (forward only, Setup to Done), anonymity, hiding cards while writing (on by default), the mood check (`mood_check`, off by default), vote limits, timer; not audited, so no audit row names who wrote what |
| `retro_cards` | a card's text (1 to 500 characters) and its author, stored even in an anonymous retro (only the API leaves the author out); a random v4 id, not a time-ordered one; a composite key to `retro_columns (retro_id, id)`, so a card is always in a column of its own retro; `group_id` with a composite key `(group_id, column_id)` to `retro_groups (id, column_id)` `ON DELETE SET NULL (group_id)`, so a group never spans columns and deleting it frees its cards |
| `retro_groups` | cards of one column grouped together, with a title (up to 120 characters); a composite key to `retro_columns (retro_id, id)`; no column records who grouped or titled it |
| `retro_votes` | one person's votes (`count` 1 to 20) on exactly one ungrouped card or one group (`num_nonnulls(card_id, group_id) = 1`), one row per voter and target (partial unique indexes); cascades with its retro, card or group. A `BEFORE INSERT OR UPDATE` trigger (`work.check_retro_vote()`) locks the retro row `FOR NO KEY UPDATE`, so votes of one retro apply one at a time, then refuses a vote outside the Vote phase, on a grouped card or another retro's target, over `max_votes_per_target` on one target, or past `votes_per_person` in all |
| `retro_actions` | a retro's actions: the work item made for each (`item_id`, `ON DELETE CASCADE`, so deleting the item deletes the action) and the card or group it came from (`ON DELETE SET NULL`; at most one of them); an item is at most one action (unique `item_id`); cascades with its retro. Nothing in it names who wrote the card |
| `retro_templates` | a team's (`team_id`) or a whole project's (`team_id` null) own retro templates: a name (1 to 80 characters, unique per scope ignoring case: `ux_retro_templates_scope_name` on `(organization_id, project_id, team_id, lower(name)) NULLS NOT DISTINCT`), column names (`text[]`, 2 to 6, each 1 to 60 characters once trimmed and no two alike ignoring case: `work.retro_column_names_ok(text[])`), and vote limits under the same checks as `retros`; deleted by the project purge; a retro copies from it, so changing or deleting a template changes no retro |
| `retro_moods` | one person's mood score (1 to 5) per retro (`ux_retro_moods_voter`), cascading with the retro; random v4 id and no timestamps. A `BEFORE INSERT OR UPDATE` trigger (`work.check_retro_mood()`) locks the retro row `FOR SHARE` and refuses a score unless the retro has `mood_check` on and is in Setup or Write |
| `retro_comments` | a plain-text comment (1 to 1000 characters) on exactly one group or ungrouped card of a retro, with its author, stored even in an anonymous retro (only the API leaves the author out); random v4 id; cascades with its retro, card or group. Not `work.comments`, whose events reach webhooks with their author |
| `retro_reactions` | one person's emoji (the item comments' set) on exactly one group or ungrouped card, one row per person, target and emoji (partial unique indexes); cascades with its retro, card or group. A `BEFORE INSERT OR UPDATE OR DELETE` trigger on both discussion tables (`work.check_retro_discussion()`) locks the retro row `FOR SHARE` and refuses any write outside the Discuss phase (Done keeps what was said), and a new row on a grouped card or another retro's target; a row going with its deleted retro is let through |

Parent/child type compatibility is a trigger, not endpoint validation: an Epic takes no
parent, a Feature belongs to an Epic, a Task to a Story or Bug.

## wiki

| Table | Holds |
| --- | --- |
| `pages` | tree per project, slug unique per parent, current revision, search vector; `parent_id` cascades, so deleting a page deletes its subtree. `is_retros_section` marks the project's one Retros page (`ux_pages_project_id_retros_section`, partial); `source_retro_id` is the done retro a page summarises, one page per retro (`ux_pages_source_retro` on `(organization_id, project_id, source_retro_id)`, partial). No foreign key to the retro: the Wiki module does not reference WorkItems, and a page outlives its retro as an ordinary page. An archive carries `is_retros_section` but not `source_retro_id` |
| `page_revisions` | append-only; DELETE only while the delete-subtree function holds its flag |
| `page_item_links` | page ↔ work item, at a revision |
| `page_permissions` | team, user or project-role grants; absence inherits from the parent, then the project |

## integrations

| Table | Holds |
| --- | --- |
| `github_installations`, `repo_bindings` | the App installation and repository-to-project bindings |
| `github_deliveries` | delivery id as primary key - webhook idempotency; only deliveries of a linked installation are stored, under its organization |
| `webhook_subscriptions`, `webhook_deliveries` | outgoing webhooks, hashed secret, per-attempt delivery record |

## analytics

| Table | Holds |
| --- | --- |
| `item_transitions` | one row per state change, keyed by the integration event id |
| `item_state_daily` | the daily snapshot burndown and flow charts read |
| `dashboards` | saved layouts |

## notify

| Table | Holds |
| --- | --- |
| `notifications` | in-app notifications per user |
| `preferences` | per-kind in-app and email choice |
| `digests`, `presence` | per-user digest scheduling, and last-seen state for read tracking |
| `email_outbox` | queued mail; claimed under `FOR UPDATE SKIP LOCKED`, swept by the delivery service, `failed` rows kept as incidents |

## billing

Hosted-service tables; a self-hosted instance carries them empty.

| Table | Holds |
| --- | --- |
| `plans` | price and a `limits` JSON document: seats, projects, storage, features, and service allowances such as run-log and analytics retention |
| `subscriptions` | Stripe ids, status, period, founding-price fields |
| `evaluations` | exactly one window per organization, born with it and never rewritten |
| `usage_snapshots`, `stripe_events` | metering, and event-id de-duplication |

## automation

The AI software factory.

| Table | Holds |
| --- | --- |
| `runners` | hashed `jrn_` secret, capabilities (harnesses, OS, arch, CLI version, parallelism, machine id, and for the setup guide: service start, mapped project keys, repository roots), `last_seen_at`, disabled/deleted; soft-deleted because a runner id is on every run it ran |
| `playbooks` | harness, wiki page holding the instructions, success/failure states, time limit; one default per project |
| `project_settings` | repository source (GitHub binding or runner-local checkout), default branch, path hint, default agent, default runner |
| `member_runners` | the runner a project Admin assigned to one member, `(project_id, user_id)` unique; locks a non-Admin's own runs to it, deleted with the runner |
| `runs` | the queue and the record: status, harness, the runner it was sent to (if any), prompt snapshot, agent token, timings, outcome, pull request, cost and tokens. A partial unique index on `(item_id) WHERE status < 3` is what guarantees **one live run per item** |
| `run_log_chunks` | `(run_id, seq)`, inserted `ON CONFLICT DO NOTHING`, capped per run and pruned after the retention window; run rows are kept |
| `rules`, `rule_firings` | state-entry triggers, and the `(rule_id, item_id, event_id)` key that makes a redelivered event fire once |

## Related

- [Architecture](../ARCHITECTURE.md) - module boundaries, contracts and the request path.
- [Engineering invariants](./invariants.md) - the rules these tables enforce.
- [Security model](./security.md) - what the constraints above are defending.
- [Performance](./performance.md) - the budget, current baseline and what guards it.
