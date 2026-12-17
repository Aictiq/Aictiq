# Self-hosting Aictiq

The fastest way to run Aictiq is the compose bundle in
[`../deploy/`](../deploy/README.md) - five commands from a clean host. This document
covers the parts you may want to change, including backup and restore.

## Object storage

Aictiq stores attachments, avatars and wiki uploads in an S3-compatible object store.
The application speaks the S3 API and nothing else - there is no Garage-specific code
anywhere in the backend - so any S3 implementation works by changing configuration.

### What ships by default

[Garage](https://garagehq.deuxfleurs.fr/) runs alongside Postgres in development
(Aspire) and in the compose bundle. It is small, has no cloud dependencies, and stores
its data in a single volume. The configuration lives in `deploy/garage/garage.toml`, and
`deploy/garage/init.sh` provisions a fresh node: a cluster layout (without one Garage
rejects every S3 call), a bucket, and a key allowed to read and write it. The script is
idempotent, so restarting the container is safe.

### Configuration

| Setting | Environment variable | Meaning |
| --- | --- | --- |
| `S3:Endpoint` | `S3__Endpoint` | Where the API and Workers reach the store. Usually an internal address. |
| `S3:PublicEndpoint` | `S3__PublicEndpoint` | Where the **browser** reaches it. Defaults to `S3:Endpoint`. |
| `S3:PublicPathPrefix` | `S3__PublicPathPrefix` | A path prefix the browser sends and a proxy strips (`/s3`). Empty unless the store is served under a path on the app's origin. |
| `S3:Bucket` | `S3__Bucket` | Bucket name. `aictiq` by default. |
| `S3:AccessKey` | `S3__AccessKey` | Access key id. |
| `S3:SecretKey` | `S3__SecretKey` | Secret access key. |
| `S3:Region` | `S3__Region` | Signing region. `garage` for Garage; the real region for AWS. |
| `S3:ForcePathStyle` | `S3__ForcePathStyle` | `true` for Garage and MinIO. `false` for AWS S3 and R2. |
| `S3:UploadUrlTtlMinutes` | `S3__UploadUrlTtlMinutes` | Lifetime of a presigned upload URL. Default 15. |
| `S3:DownloadUrlTtlMinutes` | `S3__DownloadUrlTtlMinutes` | Lifetime of a presigned download URL. Default 5. |

These are validated when the service starts, so a typo stops a deployment rather than
surfacing later as a failed upload. `/health/ready` includes a `storage` check that HEADs
the bucket - it turns **Unhealthy** if credentials, addressing style or the bucket itself
are wrong, which keeps traffic away from a node that cannot accept an upload.

### Document attachments

Items, comments, replies and wiki pages accept Word (`.doc`, `.docx`), Excel (`.xls`,
`.xlsx`), PowerPoint (`.ppt`, `.pptx`), OpenDocument (`.odt`, `.ods`, `.odp`), RTF, CSV and
TSV files alongside the existing images, PDF, text, Markdown and ZIP uploads. Pick a file
with the editor's attachment button, or drag it into the editor.

The API enforces `Attachments:MaxBytes` (25 MiB by default) and
`Attachments:AllowedContentTypes`. When a client omits the MIME type or sends
`application/octet-stream`, the API resolves only the listed document extensions (plus
`.zip`, `.pdf`, `.txt`, `.md` and `.markdown`), then
checks the resolved type against the configured allowlist. This does not enable arbitrary
binary uploads or override an explicitly disallowed MIME type. Common aliases are stored
under the canonical type: a ZIP that Windows sends as `application/x-zip-compressed` is
`application/zip`, and `text/x-markdown` is `text/markdown`.

Documents retain their original bytes and filename. Downloads require access to the
project and attachment owner, use `Content-Disposition: attachment` and `nosniff`, and are
never rendered inline. Document contents are not sanitized or scanned for malware; use
malware scanning in the storage event path for deployments that accept untrusted files.
Macro-enabled Office MIME types (`.docm`, `.xlsm`, etc.) are not in the default allowlist.

### `PublicEndpoint`: the one setting people get wrong

Attachments on items and comments pass through the API - images are re-encoded to WebP on
upload - and are served from an authenticated API route, so they need nothing here. Avatars
still do not pass through the API: the API hands the browser a **presigned URL** and the
browser talks to the object store directly.

A presigned URL is signed with SigV4, and **the signature covers the `Host` header**. So
the URL must name the host the browser actually connects to. If the API reaches the store
at `http://garage:3900` on an internal network but the browser reaches it at
`https://files.example.com`, then:

```
S3__Endpoint=http://garage:3900
S3__PublicEndpoint=https://files.example.com
```

Get this wrong and uploads fail with `SignatureDoesNotMatch`. Note also that a reverse
proxy in front of the store must **not** rewrite the `Host` header (in nginx:
`proxy_set_header Host $host;` with the store served on its own name, or
`proxy_pass` without host rewriting) - rewriting it invalidates every signature.

The scheme, by contrast, is *not* signed, so terminating TLS at a proxy in front of a
plain-HTTP store is fine.

### Serving the store under a path on the app's origin

The compose bundle does this: Caddy routes `/s3/*` to Garage and strips the prefix. It
keeps everything on one origin, so uploads are same-origin and there is no CORS rule to
get wrong.

The signature covers the path, so the prefix cannot simply live in `S3:PublicEndpoint` -
the SDK would sign `/s3/aictiq/<key>` while the store, which receives the stripped
`/aictiq/<key>`, verifies the bare one. `S3:PublicPathPrefix` exists for exactly this:
the URL is signed **without** the prefix and the prefix is added afterwards, so both ends
agree. Set it to whatever the proxy strips:

```
S3__PublicEndpoint=https://aictiq.example.com
S3__PublicPathPrefix=/s3
```

and in Caddy:

```
handle_path /s3/* {
	reverse_proxy garage:3900
}
```

`handle_path` (not `handle`) is what strips the prefix. Leave `Host` alone.

### Swapping Garage out

Nothing but configuration changes. Remove the `garage` and `garage-init` containers from
your deployment and point the variables at the store you want.

**MinIO**

```
S3__Endpoint=http://minio:9000
S3__PublicEndpoint=https://files.example.com
S3__Bucket=aictiq
S3__AccessKey=...
S3__SecretKey=...
S3__Region=us-east-1
S3__ForcePathStyle=true
```

**AWS S3**

```
S3__Endpoint=https://s3.eu-west-1.amazonaws.com
S3__Bucket=your-bucket
S3__AccessKey=AKIA...
S3__SecretKey=...
S3__Region=eu-west-1
S3__ForcePathStyle=false
```

**Cloudflare R2**

```
S3__Endpoint=https://<account-id>.r2.cloudflarestorage.com
S3__PublicEndpoint=https://files.example.com
S3__Bucket=aictiq
S3__AccessKey=...
S3__SecretKey=...
S3__Region=auto
S3__ForcePathStyle=false
```

### Browser uploads and CORS

When the browser PUTs directly to a store on a **different origin** from the app, that
store needs a CORS rule allowing `PUT` and the `Content-Type` header from the app's
origin. Serving the store under the app's own domain through the reverse proxy (the
`/s3/` path the compose bundle uses) avoids CORS entirely and is the recommended setup.

### Object keys

```
org/{orgId}/project/{projectId}/attachments/{attachmentId}/{filename}
```

Tenant-first, so one organisation's objects can be listed, exported or deleted as a single
prefix. The authoritative record of what exists is the metadata in Postgres; a Workers job
removes blobs whose metadata is gone.

## First run

The API seeds an administrator and, optionally, the organization they own the first time
it starts against an empty database:

| Setting | Environment variable (compose) | Meaning |
| --- | --- | --- |
| `Seed:AdminEmail` | `SEED_ADMIN_EMAIL` | The first user. Created with the `Admin` role and a confirmed email. |
| `Seed:AdminPassword` | `SEED_ADMIN_PASSWORD` | Their initial password. Change it after signing in - it stays in `.env` otherwise. |
| `Seed:OrganizationName` | `SEED_ORG_NAME` | The organization to create, owned by that administrator. Blank means none. |
| `Seed:OrganizationSlug` | `SEED_ORG_SLUG` | Its address, the `{slug}` in `/orgs/{slug}`. Derived from the name when blank. |
| `Seed:OrganizationTimeZone` | `SEED_ORG_TIME_ZONE` | IANA identifier deciding when "today" ends for due dates and sprint boundaries. |
| `Org:AllowSelfServeCreation` | `ORG_ALLOW_SELF_SERVE_CREATION` | `true` by default. Set `false` to make the instance invitation-only; non-members are never told the seeded organization's identity. |

Organization seeding is **first-run only in the strict sense**: it does nothing once any
organization exists, not merely when one with that slug exists. Keying on the slug would
recreate a deliberately deleted organization on the next restart.

[Fleet mode](factory.md#9-fleet-mode-paid-hosted-plans) (runner tags, load balancing and
scale from zero) is not offered on self-hosted installs for now: the setting stays hidden and
runs dispatch as they always have. Support may come later.

## External Postgres and tenant roles

Aictiq uses two database logins. `aictiq_app` is the API/Workers login and is subject to
row-level security; it must not own the database, be a superuser, or have `BYPASSRLS`.
`aictiq_admin` owns the database and is used by the API only while applying migrations.
The Compose bundle creates both on its first Postgres initialization. For an external
Postgres cluster, have a cluster administrator bootstrap them before first start:

```sql
CREATE ROLE aictiq_admin LOGIN PASSWORD 'use-a-secret' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
CREATE ROLE aictiq_app LOGIN PASSWORD 'use-a-different-secret' NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT;
CREATE DATABASE aictiq OWNER aictiq_admin;
GRANT CONNECT ON DATABASE aictiq TO aictiq_app;
```

Then configure the API with both connections. Workers use the private admin connection
for bounded cross-organization maintenance (outbox, retention, billing, and webhook
sweeps); they expose no public application routes:

```dotenv
ConnectionStrings__appdb=Host=db.example;Database=aictiq;Username=aictiq_app;Password=...
ConnectionStrings__appdb-admin=Host=db.example;Database=aictiq;Username=aictiq_admin;Password=...
```

At startup the API uses `appdb-admin` under its advisory lock to run migrations. Those
migrations grant the app role only the required schema/table permissions and add `FORCE
ROW LEVEL SECURITY` policies to tenant data. Each API application query sets its organization
in `app.org_id`; an absent setting returns no tenant rows, including for raw SQL. Do not
put `appdb-admin` in a shell or an API request configuration. For a
managed service, ask its operator to run the bootstrap SQL if your database user cannot
create roles or databases.

The slug is permanent. Renaming an organization changes its display name and leaves the
address alone, because a slug is in every link a team has bookmarked, pasted into chat, or
written into an agent's configuration. Deleting an organization does not release its slug
either - a stale link should stay dead rather than start resolving to whoever claimed the
name next.

## Email

Watched-item workflow emails show the item title, type, priority, a short description,
and the state change. When a factory run moves the item, its public outcome, summary,
and pull request are included. Factory operators also get a link to the run details.
These emails follow each recipient's notification settings and online-presence rules.

Email is **optional**. An instance with no SMTP relay is a supported deployment, not a
broken one - it starts normally, and the screens that would have sent a message offer a
link to copy instead.

| Setting | Environment variable (compose) | Meaning |
| --- | --- | --- |
| `Email:Smtp:Host` | `EMAIL_SMTP_HOST` | The relay. **Empty means no email at all**; everything else here is then ignored. |
| `Email:Smtp:Port` | `EMAIL_SMTP_PORT` | 587 for submission, 465 for implicit TLS, 25 for a relay on your own network. |
| `Email:Smtp:UserName` | `EMAIL_SMTP_USERNAME` | Blank for a relay that authenticates by network location. |
| `Email:Smtp:Password` | `EMAIL_SMTP_PASSWORD` | |
| `Email:Smtp:UseStartTls` | `EMAIL_SMTP_STARTTLS` | On by default. Turn it off only for a sink on your own machine. |
| `Email:FromAddress` | `EMAIL_FROM_ADDRESS` | The envelope sender. Required alongside the host - mail without one is rejected. |
| `Email:FromName` | `EMAIL_FROM_NAME` | Display name on the From header. |
| `Email:BaseUrl` | `AICTIQ_URL` | Where links in email point. Must be the address a **recipient's browser** can reach. It is required whenever SMTP is configured; without it link-bearing mail is parked rather than built from a request host. |

### Confirming new accounts

When email is configured, a person who signs up with a password must confirm their
address before they can sign in. Registration answers `202` with no session and mails a
link to `/verify-email/<token>`; the link works for two days, only the newest one works,
and following it confirms the address without signing anyone in. Trying to sign in first
gets a clear "confirm your email" answer (only after the password is right, so it reveals
nothing to a stranger) with a button to send the link again - at most one mail a minute
per account.

Some accounts arrive already confirmed and are never asked:

- Sign-ins through Google or GitHub, whose providers already verified the address.
- The seeded administrator and agents.
- Anyone who completes a password reset: the reset link proves the same thing.

An **invitation** is not proof of the mailbox: whoever sent it chose the address, so
registering from one confirms by mail like any other sign-up, and the confirmation link
leads back to the invitation. For the same reason the API and the invite dialog show an
invitation's link only while email is unconfigured; once it is, the link goes to the
invited address alone.

Two events hand an account to whoever controls its mailbox: a completed password reset, and
the first Google or GitHub sign-in that links to an existing account by its address. Both
end every session, revoke the account's personal access tokens, remove its passkeys and
cancel a pending email change, and mail the owner when tokens or passkeys were revoked.
Anything that uses such a token, the CLI included, needs a new one afterwards. Providers
already linked stay linked; review them in **Settings → Security** after a suspected
takeover.

| Setting | Environment variable (compose) | Default | Meaning |
| --- | --- | --- | --- |
| `Features:EmailConfirmation` | `EMAIL_CONFIRMATION_ENABLED` | `true` | Require confirmation for new password accounts. Has no effect while email is unconfigured - without a relay there is no way to deliver the link, so sign-ups are signed in directly. |

Accounts created before confirmation was switched on (or while the instance had no
relay) are unconfirmed, and are asked to confirm the next time they sign in. To exempt
people you already trust, mark them confirmed directly:

```sql
UPDATE identity."AspNetUsers" SET email_confirmed = true WHERE email_confirmed = false;
```

## Two-factor authentication and passkeys

Both are opt-in for each person, from **Settings → Security**, and neither is ever asked
for at registration or forced by an organization.

- **Two-factor authentication** uses any authenticator app (TOTP). Turning it on shows a
  QR code, asks for one code to prove the app has the key, and hands out ten one-time
  recovery codes. From then on a password sign-in answers `202` with a short-lived ticket
  instead of a session, and only `POST /api/v1/auth/login/two-factor` with a code issues
  tokens. Wrong codes count towards the same lockout as wrong passwords (five, then
  fifteen minutes).
- **Passkeys** (WebAuthn) are a complete sign-in on their own, so they do not also ask
  for an authenticator code. People add, rename and remove them in Security settings and
  use **Sign in with a passkey** on the login page.
- Signing in with Google or GitHub does not ask for the second factor - the provider
  does its own. Personal access tokens (the CLI, MCP and agents) are not affected either.
- A password reset removes the account's passkeys; add them again afterwards.
- Turning two-factor on or off, generating new recovery codes, using a recovery code,
  and adding or removing a passkey each send the person a security email when email is
  configured.

Nothing needs configuring for either. A passkey belongs to the host name it was created
on, which Aictiq takes from the request; if a proxy in front of the API rewrites `Host`,
set the public name explicitly:

| Setting | Environment variable (compose) | Default | Meaning |
| --- | --- | --- | --- |
| `Passkeys:ServerDomain` | `PASSKEYS_SERVER_DOMAIN` | the request's host | The WebAuthn relying-party id, e.g. `aictiq.example.com`. Changing it later makes every existing passkey stop working. |

Browsers only offer passkeys on a secure origin (HTTPS, or `localhost`).

If someone loses both their authenticator and their recovery codes, an operator can turn
two-factor off for them directly; they can set it up again after signing in:

```sql
UPDATE identity."AspNetUsers" SET two_factor_enabled = false WHERE email = 'person@example.com';
```

## Bot protection (Cloudflare Turnstile)

An instance reachable from the internet should put its anonymous forms behind
[Cloudflare Turnstile](https://developers.cloudflare.com/turnstile/). With it on, sign-in,
sign-up, forgot-password and resend-confirmation each render a Turnstile widget, and the
API refuses the request unless it carries a token that **the API itself** has verified
with Cloudflare's `siteverify` endpoint. The widget alone would stop nothing - a bot
simply posts the form - so the check happens server-side, before the password hasher,
the user table or the mail outbox are touched:

- The token travels in the `X-Turnstile-Token` header and is single-use; the SPA resets
  the widget after every attempt.
- The action it was solved for must match the form (`login`, `register`, `forgot`,
  `resend-confirmation`), so a token from one form cannot open another.
- When `TURNSTILE_ALLOWED_HOSTNAME` is set, the host Cloudflare reports must match it.
- If Cloudflare cannot be reached the API **fails closed** with `503`: nothing is
  submitted, and the visitor tries again in a moment.
- The content security policy admits `https://challenges.cloudflare.com` (script and
  frame) only when Turnstile is configured.

Turnstile does not apply to personal access tokens, the CLI, MCP or runners - none of
those use the password endpoints. Leave both keys empty in development and on private
networks; that is the default.

| Setting | Environment variable (compose) | Meaning |
| --- | --- | --- |
| `Turnstile:SiteKey` | `TURNSTILE_SITE_KEY` | The widget's public key, served to the browser by `GET /api/v1/auth/challenge`. |
| `Turnstile:SecretKey` | `TURNSTILE_SECRET_KEY` | The private key, sent only to Cloudflare. Set both keys or neither - half a pair stops the API at start-up. |
| `Turnstile:AllowedHostnames:0` | `TURNSTILE_ALLOWED_HOSTNAME` | Optional. The host name a solved challenge must come from, such as `aictiq.example.com`. |

### Setting it up in Cloudflare

Your domain does not have to be proxied through Cloudflare, though that is how most
public instances run.

1. Sign in at [dash.cloudflare.com](https://dash.cloudflare.com), open **Turnstile** in the
   account sidebar (under *Application security* in newer layouts), and choose
   **Add widget**.
2. Name it after the deployment (for example `Aictiq production`).
3. Under **Hostnames**, add the host the app is served from, exactly as it appears in
   `AICTIQ_URL` (for example `app.aictiq.com`). Add staging hosts as separate widgets, so
   a key leaked from staging is useless in production.
4. **Widget mode: Managed.** Cloudflare decides per visitor whether an interactive check
   is needed; most people never see one. Leave **pre-clearance** off - Aictiq verifies
   every token itself.
5. Create the widget and copy the **Site Key** and the **Secret Key**.
6. On the server, add them to `deploy/.env`:

   ```dotenv
   TURNSTILE_SITE_KEY=0x4AAAAAAA...
   TURNSTILE_SECRET_KEY=0x4AAAAAAA...
   TURNSTILE_ALLOWED_HOSTNAME=app.aictiq.com
   ```

   and recreate the API: `docker compose up -d api`. The secret is a credential - keep it
   out of git, and rotate it in the dashboard (**Rotate secret key**) if it leaks.
7. Check it:

   ```bash
   curl -s https://app.aictiq.com/api/v1/auth/challenge
   # {"turnstileSiteKey":"0x4AAAAAAA..."}

   curl -sI https://app.aictiq.com/login | grep -i content-security-policy
   # ... script-src 'self' https://challenges.cloudflare.com ... frame-src 'self' https://challenges.cloudflare.com

   curl -s -X POST https://app.aictiq.com/api/v1/auth/login \
     -H 'Content-Type: application/json' -d '{"email":"x@example.com","password":"x"}'
   # {"type":"https://aictiq.com/problems/challenge-failed", "status":400, ...}
   ```

   Then sign in from a browser: the widget appears above the button, and the Turnstile
   analytics page in the dashboard starts counting solves and siteverify calls.

If the widget shows an error in the browser, the host name is usually missing from the
widget's list (error `110200`). A `503` from the API with "The verification check is
unavailable" means the API could not reach Cloudflare, or that Cloudflare rejected the
secret key - the API logs `Turnstile rejected the configured secret key` in that case.

To try the whole path without a live challenge, use Cloudflare's
[test keys](https://developers.cloudflare.com/turnstile/troubleshooting/testing/): site key
`1x00000000000000000000AA` with secret `1x0000000000000000000000000000000AA` always
passes, and secret `2x0000000000000000000000000000000AA` always fails. The test keys report
the host `example.com`, so leave `TURNSTILE_ALLOWED_HOSTNAME` empty while using them.

## Backup, restore, and upgrades

Back up both Postgres and Garage: the database only records attachment metadata, while
Garage contains the objects. From `deploy/`, run `./backup.sh` (optionally pass a target
directory). It briefly stops API and Workers to avoid writes during the dump and S3 sync.

To restore, start the compose dependencies, then run `./restore.sh backups/<timestamp>`.
The command requires typing `RESTORE`, replaces the database and bucket, and starts API
and Workers again. Practise this in a disposable environment; the backup and restore are
not atomic across Postgres and object storage, so keeping writers stopped is essential.

Personal access tokens issued before the `aiq_` prefix (they start with `jgl_`) no longer
authenticate: the prefix is how the API decides which handler sees the bearer. Issue new
tokens and update any CLI, MCP or CI configuration that carries one. Runner secrets
(`jrn_`) and browser sessions are unaffected.

API startup applies forward migrations. Downgrades are unsupported: restore a backup only
with a compatible application image. To move object stores, sync the bucket through the
S3 API rather than copying Garage volumes, then update the S3 settings and verify objects
before switching traffic.
| `Auth:Google:ClientId` / `ClientSecret` | `AUTH_GOOGLE_CLIENT_ID` / `_SECRET` | Optional. Set both to offer "Continue with Google". |
| `Auth:GitHub:ClientId` / `ClientSecret` | `AUTH_GITHUB_CLIENT_ID` / `_SECRET` | Optional. Set both to offer "Continue with GitHub". |

The redirect URI to register with each provider is
`${AICTIQ_URL}/api/v1/auth/external/<provider>/oauth` - `google` or `github`. Ask GitHub
for the `read:user` and `user:email` scopes: without the second one Aictiq is never told
which of the account's addresses has been verified, and it will refuse to sign anyone in
rather than trust an unverified one.

`/health/ready` reports which of the two states you are in:

```json
{ "status": "Healthy", "checks": { "email": "unconfigured" } }
```

**Unconfigured is Healthy, never Degraded.** A readiness probe exists to keep traffic away
from an instance that cannot serve; one that deliberately does not send email serves fine.

### How a message actually leaves

A module that has something to say raises `SendEmailRequested` through the transactional
outbox - never an SMTP call on the request path, so a relay that is slow or down cannot
fail the write that occasioned the message. Workers render it into `notify.email_outbox`
and a sweep hands each row to the relay, retrying with exponential backoff.

Rows settle into one of three terminal states, and the table is where you look when
someone says they never got an email:

- `sent` - the relay accepted it. Collected after `Email:Delivery:RetentionDays` (30).
- `skipped` - there is no relay configured on this instance. Never retried; no number of
  attempts conjures a relay. Collected on the same schedule, so the queue of an instance
  that will never send stays bounded.
- `failed` - a configured relay refused it `Email:Delivery:MaxAttempts` times (5). **Never
  collected**, exactly like a dead-lettered outbox message: nobody could deliver it, and
  that is an open incident rather than history. `last_error` says what the relay said.

### Watching mail without sending it

`docker compose --profile mailpit up -d` starts a local SMTP sink with a web inbox at
`http://localhost:8025`; point the app at it with `EMAIL_SMTP_HOST=mailpit`,
`EMAIL_SMTP_PORT=1025` and `EMAIL_SMTP_STARTTLS=false`. `dotnet run --project
backend/src/AppHost` wires the same thing up automatically in development.

## Telegram, Slack and Discord

Slack and Discord need nothing from you: people paste the incoming-webhook URL their
workspace gives them, and Workers posts to it. Only those platforms' webhook hosts are
accepted, so a pasted URL can never point the server at your internal network.

Telegram needs a bot, and a self-hosted instance must bring its own. Without one,
Telegram is not offered in settings or accepted by the API.

1. Create a bot with [@BotFather](https://t.me/BotFather) (`/newbot`) and note its token
   and username. To let it be added to group chats for shared channels, leave **Allow
   Groups** on.
2. Set:

| Setting | Env var (compose) | |
|---|---|---|
| `Notifications:Telegram:BotToken` | `TELEGRAM_BOT_TOKEN` | The token from BotFather. A secret. |
| `Notifications:Telegram:BotUsername` | `TELEGRAM_BOT_USERNAME` | Without the `@`. Used in the instructions and `t.me` links. |
| `Notifications:Telegram:WebhookSecret` | `TELEGRAM_WEBHOOK_SECRET` | A random string (`openssl rand -hex 32`). Telegram sends it with every update, and updates without it are refused. |

3. Register the bot's webhook with Telegram, once, against the public API address:

```sh
curl -s "https://api.telegram.org/bot$TELEGRAM_BOT_TOKEN/setWebhook" \
  -d "url=$AICTIQ_URL/api/v1/telegram/webhook" \
  -d "secret_token=$TELEGRAM_WEBHOOK_SECRET" \
  -d 'allowed_updates=["message"]'
```

The address must be reachable from the internet over HTTPS. Telegram does not call
`localhost`. The webhook only links chats: when someone sends `/start <code>`, it records
that chat for the code's channel and replies. Messages are sent by the Workers process
through `api.telegram.org`, which must be reachable outbound.

Chat messages queue in `notify.chat_outbox` and settle like email (`sent`, `skipped`,
`failed`). A channel that fails `Notifications:Chat:MaxAttempts` (5) times in a row is
marked broken. Its queued messages are skipped until its owner sends a successful test.
Digest lines wait in `notify.chat_digest_entries` until the 08:00 sweep.

Webhook URLs, chat ids and outgoing-webhook secrets are encrypted with ASP.NET Data
Protection. The key ring lives in `notify.data_protection_keys`, so the API and Workers
share it and it survives redeploys. Back it up with the database: a restored database
without its keys cannot decrypt them, and every channel would need connecting again.
HTTP client logging and tracing are off for chat requests, because their URLs are
credentials.

## GitHub App

Optional. A GitHub App lets an organization bind repositories to its projects: runs clone
and push with short-lived tokens, and branches can be created from items. Register one App
per instance and set these on the API:

| Setting | Holds |
| --- | --- |
| `GitHub:AppId`, `GitHub:AppSlug` | The App's numeric id, and its name in `github.com/apps/<slug>` |
| `GitHub:PrivateKey` | The App's private key, in PEM form |
| `GitHub:WebhookSecret` | The webhook secret. It also signs the state of the connect flow. |
| `GitHub:ClientId`, `GitHub:ClientSecret` | The App's OAuth client. Without both, nobody can connect a GitHub account; those already connected keep working. |

As environment variables the colon becomes a double underscore (`GitHub__AppId`). The
bundled compose file does not pass them, so add them to the `api` service in an override.

In the App's settings on GitHub:

- **Callback URL:** `${AICTIQ_URL}/integrations/github/setup`. This is required: GitHub refuses
  the authorization step when it is missing.
- **Request user authorization (OAuth) during installation:** turn it on. Connecting then takes
  one trip to GitHub. If you leave it off, set the **Setup URL** to the same address; Aictiq
  asks for the authorization separately.
- **Webhook URL:** `${AICTIQ_URL}/webhooks/github`.
- **Repository permissions:** Contents and Pull requests, read and write. Metadata is
  always included.

Aictiq links an installation only when the GitHub user who connects it administers **every**
repository in it, because linking gives the organization access to all of them. An owner of
the GitHub account always qualifies. An installation with no repositories is refused: select
at least one first. In an organization that enforces SAML single sign-on, that person needs
an active SSO session.

A run's token covers one bound repository, with Contents and Pull requests access and nothing
else the App was granted. GitHub therefore refuses a push that changes files under
`.github/workflows`.

**Upgrading:** versions before this check linked an installation to any organization whose
admin named its id. Compare `integrations.github_installations` with the GitHub accounts you
expect each organization to own, and delete any row that does not belong. Disconnecting in
the app is not enough: the row stays, and the rightful organization cannot link it.

## Rate limits

The API rate-limits by client address, except for requests carrying a personal access
token - those are partitioned by a hash of the token instead, so agents and CI sharing one
egress address do not throttle each other. The shipped defaults suit a team behind an
ordinary connection; raise them if your users reach the instance through a single NAT or
VPN address, and remember that a limit is a per-minute fixed window.

| Setting | Environment variable (compose) | Default | Meaning |
| --- | --- | --- | --- |
| `RateLimiting:GlobalPermitLimitPerMinute` | `RATE_LIMITING_GLOBAL_PER_MINUTE` | 300 | Every request, per address (or per token). |
| `RateLimiting:UploadPermitLimitPerMinute` | `RATE_LIMITING_UPLOADS_PER_MINUTE` | 20 | Presign and commit operations, per authenticated user and organization. |
| `RateLimiting:SearchPermitLimitPerMinute` | `RATE_LIMITING_SEARCH_PER_MINUTE` | 120 | Search operations, per authenticated user and organization. |
| `RateLimiting:McpRequestPermitLimitPerMinute` | `RATE_LIMITING_MCP_REQUESTS_PER_MINUTE` | 600 | HTTP requests to `/mcp`, which includes the handshake and tool listing. |
| `RateLimiting:McpPermitLimitPerMinute` | `RATE_LIMITING_MCP_TOOLS_PER_MINUTE` | 60 | Tool *calls* per token - the budget an agent polling in a loop spends. |

`RateLimiting:AuthPermitLimitPerMinute` (10 per address, on the sign-in and
password-recovery endpoints) is deliberately not a compose pass-through: it is what makes
credential stuffing expensive, and an instance that needs more than ten sign-in attempts a
minute from one address has a different problem.

The nightly performance job raises only the global guard, for exactly this reason - see
`docs/performance.md`.
