import { readFile, writeFile } from 'node:fs/promises'
import { basename, extname } from 'node:path'
import { Command } from 'commander'
import type { AttachmentView } from '../api/views.js'
import { linkedAttachmentIds, shellQuote } from '../attachments.js'
import { createContext } from '../context.js'
import type { GlobalOptions } from '../context.js'
import { CliError, ExitCode } from '../errors.js'
import { print, printJson, warn } from '../output.js'
import { normalizeItemKey, projectKeyOf, readBody } from '../resolve.js'
import { postComment } from './item.js'

/** Image types by extension; anything else goes as octet-stream and the server decides. */
const imageTypes: Record<string, string> = {
  '.png': 'image/png',
  '.jpg': 'image/jpeg',
  '.jpeg': 'image/jpeg',
  '.gif': 'image/gif',
  '.webp': 'image/webp',
}

/** Attachment bytes are intentionally written verbatim: agents may fetch screenshots, logs,
 * PDFs or archives, and formatting them would corrupt every type except text. */
export function attachmentCommand(globals: () => GlobalOptions): Command {
  const attachment = new Command('attachment').description('Download or upload attachments')
  attachment
    .command('get')
    .description('Write an attachment to stdout, or to --output')
    .argument('<id>', 'Attachment UUID')
    .option('-o, --output <path>', 'Write to this path instead of stdout')
    .action(async (id: string, options: { output?: string }) => {
      const ctx = createContext(globals())
      const bytes = await ctx.client.download(
        '/api/v1/orgs/{orgSlug}/attachments/{attachmentId}/download',
        { path: { orgSlug: await ctx.org(), attachmentId: id } },
      )
      if (options.output) {
        await writeFile(options.output, bytes, { mode: 0o600 })
        return
      }
      process.stdout.write(bytes)
    })

  // Committed files only, so a listed upload is one the sweeper will not delete. `get` cannot
  // tell: a pending upload downloads fine for the person who uploaded it.
  attachment
    .command('list')
    .description("List an item's attached files, its comments' included; pending uploads are not listed")
    .requiredOption('--item <key>', 'Item key, e.g. ACME-123')
    .action(async (options: { item: string }) => {
      const ctx = createContext(globals())
      const views = await ctx.client.request<
        AttachmentView[],
        '/api/v1/orgs/{orgSlug}/items/{itemKey}/attachments',
        'get'
      >('get', '/api/v1/orgs/{orgSlug}/items/{itemKey}/attachments', {
        path: { orgSlug: await ctx.org(), itemKey: normalizeItemKey(options.item) },
        query: { include: 'comments' },
      })
      if (ctx.json) return printJson(views)
      if (views.length === 0) return print('No attached files.')
      for (const view of views) {
        print(`${view.id}  ${view.commentId ? `comment ${view.commentId}` : 'item'}  ${view.fileName}`)
      }
    })

  // Uploads stay pending until something commits them: a comment that attaches them
  // (`item comment --attachment`, or the MCP add_comment tool's attachmentIds), or a comment,
  // item description or wiki page whose saved body links them. The server deletes an
  // uncommitted upload after about an hour, which is what left comments with broken images.
  attachment
    .command('upload')
    .description(
      "Upload files as pending attachments in an item's project; prints each id and its Markdown. Attach them to a comment within the hour, or pass --comment to do it in one step",
    )
    .argument('<files...>', 'Files to upload')
    .requiredOption('--item <key>', 'Item key whose project receives the files, e.g. ACME-123')
    .option('--comment', 'Post a comment on --item with the uploads attached and shown')
    .option('-m, --body <markdown>', 'With --comment: comment text; Markdown for uploads it does not link is appended')
    .option('--body-file <path>', 'With --comment: read the comment text from a file, or - for stdin')
    .action(
      async (
        files: string[],
        options: { item: string; comment?: boolean; body?: string; bodyFile?: string },
      ) => {
        const ctx = createContext(globals())
        if (!options.comment && (options.body !== undefined || options.bodyFile !== undefined)) {
          throw new CliError('-m and --body-file need --comment.', ExitCode.Validation)
        }
        // Read before uploading, so a bad --body-file does not leave orphaned uploads behind.
        const text = options.comment ? await readBody(options.body, options.bodyFile) : undefined
        const orgSlug = await ctx.org()
        const itemKey = normalizeItemKey(options.item)
        const projectKey = projectKeyOf(itemKey)
        const uploaded: Uploaded[] = []
        for (const file of files) {
          let bytes: Buffer
          try {
            bytes = await readFile(file)
          } catch (error) {
            throw new CliError(`Cannot read ${file}: ${error instanceof Error ? error.message : String(error)}`, ExitCode.Validation)
          }
          const form = new FormData()
          const type = imageTypes[extname(file).toLowerCase()] ?? 'application/octet-stream'
          form.append('file', new Blob([new Uint8Array(bytes)], { type }), basename(file))
          const view = await ctx.client.upload<AttachmentView, '/api/v1/orgs/{orgSlug}/projects/{projectKey}/attachments'>(
            '/api/v1/orgs/{orgSlug}/projects/{projectKey}/attachments',
            form,
            { path: { orgSlug, projectKey } },
          )
          const url = `/api/v1/orgs/${encodeURIComponent(orgSlug)}/attachments/${view.id}/download`
          const label = view.fileName.replace(/[[\]]/g, '')
          const markdown = view.contentType.startsWith('image/') ? `![${label}](${url})` : `[${label}](${url})`
          uploaded.push({ ...view, markdown })
        }

        if (options.comment) {
          const body = commentBody(text, uploaded)
          const ids = uploaded.map((view) => view.id)
          const comment = await postComment(ctx, orgSlug, itemKey, body, ids)
          if (ctx.json) return printJson({ attachments: uploaded, comment })
          for (const view of uploaded) print(`${view.id}  ${view.markdown}`)
          return print(`Comment ${comment.id} added to ${itemKey}.`)
        }

        if (ctx.json) return printJson(uploaded)
        for (const view of uploaded) print(`${view.id}  ${view.markdown}`)
        if (uploaded.length > 0) warn(pendingNote(itemKey, uploaded))
      },
    )
  return attachment
}

type Uploaded = AttachmentView & { markdown: string }

/** The given text, then the Markdown of every upload it does not already link, one per line. */
export function commentBody(text: string | undefined, uploaded: readonly Uploaded[]): string {
  const linked = new Set(linkedAttachmentIds(text))
  const missing = uploaded.filter((view) => !linked.has(view.id.toLowerCase())).map((view) => view.markdown)
  const lead = text?.trimEnd() ?? ''
  return [...(lead ? [lead] : []), ...missing].join('\n\n')
}

/** Goes to stderr so stdout keeps its one `id  markdown` line per file for scripts. */
export function pendingNote(itemKey: string, uploaded: readonly Uploaded[]): string {
  const ids = uploaded.map((view) => view.id).join(' ')
  const markdown = uploaded.map((view) => view.markdown).join(' ')
  return [
    'These uploads are pending: they are deleted after about an hour unless a comment, item or wiki page attaches or links them.',
    'Attach them to a comment with:',
    `  aictiq item comment ${itemKey} --attachment ${ids} -m ${shellQuote(markdown)}`,
  ].join('\n')
}
