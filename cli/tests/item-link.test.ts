import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { CliError, ExitCode } from '../src/errors.js'
import { createProgram } from '../src/program.js'
import { FakeInstance } from './runner/fake-instance.js'

describe('aictiq item link', () => {
  let instance: FakeInstance
  let out: string[]
  const invoke = (args: string[]) =>
    createProgram().parseAsync(['--token', 'aiq_secret', '--org', 'acme', ...args], {
      from: 'user',
    })
  const fail = async (args: string[]): Promise<CliError> => {
    try {
      await invoke(args)
    } catch (error) {
      return error as CliError
    }
    throw new Error('expected the command to fail')
  }

  beforeEach(async () => {
    instance = await new FakeInstance().start()
    vi.stubEnv('AICTIQ_CONFIG_HOME', mkdtempSync(join(tmpdir(), 'aictiq-link-')))
    out = []
    vi.spyOn(process.stdout, 'write').mockImplementation((chunk) => {
      out.push(String(chunk))
      return true
    })
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/links'
        ? { status: 201, body: { id: 'l1', url: (r.body as { url: string }).url } }
        : undefined,
    )
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    vi.restoreAllMocks()
    await instance.stop()
  })

  it('links the URL given as an argument, after the instance --url', async () => {
    await invoke(['--url', instance.url, 'item', 'link', 'acme-7', 'https://example.com/spec'])
    expect(instance.to('/items/ACME-7/links')[0]?.body).toEqual({ url: 'https://example.com/spec' })
    expect(out.join('')).toContain('Linked https://example.com/spec to ACME-7.')
  })

  it('still takes --pr', async () => {
    await invoke([
      '--url',
      instance.url,
      'item',
      'link',
      'ACME-7',
      '--pr',
      'https://github.com/o/r/pull/7',
    ])
    expect(instance.to('/items/ACME-7/links')[0]?.body).toEqual({
      url: 'https://github.com/o/r/pull/7',
    })
  })

  it('refuses a link passed as --url before reaching any server', async () => {
    // The root takes --url as the instance address, so the "link" here would be where the
    // token goes. The command must stop before it builds a client.
    const failure = await fail(['item', 'link', 'ACME-7', '--url', instance.url])
    expect(failure).toBeInstanceOf(CliError)
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('aictiq item link <key> <url>')
    expect(instance.requests).toHaveLength(0)
  })

  it('refuses two different links', async () => {
    const failure = await fail([
      '--url',
      instance.url,
      'item',
      'link',
      'ACME-7',
      'https://example.com/a',
      '--pr',
      'https://example.com/b',
    ])
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(instance.requests).toHaveLength(0)
  })
})
