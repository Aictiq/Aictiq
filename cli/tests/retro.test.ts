import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { RetroActionView, RetroActionsView, RetroSummaryView } from '../src/api/views.js'
import { CliError, ExitCode } from '../src/errors.js'
import { createProgram } from '../src/program.js'
import { FakeInstance } from './runner/fake-instance.js'

const teamId = 'a0000000-0000-4000-8000-000000000001'
const sprintId = 'b0000000-0000-4000-8000-000000000001'
const retroId = 'c0000000-0000-4000-8000-000000000001'
const wentWell = 'd0000000-0000-4000-8000-000000000001'
const toImprove = 'd0000000-0000-4000-8000-000000000002'
const group = 'e0000000-0000-4000-8000-000000000001'

const ada = { id: 'user-ada', displayName: 'Ada Lovelace', avatarKey: null, isAgent: false }

/** As the API sends it, with the editor-only fields the CLI must not pass on. */
const card = (id: string, columnId: string, text: string, extra: object = {}) => ({
  id,
  columnId,
  groupId: null as string | null,
  text,
  author: null as typeof ada | null,
  mine: false,
  canEdit: false,
  votes: null as number | null,
  myVotes: 0,
  version: 0,
  ...extra,
})

const board = (overrides: object = {}) => ({
  id: retroId,
  projectKey: 'ACME',
  teamId,
  sprintId,
  sprintName: 'Sprint 7',
  sprintState: 'completed',
  phase: 'discuss',
  facilitator: ada,
  isAnonymous: true,
  hideCardsWhileWriting: true,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 0, totalsVisible: true },
  timer: null,
  serverNow: '2030-01-21T10:00:00Z',
  viewer: { canParticipate: true, isFacilitator: true, canHandOff: true, readOnlyReason: 'none' },
  columns: [
    {
      id: wentWell,
      name: 'Went well',
      position: 0,
      cardCount: 2,
      cards: [
        card('card-1', wentWell, 'Pairing helped', { groupId: group, votes: 2 }),
        card('card-2', wentWell, 'Fast reviews', { groupId: group, votes: 1 }),
      ],
    },
    {
      id: toImprove,
      name: 'To improve',
      position: 1,
      cardCount: 1,
      // The caller's own card: in an anonymous retro, `mine` and a version are all that say so.
      cards: [
        card('card-3', toImprove, 'Flaky CI\nagain', {
          votes: 4,
          mine: true,
          canEdit: false,
          version: 812,
        }),
      ],
    },
  ],
  groups: [
    { id: group, columnId: wentWell, title: 'Collaboration', votes: 3, myVotes: 1, version: 9 },
  ],
  ranking: [
    { groupId: null, cardId: 'card-3', votes: 4 },
    { groupId: group, cardId: null, votes: 3 },
  ],
  version: 14,
  createdAt: '2030-01-20T10:00:00Z',
  ...overrides,
})

const action = (key: string, title: string, stateCategory: RetroActionView['stateCategory']) =>
  ({
    id: `action-${key}`,
    itemId: `item-${key}`,
    itemKey: key,
    type: 'story',
    title,
    stateName: stateCategory === 'completed' ? 'Closed' : 'Active',
    stateCategory,
    assignee: stateCategory === 'completed' ? null : ada,
    dueDate: '2030-02-01',
    sprintId: null,
    cardId: 'card-3',
    groupId: null,
  }) satisfies RetroActionView

describe('aictiq retro', () => {
  let instance: FakeInstance
  let out: string[]
  let served: ReturnType<typeof board>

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
    vi.stubEnv('AICTIQ_CONFIG_HOME', mkdtempSync(join(tmpdir(), 'aictiq-retro-')))
    out = []
    served = board()
    vi.spyOn(process.stdout, 'write').mockImplementation((chunk) => {
      out.push(String(chunk))
      return true
    })
    instance
      .on((r) =>
        r.method === 'GET' && r.path === `/api/v1/orgs/acme/retros/${retroId}`
          ? { status: 200, body: served }
          : undefined,
      )
      .on((r) =>
        r.method === 'GET' && r.path === `/api/v1/orgs/acme/sprints/${sprintId}/retro`
          ? { status: 200, body: served }
          : undefined,
      )
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    vi.restoreAllMocks()
    await instance.stop()
  })

  it('retro view prints the columns, groups and ranking without naming anyone', async () => {
    await invoke(['retro', 'view', retroId])

    const text = out.join('')
    expect(text).toMatch(/Retro\s+Sprint 7 \(ACME\)/)
    expect(text).toMatch(/Phase\s+discuss/)
    expect(text).toContain('Went well (2 cards)')
    expect(text).toContain('  Collaboration (3 votes)\n    - Pairing helped (2 votes)')
    expect(text).toContain('  - Flaky CI\n    again (4 votes)')
    expect(text).toContain('Ranking\n  1. Flaky CI again (4 votes)\n  2. Collaboration (3 votes)')
    // The facilitator is named; no card is.
    expect(text).not.toMatch(/votes\) - /)
  })

  it('retro view names an author only when the server sends one', async () => {
    served = board({
      isAnonymous: false,
      phase: 'group',
      ranking: null,
      groups: [],
      columns: [
        {
          id: wentWell,
          name: 'Went well',
          position: 0,
          cardCount: 1,
          cards: [card('card-1', wentWell, 'Pairing helped', { author: ada })],
        },
      ],
    })

    await invoke(['retro', 'view', retroId])

    const text = out.join('')
    expect(text).toContain('Went well (1 card)\n  - Pairing helped - Ada Lovelace')
    expect(text).not.toContain('Ranking')
  })

  it('retro view says how many cards are not shown while they are hidden', async () => {
    served = board({
      phase: 'write',
      ranking: null,
      groups: [],
      columns: [{ id: wentWell, name: 'Went well', position: 0, cardCount: 3, cards: [] }],
    })

    await invoke(['retro', 'view', retroId])

    expect(out.join('')).toContain('Went well (3 cards, 3 not shown yet)')
  })

  it('retro view --json leaves out what marks the caller own cards', async () => {
    await invoke(['--json', 'retro', 'view', retroId])

    const printed = JSON.parse(out.join(''))
    const own = printed.columns[1].cards[0]
    expect(own).toEqual({
      id: 'card-3',
      columnId: toImprove,
      groupId: null,
      text: 'Flaky CI\nagain',
      author: null,
      votes: 4,
    })
    expect(out.join('')).not.toContain('"mine"')
    expect(out.join('')).not.toContain('812')
    expect(printed.ranking).toHaveLength(2)
  })

  it('retro view --sprint reads the sprint retro, and says so when it has none', async () => {
    await invoke(['retro', 'view', '--sprint', sprintId])
    expect(instance.to(`/sprints/${sprintId}/retro`)).toHaveLength(1)
    expect(out.join('')).toContain('Sprint 7 (ACME)')

    const none = 'b0000000-0000-4000-8000-000000000009'
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/sprints/${none}/retro`
        ? { status: 404, body: { title: 'Not found', status: 404 } }
        : undefined,
    )
    const missing = await fail(['retro', 'view', '--sprint', none])
    expect(missing.exitCode).toBe(ExitCode.NotFound)
    expect(missing.message).toContain('has no retro')
  })

  it.each([[[]], [[retroId, '--sprint', sprintId]], [['not-an-id']]])(
    'retro view %j is refused before calling the API',
    async (args) => {
      const failure = await fail(['retro', 'view', ...args])
      expect(failure.exitCode).toBe(ExitCode.Validation)
      expect(instance.requests).toHaveLength(0)
    },
  )

  it('retro actions lists the actions and what the previous retro left open', async () => {
    const view: RetroActionsView = {
      actions: [
        action('ACME-41', 'Fix the flaky test', 'active'),
        action('ACME-42', 'Pair on spikes', 'completed'),
      ],
      previousRetro: {
        id: 'c0000000-0000-4000-8000-000000000000',
        sprintId,
        sprintName: 'Sprint 6',
      },
      previous: [action('ACME-30', 'Write a runbook', 'active')],
    }
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/retros/${retroId}/actions`
        ? { status: 200, body: view }
        : undefined,
    )

    await invoke(['retro', 'actions', retroId])
    const all = out.join('')
    expect(all).toMatch(/ACME-41\s+Active\s+Ada Lovelace\s+2030-02-01\s+Fix the flaky test/)
    expect(all).toMatch(/ACME-42\s+Closed/)
    expect(all).toContain('Still open from Sprint 6:')
    expect(all).toContain('ACME-30')

    out.length = 0
    await invoke(['--json', 'retro', 'actions', retroId, '--open'])
    const open = JSON.parse(out.join('')) as RetroActionsView
    expect(open.actions.map((a) => a.itemKey)).toEqual(['ACME-41'])
    expect(open.previous.map((a) => a.itemKey)).toEqual(['ACME-30'])
  })

  it('retro list shows a team retros with their open actions', async () => {
    const retros: RetroSummaryView[] = [
      {
        id: retroId,
        sprintId,
        sprintName: 'Sprint 7',
        sprintStartsOn: '2030-01-07',
        sprintEndsOn: '2030-01-21',
        phase: 'done',
        facilitator: ada,
        cardCount: 12,
        actionCount: 3,
        openActionCount: 1,
      },
    ]
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/teams/${teamId}/retros`
        ? { status: 200, body: retros }
        : undefined,
    )

    await invoke(['retro', 'list', '-t', teamId])

    expect(out.join('')).toMatch(
      new RegExp(`${retroId}\\s+Sprint 7\\s+done\\s+12\\s+1/3\\s+Ada Lovelace`),
    )
  })
})
