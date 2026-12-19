import type { AttachmentView, AttachmentWarnings } from './api/views.js'
import type { Context } from './context.js'
import { CliError, ExitCode } from './errors.js'
import { warn } from './output.js'

/** Matches the Markdown `aictiq attachment upload` prints, relative or with the host in front. */
const DownloadLink = /\/api\/v1\/orgs\/[^/\s)]+\/attachments\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\/download/gi

/** The attachment ids a Markdown body links to through the download route, lowercased and deduplicated. */
export function linkedAttachmentIds(markdown: string | undefined): string[] {
  if (!markdown) return []
  return [...new Set([...markdown.matchAll(DownloadLink)].map((match) => match[1]!.toLowerCase()))]
}

export type AttachmentOwner = { itemId: string } | { commentId: string } | { pageId: string }

export interface CommitPlan {
  /** Ids passed with `--attachment`: the caller asked for them, so a failure is an error. */
  explicit?: readonly string[]
  /** The saved body; the uploads it links to are committed best-effort. */
  body?: string
  /** Says what was already saved, e.g. "Comment 1f2e... was added to ACME-1", for a failure that follows. */
  saved: string
  /** What to run to repair the saved record when an explicit commit fails. */
  repair?: string
}

/**
 * An upload is only kept once something commits it, and an image pasted into a body without
 * `--attachment` used to be swept an hour later, leaving a broken image. Newer servers commit
 * the caller's linked uploads on save; committing them here too covers older servers. A 404
 * on a linked id is expected (it is already committed elsewhere, say a design image another
 * item links, or the server just did it), so only other failures are worth a warning.
 */
export async function commitAttachments(
  ctx: Context,
  orgSlug: string,
  owner: AttachmentOwner,
  plan: CommitPlan,
): Promise<void> {
  const explicit = [...new Set((plan.explicit ?? []).map((id) => id.toLowerCase()))]
  for (const attachmentId of explicit) {
    try {
      await commit(ctx, orgSlug, attachmentId, owner)
    } catch (error) {
      if (!(error instanceof CliError)) throw error
      const hint = plan.repair ? `\nFix it with: ${plan.repair}` : ''
      throw new CliError(
        `${plan.saved}, but attachment ${attachmentId} could not be attached: ${error.message}${hint}`,
        error.exitCode,
        error.problem,
      )
    }
  }
  for (const attachmentId of linkedAttachmentIds(plan.body)) {
    if (explicit.includes(attachmentId)) continue
    try {
      await commit(ctx, orgSlug, attachmentId, owner)
    } catch (error) {
      if (!(error instanceof CliError)) throw error
      if (error.exitCode === ExitCode.NotFound) continue
      warn(`Warning: attachment ${attachmentId} linked in the body was not attached: ${error.message}`)
    }
  }
}

/** Prints the server's after-save attachment warnings; the record itself was saved. */
export function reportAttachmentWarnings(view: AttachmentWarnings | undefined): void {
  for (const warning of view?.attachmentWarnings ?? []) warn(`Warning: ${warning}`)
}

async function commit(
  ctx: Context,
  orgSlug: string,
  attachmentId: string,
  owner: AttachmentOwner,
): Promise<void> {
  await ctx.client.request<
    AttachmentView,
    '/api/v1/orgs/{orgSlug}/attachments/{attachmentId}/commit',
    'post'
  >('post', '/api/v1/orgs/{orgSlug}/attachments/{attachmentId}/commit', {
    path: { orgSlug, attachmentId },
    body: owner,
  })
}

/** Quotes a value for a POSIX shell, so a printed command can be pasted as is. */
export function shellQuote(value: string): string {
  return `'${value.replace(/'/g, `'\\''`)}'`
}
