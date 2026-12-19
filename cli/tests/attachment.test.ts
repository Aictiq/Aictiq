import { existsSync, readFileSync, writeFileSync } from 'node:fs'
import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createProgram } from '../src/program.js'
import { FakeInstance } from './runner/fake-instance.js'

describe('aictiq attachment get', () => {
  let instance: FakeInstance
  beforeEach(async () => { instance = await new FakeInstance().start() })
  afterEach(async () => { vi.restoreAllMocks(); await instance.stop() })

  it('uses the scoped authenticated download route and writes exact bytes outside the checkout', async () => {
    const id = 'a1b2c3d4-0000-4000-8000-000000000001'
    const bytes = new Uint8Array([0, 255, 1, 2])
    const output = join(mkdtempSync(join(tmpdir(), 'aictiq-attachment-')), 'screenshot.webp')
    instance.on((request) => request.path === `/api/v1/orgs/acme/attachments/${id}/download`
      ? { status: 200, body: bytes }
      : undefined)

    await createProgram().parseAsync(
      ['--url', instance.url, '--token', 'aiq_secret', '--org', 'acme', 'attachment', 'get', id, '-o', output],
      { from: 'user' },
    )

    expect(existsSync(output)).toBe(true)
    expect(readFileSync(output)).toEqual(Buffer.from(bytes))
    expect(instance.to(`/attachments/${id}/download`)).toHaveLength(1)
  })
})

describe('aictiq attachment upload and item comment --attachment', () => {
  let instance: FakeInstance
  beforeEach(async () => { instance = await new FakeInstance().start() })
  afterEach(async () => { vi.restoreAllMocks(); await instance.stop() })

  it('uploads into the item\'s project and commits the uploads to the posted comment', async () => {
    const id = 'a1b2c3d4-0000-4000-8000-000000000002'
    const commentId = 'c0000000-0000-4000-8000-000000000003'
    const file = join(mkdtempSync(join(tmpdir(), 'aictiq-upload-')), 'result.png')
    writeFileSync(file, Buffer.from([137, 80, 78, 71]))
    instance.on((request) => {
      if (request.path === '/api/v1/orgs/acme/projects/ACME/attachments') {
        return { status: 200, body: { id, fileName: 'result.webp', contentType: 'image/webp', sizeBytes: 4 } }
      }
      if (request.path === '/api/v1/orgs/acme/items/ACME-7/comments') return { status: 201, body: { id: commentId } }
      if (request.path === `/api/v1/orgs/acme/attachments/${id}/commit`) return { status: 200, body: { id, commentId } }
      return undefined
    })
    const out = vi.spyOn(process.stdout, 'write').mockImplementation(() => true)
    vi.spyOn(process.stderr, 'write').mockImplementation(() => true)
    const global = ['--url', instance.url, '--token', 'aiq_secret', '--org', 'acme']

    await createProgram().parseAsync([...global, 'attachment', 'upload', file, '--item', 'acme-7'], { from: 'user' })
    const upload = instance.to('/projects/ACME/attachments')[0]!
    expect(upload.method).toBe('POST')
    expect(upload.body).toContain('filename="result.png"')
    expect(upload.body).toContain('Content-Type: image/png')
    expect(out.mock.calls.map((call) => String(call[0])).join('')).toContain(
      `![result.webp](/api/v1/orgs/acme/attachments/${id}/download)`,
    )

    await createProgram().parseAsync(
      [...global, 'item', 'comment', 'ACME-7', '-m', 'proof', '--attachment', id],
      { from: 'user' },
    )
    const commits = instance.to(`/attachments/${id}/commit`)
    expect(commits).toHaveLength(1)
    expect(commits[0]!.body).toEqual({ commentId })
  })
})

describe('pending uploads are committed by what links them', () => {
  const explicit = 'a1b2c3d4-0000-4000-8000-000000000010'
  const linked = 'a1b2c3d4-0000-4000-8000-000000000011'
  const elsewhere = 'a1b2c3d4-0000-4000-8000-000000000012'
  const overPlan = 'a1b2c3d4-0000-4000-8000-000000000013'
  const commentId = 'c0000000-0000-4000-8000-000000000020'
  const link = (id: string) => `![shot](/api/v1/orgs/acme/attachments/${id}/download)`
  const global = () => ['--url', instance.url, '--token', 'aiq_secret', '--org', 'acme']
  let instance: FakeInstance
  let out: ReturnType<typeof vi.spyOn>
  let err: ReturnType<typeof vi.spyOn>
  const stdout = () => out.mock.calls.map((call: unknown[]) => String(call[0])).join('')
  const stderr = () => err.mock.calls.map((call: unknown[]) => String(call[0])).join('')

  beforeEach(async () => {
    instance = await new FakeInstance().start()
    instance.on((request) => {
      if (request.path === '/api/v1/orgs/acme/items/ACME-7/comments') return { status: 201, body: { id: commentId } }
      if (request.path === `/api/v1/orgs/acme/items/ACME-7/comments/${commentId}`) {
        return { status: 200, body: { id: commentId, attachmentWarnings: ['attachment x was not kept: storage is full'] } }
      }
      if (request.path.endsWith(`/attachments/${elsewhere}/commit`)) return { status: 404, body: { title: 'Not found', status: 404 } }
      if (request.path.endsWith(`/attachments/${overPlan}/commit`)) return { status: 402, body: { title: 'Storage allowance used up', status: 402 } }
      if (request.path.includes('/commit')) return { status: 200, body: {} }
      return undefined
    })
    out = vi.spyOn(process.stdout, 'write').mockImplementation(() => true)
    err = vi.spyOn(process.stderr, 'write').mockImplementation(() => true)
  })
  afterEach(async () => { vi.restoreAllMocks(); await instance.stop() })

  it('commits linked uploads best-effort: a 404 is silent, any other failure only warns', async () => {
    const body = [link(explicit), link(linked), link(elsewhere), link(overPlan)].join('\n')
    await createProgram().parseAsync(
      [...global(), 'item', 'comment', 'ACME-7', '-m', body, '--attachment', explicit],
      { from: 'user' },
    )
    for (const id of [explicit, linked, elsewhere, overPlan]) {
      expect(instance.to(`/attachments/${id}/commit`)).toHaveLength(1)
      expect(instance.to(`/attachments/${id}/commit`)[0]!.body).toEqual({ commentId })
    }
    expect(stderr()).toContain(`attachment ${overPlan} linked in the body was not attached: Storage allowance used up`)
    expect(stderr()).not.toContain(elsewhere)
    expect(stdout()).toContain(`Comment ${commentId} added to ACME-7.`)
  })

  it('fails on an explicit --attachment that cannot be committed, naming the posted comment and the fix', async () => {
    const run = createProgram().parseAsync(
      [...global(), 'item', 'comment', 'ACME-7', '-m', 'proof', '--attachment', elsewhere],
      { from: 'user' },
    )
    await expect(run).rejects.toMatchObject({
      exitCode: 4,
      message: expect.stringMatching(
        new RegExp(`Comment ${commentId} was added to ACME-7, but attachment ${elsewhere} could not be attached[\\s\\S]*aictiq item comment-edit ACME-7 ${commentId}`),
      ),
    })
  })

  it('edits a comment, commits its uploads to it and reports the server\'s attachment warnings', async () => {
    await createProgram().parseAsync(
      [...global(), 'item', 'comment-edit', 'acme-7', commentId, '-m', link(linked), '--attachment', explicit],
      { from: 'user' },
    )
    const patch = instance.to(`/items/ACME-7/comments/${commentId}`)
    expect(patch).toHaveLength(1)
    expect(patch[0]!.method).toBe('PATCH')
    expect(patch[0]!.body).toEqual({ bodyMarkdown: link(linked) })
    expect(instance.to(`/attachments/${explicit}/commit`)[0]!.body).toEqual({ commentId })
    expect(instance.to(`/attachments/${linked}/commit`)[0]!.body).toEqual({ commentId })
    expect(stdout()).toContain(`Comment ${commentId} on ACME-7 updated.`)
    expect(stderr()).toContain('Warning: attachment x was not kept: storage is full')
  })
})

describe('aictiq attachment upload output', () => {
  const id = 'a1b2c3d4-0000-4000-8000-000000000030'
  const commentId = 'c0000000-0000-4000-8000-000000000031'
  let instance: FakeInstance
  let file: string
  beforeEach(async () => {
    instance = await new FakeInstance().start()
    instance.on((request) => {
      if (request.path === '/api/v1/orgs/acme/projects/ACME/attachments') {
        return { status: 200, body: { id, fileName: 'shot.png', contentType: 'image/png', sizeBytes: 4 } }
      }
      if (request.path === '/api/v1/orgs/acme/items/ACME-7/comments') return { status: 201, body: { id: commentId } }
      if (request.path.includes('/commit')) return { status: 200, body: {} }
      return undefined
    })
    file = join(mkdtempSync(join(tmpdir(), 'aictiq-upload-')), 'shot.png')
    writeFileSync(file, Buffer.from([137, 80, 78, 71]))
  })
  afterEach(async () => { vi.restoreAllMocks(); await instance.stop() })
  const global = () => ['--url', instance.url, '--token', 'aiq_secret', '--org', 'acme']
  const markdown = `![shot.png](/api/v1/orgs/acme/attachments/${id}/download)`

  it('keeps stdout to the id and Markdown and puts the pending note on stderr', async () => {
    const out = vi.spyOn(process.stdout, 'write').mockImplementation(() => true)
    const err = vi.spyOn(process.stderr, 'write').mockImplementation(() => true)
    await createProgram().parseAsync([...global(), 'attachment', 'upload', file, '--item', 'acme-7'], { from: 'user' })
    expect(out.mock.calls.map((call) => String(call[0])).join('')).toBe(`${id}  ${markdown}\n`)
    const note = err.mock.calls.map((call) => String(call[0])).join('')
    expect(note).toContain('deleted after about an hour')
    expect(note).toContain(`aictiq item comment ACME-7 --attachment ${id} -m '${markdown}'`)
  })

  it('keeps --json an array and prints no note', async () => {
    const out = vi.spyOn(process.stdout, 'write').mockImplementation(() => true)
    const err = vi.spyOn(process.stderr, 'write').mockImplementation(() => true)
    await createProgram().parseAsync([...global(), '--json', 'attachment', 'upload', file, '--item', 'ACME-7'], { from: 'user' })
    const parsed = JSON.parse(out.mock.calls.map((call) => String(call[0])).join('')) as unknown[]
    expect(parsed).toEqual([expect.objectContaining({ id, markdown })])
    expect(err).not.toHaveBeenCalled()
  })

  it('posts a comment with --comment, appending the Markdown and committing the upload to it', async () => {
    const out = vi.spyOn(process.stdout, 'write').mockImplementation(() => true)
    const err = vi.spyOn(process.stderr, 'write').mockImplementation(() => true)
    await createProgram().parseAsync(
      [...global(), 'attachment', 'upload', file, '--item', 'ACME-7', '--comment', '-m', 'Fixed, see:'],
      { from: 'user' },
    )
    expect(instance.to('/items/ACME-7/comments')[0]!.body).toEqual({ bodyMarkdown: `Fixed, see:\n\n${markdown}` })
    expect(instance.to(`/attachments/${id}/commit`)).toHaveLength(1)
    expect(instance.to(`/attachments/${id}/commit`)[0]!.body).toEqual({ commentId })
    expect(out.mock.calls.map((call) => String(call[0])).join('')).toContain(`Comment ${commentId} added to ACME-7.`)
    expect(err).not.toHaveBeenCalled()
  })

  it('refuses -m without --comment before uploading anything', async () => {
    const run = createProgram().parseAsync(
      [...global(), 'attachment', 'upload', file, '--item', 'ACME-7', '-m', 'text'],
      { from: 'user' },
    )
    await expect(run).rejects.toMatchObject({ exitCode: 2 })
    expect(instance.to('/projects/ACME/attachments')).toHaveLength(0)
  })
})
