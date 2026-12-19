import type { BacklogSection, BacklogSprintSection, TeamBacklog, WorkItem } from '@/api/items'
import type { EstimationUnit } from '@/api/teams'
import { lastDayOf } from '@/lib/sprints'

export interface BacklogRow { item: WorkItem; depth: number; hasChildren: boolean }

/** Pre-order, stable tree flattening in the order the server returned (rank order).
 * Everything is expanded unless collapsed, so a freshly added child is visible. Orphans are
 * retained at root so a concurrent re-parent cannot make an item disappear from the
 * grooming surface. */
export function flattenBacklog(items: WorkItem[], collapsed: ReadonlySet<string>): BacklogRow[] {
  const children = new Map<string | null, WorkItem[]>()
  const ids = new Set(items.map((item) => item.id))
  for (const item of items) {
    const parent = item.parentId && ids.has(item.parentId) ? item.parentId : null
    const bucket = children.get(parent) ?? []
    bucket.push(item)
    children.set(parent, bucket)
  }
  const rows: BacklogRow[] = []
  const visit = (item: WorkItem, depth: number) => {
    const kids = children.get(item.id) ?? []
    rows.push({ item, depth, hasChildren: kids.length > 0 })
    if (!collapsed.has(item.id)) kids.forEach((child) => visit(child, depth + 1))
  }
  ;(children.get(null) ?? []).forEach((item) => visit(item, 0))
  return rows
}

/** Neighbours are the server's rank grammar. The dragged entries are excluded first,
 * making multi-select drops deterministic and avoiding self-neighbour requests. */
export function rankMoveForDrop(
  ordered: WorkItem[], draggedKeys: ReadonlySet<string>, targetKey: string | null,
): { afterKey?: string; beforeKey?: string } {
  const remaining = ordered.filter((item) => !draggedKeys.has(item.key))
  if (targetKey === null) return { afterKey: remaining.at(-1)?.key }
  const target = remaining.findIndex((item) => item.key === targetKey)
  if (target < 0) return { afterKey: remaining.at(-1)?.key }
  return { afterKey: remaining[target - 1]?.key, beforeKey: remaining[target]?.key }
}

export interface BacklogSectionView {
  /** `backlog` or the sprint's id: the key for paging and for collapsing. */
  id: BacklogSection
  title: string
  hint: string
  /** The inclusive dates, for a sprint. */
  dates: string | null
  sprint: BacklogSprintSection | null
  items: WorkItem[]
  count: number
  points: number
  remainingHours: number
}

/** The backlog's sections in the order they show: every open sprint the server sent (active
 * first, then planned by start), then the unplanned backlog. */
export function backlogSections(page: TeamBacklog | undefined): BacklogSectionView[] {
  if (!page) return []
  const firstPlanned = page.sprints.find((sprint) => sprint.state === 'planned')
  const sprints = page.sprints.map<BacklogSectionView>((sprint) => ({
    id: sprint.id,
    title: sprint.name,
    hint: sprint.state === 'active' ? 'Current sprint' : sprint === firstPlanned ? 'Next sprint' : 'Planned',
    dates: `${sprint.startsOn} – ${lastDayOf(sprint.endsOn)}`,
    sprint,
    items: sprint.items,
    count: sprint.count,
    points: sprint.points,
    remainingHours: sprint.remainingHours,
  }))
  return [
    ...sprints,
    {
      id: 'backlog', title: 'Backlog', hint: 'Not planned into a sprint', dates: null, sprint: null,
      items: page.backlog, count: page.backlogCount, points: page.backlogPoints, remainingHours: page.backlogRemainingHours,
    },
  ]
}

/** A section's size in the team's estimation unit. */
export function sectionEstimate(section: Pick<BacklogSectionView, 'points' | 'remainingHours'>, unit: EstimationUnit | undefined): string {
  const round = (value: number) => Math.round(value * 10) / 10
  return unit === 'hours' ? `${round(section.remainingHours)} h` : `${round(section.points)} pts`
}

/** Per-section page sizes for the request: a collapsed section asks for no rows at all, only
 * its count and totals, so a long run of planned sprints costs nothing while folded away. */
export function sectionExpand(
  take: Readonly<Partial<Record<BacklogSection, number>>>, collapsed: ReadonlySet<BacklogSection>,
): Partial<Record<BacklogSection, number>> {
  const expand = { ...take }
  for (const id of collapsed) expand[id] = 0
  return expand
}

const COLLAPSED_PREFIX = 'aictiq.backlog.collapsed.'

/** Which sections of a team's backlog are collapsed, kept per team in this browser. */
export function loadCollapsedSections(teamId: string, storage: Storage = localStorage): Set<BacklogSection> {
  try {
    const raw = JSON.parse(storage.getItem(COLLAPSED_PREFIX + teamId) ?? '[]') as unknown
    return new Set(Array.isArray(raw) ? raw.filter((id): id is string => typeof id === 'string') : [])
  } catch {
    return new Set()
  }
}

/** Saves the collapsed sections; ids of sprints that have closed since are dropped. */
export function saveCollapsedSections(
  teamId: string, collapsed: ReadonlySet<BacklogSection>, sections: readonly { id: BacklogSection }[], storage: Storage = localStorage,
) {
  const kept = sections.map((section) => section.id).filter((id) => collapsed.has(id))
  try {
    if (kept.length) storage.setItem(COLLAPSED_PREFIX + teamId, JSON.stringify(kept))
    else storage.removeItem(COLLAPSED_PREFIX + teamId)
  } catch {
    // Storage full or blocked: collapsing still works for this visit.
  }
}
