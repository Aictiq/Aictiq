import { describe, expect, it } from 'vitest'
import { linkedAttachmentIds, shellQuote } from '../src/attachments.js'
import { commentBody, pendingNote } from '../src/commands/attachment.js'
import type { AttachmentView } from '../src/api/views.js'

const a = 'a1b2c3d4-0000-4000-8000-000000000001'
const b = 'a1b2c3d4-0000-4000-8000-000000000002'

describe('linkedAttachmentIds', () => {
  it('finds download links, relative or absolute, image or plain, deduplicated and lowercased', () => {
    const body = [
      `![shot](/api/v1/orgs/acme/attachments/${a}/download)`,
      `[log](https://aictiq.example.com/api/v1/orgs/acme/attachments/${b.toUpperCase()}/download)`,
      `again ![shot](/api/v1/orgs/acme/attachments/${a}/download)`,
    ].join('\n')
    expect(linkedAttachmentIds(body)).toEqual([a, b])
  })

  it('ignores other attachment routes, malformed ids and empty bodies', () => {
    expect(linkedAttachmentIds(`/api/v1/orgs/acme/attachments/${a}/commit`)).toEqual([])
    expect(linkedAttachmentIds('/api/v1/orgs/acme/attachments/not-a-uuid/download')).toEqual([])
    expect(linkedAttachmentIds(`/api/v1/attachments/${a}/download`)).toEqual([])
    expect(linkedAttachmentIds('')).toEqual([])
    expect(linkedAttachmentIds(undefined)).toEqual([])
  })
})

describe('upload helpers', () => {
  const view = (id: string, name: string) =>
    ({ id, fileName: name, contentType: 'image/png', markdown: `![${name}](/api/v1/orgs/acme/attachments/${id}/download)` }) as AttachmentView & { markdown: string }

  it('appends the Markdown of uploads the text does not already link, each on its own line', () => {
    const uploads = [view(a, 'one.png'), view(b, 'two.png')]
    expect(commentBody(`Before ![one](/api/v1/orgs/acme/attachments/${a}/download)\n`, uploads)).toBe(
      `Before ![one](/api/v1/orgs/acme/attachments/${a}/download)\n\n${uploads[1]!.markdown}`,
    )
    expect(commentBody(undefined, uploads)).toBe(`${uploads[0]!.markdown}\n\n${uploads[1]!.markdown}`)
  })

  it('names the follow-up command with the real key, ids and quoted Markdown', () => {
    const note = pendingNote('ACME-7', [view(a, "it's.png")])
    expect(note).toMatch(/pending.*about an hour/)
    expect(note).toContain(
      `aictiq item comment ACME-7 --attachment ${a} -m '![it'\\''s.png](/api/v1/orgs/acme/attachments/${a}/download)'`,
    )
  })

  it('quotes for a POSIX shell', () => {
    expect(shellQuote("a 'b' $c")).toBe(`'a '\\''b'\\'' $c'`)
  })
})
