import type { SprintTaskboard, TaskboardCell, TaskboardColumns } from '@/api/sprints'
import type { WorkItem } from '@/api/items'
import { ConflictError } from '@/utils/api'

/** The taskboard API repeats the same columns for every story row. Keep the heading
 * source in one place so an empty sprint still has a useful grid. */
export function taskboardColumns(board: SprintTaskboard | undefined): TaskboardCell[] {
  return board?.rows[0]?.cells ?? board?.unparentedTasks ?? []
}

/**
 * Produces the optimistic taskboard state for a drag. The server is still authoritative:
 * callers replace this with the refetched board after the move settles.
 */
export function moveTaskboardTask(
  board: SprintTaskboard,
  task: WorkItem,
  destination: { cellKey: string; stateId?: string },
): SprintTaskboard {
  const moveCells = (cells: TaskboardCell[]) => {
    const source = cells.find((cell) => cell.tasks.some((entry) => entry.id === task.id))
    if (!source) return cells
    return cells.map((cell) => {
      const withoutTask = cell.tasks.filter((entry) => entry.id !== task.id)
      const tasks =
        cell.key === destination.cellKey
          ? [...withoutTask, { ...task, stateId: destination.stateId ?? task.stateId }]
          : withoutTask
      const remainingHours = tasks.reduce((sum, entry) => sum + (entry.remainingHours ?? 0), 0)
      return {
        ...cell,
        tasks,
        remainingHours:
          source === cell || cell.key === destination.cellKey
            ? remainingHours
            : cell.remainingHours,
      }
    })
  }
  const rows = board.rows.map((row) => ({ ...row, cells: moveCells(row.cells) }))
  return { ...board, rows, unparentedTasks: moveCells(board.unparentedTasks) }
}

const COLUMNS_PREFIX = 'aictiq.taskboard.columns.'

/** Each person's choice of taskboard columns, kept in this browser. Storage can throw (a
 * private window, blocked site data); the default is then simply used. */
export function readTaskboardColumns(userId: string | undefined): TaskboardColumns {
  try {
    return localStorage.getItem(COLUMNS_PREFIX + (userId ?? '')) === 'board'
      ? 'board'
      : 'categories'
  } catch {
    return 'categories'
  }
}

export function writeTaskboardColumns(userId: string | undefined, columns: TaskboardColumns) {
  try {
    if (columns === 'categories') localStorage.removeItem(COLUMNS_PREFIX + (userId ?? ''))
    else localStorage.setItem(COLUMNS_PREFIX + (userId ?? ''), columns)
  } catch {
    // The choice still applies until the page is left.
  }
}

/** A drag whose task someone else changed meanwhile, and which the fresh version could not save either. */
export class TaskChangedError extends Error {
  constructor(readonly reason: unknown) {
    super('The task was changed by someone else.')
    this.name = 'TaskChangedError'
  }
}

/**
 * Moves a task with the version the board showed. A 409 with a newer version on the server
 * means someone saved the task first (during stand-up, often a moment ago): the drag still
 * says where it should go, so it is tried once more with the fresh version. A 409 with the
 * same version is a refusal (a transition the workflow does not allow, a full column) and is
 * thrown as it came. A retry that fails too throws {@link TaskChangedError}.
 */
export async function moveWithFreshVersion<T>(
  version: number,
  move: (version: number) => Promise<T>,
  latestVersion: () => Promise<number>,
): Promise<T> {
  try {
    return await move(version)
  } catch (error) {
    if (!(error instanceof ConflictError)) throw error
    const fresh = await latestVersion()
    if (fresh === version) throw error
    try {
      return await move(fresh)
    } catch (retryError) {
      throw new TaskChangedError(retryError)
    }
  }
}
