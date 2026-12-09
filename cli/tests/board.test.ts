import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { BoardColumnView, WorkItemView } from '../src/api/views.js'
import { columnOf } from '../src/commands/board.js'
import { CliError, ExitCode } from '../src/errors.js'
import { createProgram } from '../src/program.js'
import { FakeInstance } from './runner/fake-instance.js'

const teamId = 'a0000000-0000-4000-8000-000000000001'
const newState = 'b0000000-0000-4000-8000-000000000001'
const reviewState = 'b0000000-0000-4000-8000-000000000002'
const todo = 'c0000000-0000-4000-8000-000000000001'
const devReview = 'c0000000-0000-4000-8000-000000000002'
const testing = 'c0000000-0000-4000-8000-000000000003'

const column = (
  id: string,
  name: string,
  stateIds: string[],
  extra: Partial<BoardColumnView> = {},
) =>
  ({
    id,
    name,
    stateIds,
    generalState: 'doing',
    wipLimit: null,
    count: 0,
    wipExceeded: false,
    cards: [],
    ...extra,
  }) satisfies BoardColumnView

const columns = [
  column(todo, 'To do', [newState], { generalState: 'new', count: 4 }),
  column(devReview, 'Developer review', [reviewState], { wipLimit: 3, count: 1 }),
  column(testing, 'In testing', [reviewState], { count: 0 }),
]

const item = {
  id: 'd0000000-0000-4000-8000-000000000001',
  key: 'ACME-7',
  type: 'story',
  title: 'Card',
  stateId: reviewState,
  boardColumnId: devReview,
  teamId,
  version: 5,
} as unknown as WorkItemView

const workflows = [
  {
    id: 'e0000000-0000-4000-8000-000000000001',
    name: 'Default',
    isDefault: true,
    version: 1,
    states: [
      {
        id: newState,
        name: 'New',
        category: 'proposed',
        position: 0,
        color: null,
        isInitial: true,
      },
      {
        id: reviewState,
        name: 'In Review',
        category: 'active',
        position: 1,
        color: null,
        isInitial: false,
      },
    ],
    transitions: [],
  },
]

describe('aictiq board and item move --column', () => {
  let instance: FakeInstance
  let out: string[]

  const invoke = (args: string[]) =>
    createProgram().parseAsync(
      ['--url', instance.url, '--token', 'aiq_secret', '--org', 'acme', ...args],
      { from: 'user' },
    )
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
    vi.stubEnv('AICTIQ_CONFIG_HOME', mkdtempSync(join(tmpdir(), 'aictiq-board-')))
    out = []
    vi.spyOn(process.stdout, 'write').mockImplementation((chunk) => {
      out.push(String(chunk))
      return true
    })
    instance
      .on((r) =>
        r.method === 'GET' && r.path === '/api/v1/orgs/acme/items/ACME-7'
          ? { status: 200, body: item }
          : undefined,
      )
      .on((r) =>
        r.path === `/api/v1/orgs/acme/teams/${teamId}/board`
          ? { status: 200, body: { id: 'f0', teamId, columns, version: 1 } }
          : undefined,
      )
      .on((r) =>
        r.path === '/api/v1/orgs/acme/projects/ACME/workflows'
          ? { status: 200, body: workflows }
          : undefined,
      )
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    vi.restoreAllMocks()
    await instance.stop()
  })

  it('board view lists columns with the states they show and marks the item', async () => {
    await invoke(['board', 'view', 'acme-7'])

    expect(instance.to(`/teams/${teamId}/board`)[0]?.query).toEqual({ take: '0' })
    const lines = out.join('').split('\n')
    expect(lines[0]).toMatch(/^\s+COLUMN\s+STATES\s+WIP\s+CARDS$/)
    expect(lines[1]).toMatch(/^\s+To do\s+New\s+4$/)
    expect(lines[2]).toMatch(/^\*\s+Developer review\s+In Review\s+3\s+1$/)
    expect(lines[3]).toMatch(/^\s+In testing\s+In Review\s+0$/)
    expect(out.join('')).toContain('ACME-7 is in "Developer review"')
  })

  it('board view --json gives column names, states and the current column', async () => {
    await invoke(['--json', 'board', 'view', 'ACME-7'])

    const parsed = JSON.parse(out.join('')) as {
      item: { key: string; column: string }
      columns: { name: string; states: { name: string }[] }[]
    }
    expect(parsed.item).toEqual({ key: 'ACME-7', column: 'Developer review' })
    expect(parsed.columns.map((c) => [c.name, c.states.map((s) => s.name)])).toEqual([
      ['To do', ['New']],
      ['Developer review', ['In Review']],
      ['In testing', ['In Review']],
    ])
  })

  it('board view refuses an item without a team', async () => {
    instance.on((r) =>
      r.path === '/api/v1/orgs/acme/items/ACME-8'
        ? { status: 200, body: { ...item, key: 'ACME-8', teamId: null } }
        : undefined,
    )

    const failure = await fail(['board', 'view', 'ACME-8'])
    expect(failure).toBeInstanceOf(CliError)
    expect(failure.exitCode).toBe(ExitCode.NotFound)
    expect(instance.to('/board')).toHaveLength(0)
  })

  it('columnOf keeps a dropped column only while it still shows the state', () => {
    expect(columnOf({ stateId: reviewState, boardColumnId: testing }, columns)?.name).toBe(
      'In testing',
    )
    expect(columnOf({ stateId: reviewState, boardColumnId: null }, columns)?.name).toBe(
      'Developer review',
    )
    expect(columnOf({ stateId: newState, boardColumnId: testing }, columns)?.name).toBe('To do')
    expect(columnOf({ stateId: 'unknown', boardColumnId: null }, columns)).toBeUndefined()
  })

  it('item move --column posts the column name to board-move with the item version', async () => {
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/board-move'
        ? { status: 200, body: { ...item, boardColumnId: testing, version: 6 } }
        : undefined,
    )

    await invoke(['item', 'move', 'acme-7', '--column', ' In testing '])

    expect(instance.to('/board-move')[0]?.body).toEqual({
      column: 'In testing',
      toStateId: null,
      afterKey: null,
      version: 5,
      force: false,
    })
    expect(instance.to('/transition')).toHaveLength(0)
    expect(out.join('')).toContain('ACME-7 moved to column "In testing" (version 6).')
  })

  it('item move --column then ranks with the version the column move returned', async () => {
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/board-move'
        ? { status: 200, body: { ...item, version: 6 } }
        : undefined,
    )
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/move'
        ? { status: 200, body: { ...item, version: 7 } }
        : undefined,
    )

    await invoke(['item', 'move', 'ACME-7', '--column', 'To do', '--force', '--sprint', 'none'])

    expect(instance.to('/board-move')[0]?.body).toMatchObject({ column: 'To do', force: true })
    expect(instance.to('/items/ACME-7/move')[0]?.body).toEqual({ version: 6, removeSprint: true })
  })

  it('item move --column explains an unknown or ambiguous column and points at board view', async () => {
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/board-move'
        ? {
            status: 400,
            body: {
              title: 'One or more validation errors occurred.',
              status: 400,
              errors: {
                column: ["column 'Twin' is ambiguous; column names must be unique to move by name"],
              },
            },
          }
        : undefined,
    )

    const failure = await fail(['item', 'move', 'ACME-7', '--column', 'Twin'])
    expect(failure).toBeInstanceOf(CliError)
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('ambiguous')
    expect(failure.message).toContain('aictiq board view ACME-7')
  })

  it('item move --column reports a full column as exit 2, not a retryable conflict', async () => {
    instance.on((r) =>
      r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/board-move'
        ? {
            status: 409,
            body: {
              type: 'https://aictiq.com/problems/wip-limit',
              title: 'Conflict',
              status: 409,
              detail: 'The destination column has reached its WIP limit.',
            },
          }
        : undefined,
    )

    const failure = await fail(['item', 'move', 'ACME-7', '--column', 'Developer review'])
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('WIP limit')
    expect(failure.message).toContain('--force')
  })

  it('item move refuses --column with --state, an empty column, or --force alone', async () => {
    for (const args of [
      ['--column', 'To do', '--state', 'New'],
      ['--column', '  '],
      ['--state', 'New', '--force'],
    ]) {
      const failure = await fail(['item', 'move', 'ACME-7', ...args])
      expect(failure).toBeInstanceOf(CliError)
      expect(failure.exitCode).toBe(ExitCode.Validation)
    }
    expect(instance.to('/board-move')).toHaveLength(0)
    expect(instance.to('/transition')).toHaveLength(0)
  })
})
