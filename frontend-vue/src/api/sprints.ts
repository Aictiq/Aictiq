import { apiFetch } from '@/utils/api'
import type { WorkItem } from '@/api/items'

export type SprintState = 'planned' | 'active' | 'completed'

export interface SprintProgress {
  totalItems: number
  completedItems: number
  pointsTotal: number
  pointsDone: number
  remainingHours: number
}

export interface Sprint {
  id: string
  teamId: string
  name: string
  goal: string
  startsOn: string
  endsOn: string
  state: SprintState
  autoCreateNext: boolean
  daysLeft: number
  progress: SprintProgress
  version: number
  /** Fixed at start (committed) and completion (completed, carried over); null before. */
  outcome: SprintOutcome | null
}

export interface SprintOutcome {
  committedItems: number | null
  committedPoints: number | null
  completedItems: number | null
  completedPoints: number | null
  carriedOverItems: number | null
  carriedOverPoints: number | null
}

export type SprintItemOutcome =
  'completed' | 'carriedOver' | 'cancelled' | 'removedMidSprint' | 'open'

export interface SprintReportItem {
  id: string
  key: string
  title: string
  type: string
  points: number | null
  stateCategory: string
  outcome: SprintItemOutcome
  addedAfterStart: boolean
  nowInSprintId: string | null
}

export interface SprintReport {
  sprintId: string
  state: SprintState
  outcome: SprintOutcome
  addedAfterStartItems: number
  addedAfterStartPoints: number
  removedAfterStartItems: number
  removedAfterStartPoints: number
  cancelledItems: number
  items: SprintReportItem[]
}

export interface CompleteSprint {
  moveUnfinishedTo?: string
  moveUnfinishedToBacklog?: boolean
  /** The team's next planned sprint, created when there is none. */
  moveUnfinishedToNextSprint?: boolean
}

export interface SprintCapacityMember {
  userId: string
  displayName: string
  isAgent: boolean
  hoursPerDay: number
  daysOff: number
  workingDays: number
  capacityHours: number
  assignedRemainingHours: number
  utilizationPercent: number
}

export interface TaskboardCell {
  key: string
  name: string
  category: string | null
  remainingHours: number
  tasks: WorkItem[]
  /** The team board column the cell shows, when the taskboard is grouped by board columns. */
  columnId?: string | null
}

/** Columns by state category (Proposed, Active, Completed), or the team board's own columns. */
export type TaskboardColumns = 'categories' | 'board'

export interface TaskboardRow {
  parentKey: string | null
  name: string
  remainingHours: number
  cells: TaskboardCell[]
  /** The story or bug of the row, so its state can be changed on the taskboard. */
  parent?: WorkItem | null
}

export interface SprintTaskboard {
  sprintId: string
  rows: TaskboardRow[]
  unparentedTasks: TaskboardCell[]
}

export interface CreateSprint {
  name: string
  goal?: string
  startsOn: string
  endsOn: string
  autoCreateNext?: boolean
}

export interface UpdateSprint {
  name?: string
  goal?: string
  startsOn?: string
  endsOn?: string
  autoCreateNext?: boolean
  version: number
}

export interface SprintCapacity {
  sprintId: string
  workingDays: number
  members: SprintCapacityMember[]
  capacityHours: number
  assignedRemainingHours: number
  utilizationPercent: number
}

export interface TeamVelocity {
  sprints: {
    sprintId: string
    sprintName: string
    startsOn: string
    endsOn: string
    committedPoints: number
    completedPoints: number
  }[]
  averageVelocity: number
  rollingAverageVelocity: number
  forecast: {
    sprintId: string
    sprintName: string
    scopePoints: number
    velocity: number
    differencePoints: number
  } | null
}

const teamBase = (slug: string, teamId: string) => `/orgs/${slug}/teams/${teamId}`

export const listSprints = (slug: string, teamId: string) =>
  apiFetch<Sprint[]>(`${teamBase(slug, teamId)}/sprints`)

export const createSprint = (slug: string, teamId: string, body: CreateSprint) =>
  apiFetch<Sprint>(`${teamBase(slug, teamId)}/sprints`, { method: 'POST', body })

export const updateSprint = (slug: string, sprintId: string, body: UpdateSprint) =>
  apiFetch<Sprint>(`/orgs/${slug}/sprints/${sprintId}`, { method: 'PATCH', body })

/** Without dates the sprint keeps its planned ones; endsOn is exclusive, as everywhere. */
export const startSprint = (
  slug: string,
  sprintId: string,
  dates?: { startsOn: string; endsOn: string },
) =>
  apiFetch<Sprint>(`/orgs/${slug}/sprints/${sprintId}/start`, {
    method: 'POST',
    ...(dates ? { body: dates } : {}),
  })

export const completeSprint = (slug: string, sprintId: string, body: CompleteSprint) =>
  apiFetch<Sprint>(`/orgs/${slug}/sprints/${sprintId}/complete`, { method: 'POST', body })

/**
 * Undoes a mistaken completion while the team has no active sprint. Carried-over work stays
 * where it went unless pullBackCarriedOver brings back what is still open and still there.
 */
export const reopenSprint = (slug: string, sprintId: string, pullBackCarriedOver: boolean) =>
  apiFetch<Sprint>(`/orgs/${slug}/sprints/${sprintId}/reopen`, {
    method: 'POST',
    body: { pullBackCarriedOver },
  })

/** Only a planned sprint can be deleted; its items return to the backlog. */
export const deleteSprint = (slug: string, sprintId: string) =>
  apiFetch<void>(`/orgs/${slug}/sprints/${sprintId}`, { method: 'DELETE' })

export const getSprintReport = (slug: string, sprintId: string) =>
  apiFetch<SprintReport>(`/orgs/${slug}/sprints/${sprintId}/report`)

export const getSprintCapacity = (slug: string, sprintId: string) =>
  apiFetch<SprintCapacity>(`/orgs/${slug}/sprints/${sprintId}/capacity`)

export const updateSprintCapacity = (
  slug: string,
  sprintId: string,
  members: { userId: string; hoursPerDay: number; daysOff: number }[],
) =>
  apiFetch<SprintCapacity>(`/orgs/${slug}/sprints/${sprintId}/capacity`, {
    method: 'PUT',
    body: { members },
  })

export const getSprintTaskboard = (
  slug: string,
  sprintId: string,
  options: { stateIds?: string[]; columns?: TaskboardColumns } = {},
) =>
  apiFetch<SprintTaskboard>(`/orgs/${slug}/sprints/${sprintId}/taskboard`, {
    query: {
      ...(options.stateIds?.length ? { stateIds: options.stateIds.join(',') } : {}),
      ...(options.columns === 'board' ? { columns: 'board' } : {}),
    },
  })

export const getTeamVelocity = (slug: string, teamId: string, last = 6) =>
  apiFetch<TeamVelocity>(`${teamBase(slug, teamId)}/velocity`, { query: { last } })
