import { mkdtempSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { SprintReportView, SprintView, WorkItemView } from '../src/api/views.js'
import { CliError, ExitCode } from '../src/errors.js'
import { createProgram } from '../src/program.js'
import { FakeInstance } from './runner/fake-instance.js'

const teamId = 'a0000000-0000-4000-8000-000000000001'
const active = 'b0000000-0000-4000-8000-000000000001'
const later = 'b0000000-0000-4000-8000-000000000002'
const sooner = 'b0000000-0000-4000-8000-000000000003'

const sprint = (id: string, state: SprintView['state'], startsOn: string, name = 'Sprint') =>
  ({
    id,
    teamId,
    name,
    goal: '',
    startsOn,
    endsOn: startsOn,
    state,
    autoCreateNext: false,
    daysLeft: 0,
    progress: {
      totalItems: 0,
      completedItems: 0,
      pointsTotal: 0,
      pointsDone: 0,
      remainingHours: 0,
    },
    version: 1,
  }) satisfies SprintView

const sprints = [
  sprint(later, 'planned', '2030-02-04', 'Sprint 9'),
  sprint(sooner, 'planned', '2030-01-21', 'Sprint 8'),
  sprint(active, 'active', '2030-01-07', 'Sprint 7'),
]

const item = { key: 'ACME-7', teamId, version: 5 } as unknown as WorkItemView

describe('aictiq sprint management and item move --sprint', () => {
  let instance: FakeInstance
  let out: string[]
  let teamSprints: SprintView[]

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
    vi.stubEnv('AICTIQ_CONFIG_HOME', mkdtempSync(join(tmpdir(), 'aictiq-sprint-')))
    out = []
    teamSprints = sprints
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
        r.method === 'GET' && r.path === `/api/v1/orgs/acme/teams/${teamId}/sprints`
          ? { status: 200, body: teamSprints }
          : undefined,
      )
      .on((r) =>
        r.method === 'POST' && r.path === '/api/v1/orgs/acme/items/ACME-7/move'
          ? { status: 200, body: { ...item, version: 6 } }
          : undefined,
      )
  })

  afterEach(async () => {
    vi.unstubAllEnvs()
    vi.restoreAllMocks()
    await instance.stop()
  })

  it('sprint create posts the dates as given to the team', async () => {
    instance.on((r) =>
      r.method === 'POST' && r.path === `/api/v1/orgs/acme/teams/${teamId}/sprints`
        ? { status: 201, body: sprint(later, 'planned', '2030-02-04', 'Sprint 9') }
        : undefined,
    )

    await invoke([
      'sprint',
      'create',
      '-t',
      teamId,
      '-n',
      'Sprint 9',
      '--starts',
      '2030-02-04',
      '--ends',
      '2030-02-18',
      '--goal',
      'Ship',
      '--auto-next',
    ])

    expect(instance.to('/sprints')[0]?.body).toEqual({
      name: 'Sprint 9',
      goal: 'Ship',
      startsOn: '2030-02-04',
      endsOn: '2030-02-18',
      autoCreateNext: true,
    })
    expect(out.join('')).toContain(`Sprint "Sprint 9" planned: ${later}`)
  })

  it('sprint create refuses a malformed date before calling the API', async () => {
    const failure = await fail([
      'sprint',
      'create',
      '-t',
      teamId,
      '-n',
      'X',
      '--starts',
      '04.02.2030',
      '--ends',
      '2030-02-18',
    ])
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('--starts')
    expect(instance.requests).toHaveLength(0)
  })

  it('sprint start posts to the start route', async () => {
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/sprints/${sooner}/start`
        ? { status: 200, body: sprint(sooner, 'active', '2030-01-21', 'Sprint 8') }
        : undefined,
    )

    await invoke(['sprint', 'start', sooner])

    expect(instance.to('/start')).toHaveLength(1)
    expect(out.join('')).toContain('Sprint "Sprint 8" started.')
  })

  it.each([
    [[], { moveUnfinishedTo: null }],
    [['--to', 'next'], { moveUnfinishedTo: null, moveUnfinishedToNextSprint: true }],
    [['--to', 'Backlog'], { moveUnfinishedTo: null, moveUnfinishedToBacklog: true }],
    [['--to', later], { moveUnfinishedTo: later }],
  ])('sprint complete %j sends the carry-over choice', async (args, body) => {
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/sprints/${active}/complete`
        ? {
            status: 200,
            body: {
              ...sprint(active, 'completed', '2030-01-07', 'Sprint 7'),
              outcome: { completedItems: 3, carriedOverItems: 2 },
            },
          }
        : undefined,
    )

    await invoke(['sprint', 'complete', active, ...args])

    expect(instance.to('/complete')[0]?.body).toEqual(body)
    expect(out.join('')).toContain('Sprint "Sprint 7" completed: 3 done, 2 carried over.')
  })

  it.each([
    [[], { pullBackCarriedOver: false }],
    [['--pull-back'], { pullBackCarriedOver: true }],
  ])('sprint reopen %j sends whether to pull carried-over work back', async (args, body) => {
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/sprints/${active}/reopen`
        ? {
            status: 200,
            body: {
              ...sprint(active, 'active', '2030-01-07', 'Sprint 7'),
              progress: {
                ...sprint(active, 'active', '2030-01-07').progress,
                totalItems: 5,
                completedItems: 3,
              },
            },
          }
        : undefined,
    )

    await invoke(['sprint', 'reopen', active, ...args])

    expect(instance.to('/reopen')[0]?.body).toEqual(body)
    expect(out.join('')).toContain('Sprint "Sprint 7" reopened: 3/5 items done.')
  })

  it('sprint complete refuses an unknown target', async () => {
    const failure = await fail(['sprint', 'complete', active, '--to', 'later'])
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('next, backlog or a sprint id')
    expect(instance.to('/complete')).toHaveLength(0)
  })

  it('sprint report prints the totals and each item outcome', async () => {
    const report: SprintReportView = {
      sprintId: active,
      state: 'completed',
      outcome: {
        committedItems: 2,
        committedPoints: 5,
        completedItems: 1,
        completedPoints: 3,
        carriedOverItems: 1,
        carriedOverPoints: 2,
      },
      addedAfterStartItems: 1,
      addedAfterStartPoints: 1,
      removedAfterStartItems: 0,
      removedAfterStartPoints: 0,
      cancelledItems: 0,
      items: [
        {
          id: 'i1',
          key: 'ACME-1',
          title: 'Done one',
          type: 'story',
          points: 3,
          stateCategory: 'completed',
          outcome: 'completed',
          addedAfterStart: false,
          nowInSprintId: active,
        },
        {
          id: 'i2',
          key: 'ACME-2',
          title: 'Rolled over',
          type: 'bug',
          points: 2,
          stateCategory: 'active',
          outcome: 'carriedOver',
          addedAfterStart: true,
          nowInSprintId: sooner,
        },
      ],
    }
    instance.on((r) =>
      r.path === `/api/v1/orgs/acme/sprints/${active}/report`
        ? { status: 200, body: report }
        : undefined,
    )

    await invoke(['sprint', 'report', active])

    const text = out.join('')
    expect(text).toMatch(/Committed\s+2 items, 5 points/)
    expect(text).toMatch(/Carried over\s+1 items, 2 points/)
    expect(text).toMatch(/carriedOver \(added\)\s+ACME-2\s+2\s+Rolled over/)
  })

  it.each([
    ['current', { version: 5, sprintId: active }],
    ['next', { version: 5, sprintId: sooner }],
    ['backlog', { version: 5, removeSprint: true }],
    ['none', { version: 5, removeSprint: true }],
    [later, { version: 5, sprintId: later }],
  ])('item move --sprint %s resolves against the item team', async (value, body) => {
    await invoke(['item', 'move', 'ACME-7', '--sprint', value])

    expect(instance.to('/items/ACME-7/move')[0]?.body).toEqual(body)
  })

  it('item move --sprint next fails without moving when the team has no planned sprint', async () => {
    teamSprints = [sprint(active, 'active', '2030-01-07')]

    const failure = await fail(['item', 'move', 'ACME-7', '--sprint', 'next'])
    expect(failure.exitCode).toBe(ExitCode.Validation)
    expect(failure.message).toContain('no planned sprint')
    expect(instance.to('/move')).toHaveLength(0)
  })

  it('item move --sprint refuses an item without a team and a word it does not know', async () => {
    instance.on((r) =>
      r.path === '/api/v1/orgs/acme/items/ACME-8'
        ? { status: 200, body: { ...item, key: 'ACME-8', teamId: null } }
        : undefined,
    )

    const noTeam = await fail(['item', 'move', 'ACME-8', '--sprint', 'current'])
    expect(noTeam.exitCode).toBe(ExitCode.Validation)
    expect(noTeam.message).toContain('no team')
    const unknown = await fail(['item', 'move', 'ACME-7', '--sprint', 'later'])
    expect(unknown.exitCode).toBe(ExitCode.Validation)
    expect(unknown.message).toContain('current, next, backlog or a sprint id')
    expect(instance.to('/move')).toHaveLength(0)
  })
})
