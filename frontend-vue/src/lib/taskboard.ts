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

/** The problem type of "someone saved first"; a full column answers 409 with its own type. */
export const conflictProblemType = 'https://aictiq.com/problems/conflict'

const isVersionConflict = (error: unknown) =>
  error instanceof ConflictError && error.problem?.type === conflictProblemType

/** Where a task stands, as far as a drag can tell: its state and the board column showing it. */
type TaskPlace = Pick<WorkItem, 'version' | 'stateId' | 'boardColumnId'>

/**
 * Moves a task with the version the board showed. A version conflict with a newer version on
 * the server means someone saved the task first (during stand-up, often a moment ago). When
 * the task is still where the drag picked it up (they changed its hours or assignee), the drag
 * still says where it should go, so it is tried once more with the fresh version. When it has
 * moved, the drag would undo their move: that is a {@link TaskChangedError}, not a retry.
 *
 * A full column (its own problem type), a refusal with an unchanged version and any other
 * failure are thrown as they came. On the retry, only another version conflict becomes a
 * {@link TaskChangedError}; anything else is thrown as itself.
 */
export async function moveWithFreshVersion<T>(
  from: TaskPlace,
  move: (version: number) => Promise<T>,
  latest: () => Promise<TaskPlace>,
): Promise<T> {
  try {
    return await move(from.version)
  } catch (error) {
    if (!isVersionConflict(error)) throw error
    const fresh = await latest()
    if (fresh.version === from.version) throw error
    if (
      fresh.stateId !== from.stateId ||
      (fresh.boardColumnId ?? null) !== (from.boardColumnId ?? null)
    )
      throw new TaskChangedError(error)
    try {
      return await move(fresh.version)
    } catch (retryError) {
      if (isVersionConflict(retryError)) throw new TaskChangedError(retryError)
      throw retryError
    }
  }
}
