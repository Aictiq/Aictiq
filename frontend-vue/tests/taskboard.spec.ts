import { describe, expect, it, vi } from 'vitest'

import {
  moveTaskboardTask,
  moveWithFreshVersion,
  readTaskboardColumns,
  TaskChangedError,
  taskboardColumns,
  writeTaskboardColumns,
} from '@/lib/taskboard'
import type { SprintTaskboard } from '@/api/sprints'
import type { WorkItem } from '@/api/items'
import { ConflictError } from '@/utils/api'

const task = (id: string, stateId = 'todo'): WorkItem => ({
  id,
  key: `WEB-${id}`,
  type: 'task',
  title: id,
  stateId,
  descriptionMarkdown: '',
  descriptionHtml: '',
  stateCategory: 'active',
  priority: 'none',
  assigneeId: null,
  teamId: 'team',
  sprintId: 'sprint',
  parentId: 'story',
  points: null,
  estimateHours: 3,
  remainingHours: 3,
  completedHours: 0,
  dueDate: null,
  claimedBy: null,
  claimedAt: null,
  claimHeartbeatAt: null,
  version: 1,
  labels: [],
  updatedAt: '',
  isWatching: false,
  watcherCount: 0,
  rollup: {
    totalCount: 0,
    completedCount: 0,
    pointsTotal: 0,
    pointsCompleted: 0,
    remainingHours: 0,
  },
})
const board = (): SprintTaskboard => ({
  sprintId: 'sprint',
  rows: [
    {
      parentKey: 'WEB-1',
      name: 'Story',
      remainingHours: 3,
      cells: [
        { key: 'todo', name: 'To do', category: 'proposed', remainingHours: 3, tasks: [task('2')] },
        { key: 'doing', name: 'Doing', category: 'active', remainingHours: 0, tasks: [] },
      ],
    },
  ],
  unparentedTasks: [],
})

describe('taskboard transforms', () => {
  it('uses the first row as the shared column definition', () =>
    expect(taskboardColumns(board()).map((cell) => cell.name)).toEqual(['To do', 'Doing']))
  it('moves a task between cells without mutating the rollback source', () => {
    const source = board()
    const next = moveTaskboardTask(source, source.rows[0]!.cells[0]!.tasks[0]!, {
      cellKey: 'doing',
      stateId: 'state-doing',
    })
    expect(source.rows[0]!.cells[0]!.tasks).toHaveLength(1)
    expect(next.rows[0]!.cells[0]!.tasks).toHaveLength(0)
    expect(next.rows[0]!.cells[1]!.tasks[0]!.stateId).toBe('state-doing')
  })
})

describe('taskboard columns preference', () => {
  it('defaults to categories and remembers board columns per user', () => {
    localStorage.clear()
    expect(readTaskboardColumns('ana')).toBe('categories')
    writeTaskboardColumns('ana', 'board')
    expect(readTaskboardColumns('ana')).toBe('board')
    expect(readTaskboardColumns('marko')).toBe('categories')
    writeTaskboardColumns('ana', 'categories')
    expect(readTaskboardColumns('ana')).toBe('categories')
  })
  it('keeps the task state on a drop by board column, which the server resolves', () => {
    const source = board()
    const next = moveTaskboardTask(source, source.rows[0]!.cells[0]!.tasks[0]!, {
      cellKey: 'doing',
    })
    expect(next.rows[0]!.cells[1]!.tasks[0]!.stateId).toBe('todo')
    expect(next.rows[0]!.cells[1]!.remainingHours).toBe(3)
  })
})

describe('moveWithFreshVersion', () => {
  const conflict = () =>
    new ConflictError(409, 'Conflict', { detail: 'The item was modified by someone else.' })

  it('moves with the version the board showed when nobody saved first', async () => {
    const move = vi.fn(async (version: number) => version)
    const latest = vi.fn(async () => 9)

    await expect(moveWithFreshVersion(3, move, latest)).resolves.toBe(3)
    expect(move).toHaveBeenCalledTimes(1)
    expect(latest).not.toHaveBeenCalled()
  })

  it('retries once with the fresh version when someone saved the task first', async () => {
    const move = vi.fn(async (version: number) => {
      if (version === 3) throw conflict()
      return version
    })

    await expect(moveWithFreshVersion(3, move, async () => 4)).resolves.toBe(4)
    expect(move.mock.calls).toEqual([[3], [4]])
  })

  it('does not retry a refusal: same version, so not a stale board', async () => {
    const refusal = conflict()
    const move = vi.fn(async () => {
      throw refusal
    })

    await expect(moveWithFreshVersion(3, move, async () => 3)).rejects.toBe(refusal)
    expect(move).toHaveBeenCalledTimes(1)
  })

  it('says the task changed when the fresh version fails too', async () => {
    const move = vi.fn(async () => {
      throw conflict()
    })

    const error = await moveWithFreshVersion(3, move, async () => 4).catch((reason) => reason)
    expect(error).toBeInstanceOf(TaskChangedError)
    expect(move).toHaveBeenCalledTimes(2)
  })

  it('leaves other failures alone', async () => {
    const offline = new Error('offline')
    const latest = vi.fn(async () => 4)

    await expect(moveWithFreshVersion(3, async () => Promise.reject(offline), latest)).rejects.toBe(
      offline,
    )
    expect(latest).not.toHaveBeenCalled()
  })
})
