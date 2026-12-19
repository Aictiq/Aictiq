import type { Sprint } from '@/api/sprints'

/**
 * The API stores a sprint's end as the day after its last day (`endsOn` is exclusive, so
 * the next sprint can start on it). People think in last days: a Monday-to-Friday sprint
 * "ends Friday". These helpers convert at the form and display edges, nowhere else.
 */
export function addDays(isoDate: string, days: number): string {
  const [year, month, day] = isoDate.split('-').map(Number)
  const date = new Date(Date.UTC(year!, month! - 1, day! + days))
  return date.toISOString().slice(0, 10)
}

export const lastDayOf = (endsOn: string) => addDays(endsOn, -1)
export const endsOnFromLastDay = (lastDay: string) => addDays(lastDay, 1)

/** Today in the browser's time zone, not UTC: east of UTC, toISOString is still yesterday. */
export function localToday(now = new Date()): string {
  const pad = (value: number) => String(value).padStart(2, '0')
  return `${now.getFullYear()}-${pad(now.getMonth() + 1)}-${pad(now.getDate())}`
}

/** Calendar days between two ISO dates (b minus a). */
export function daysBetween(a: string, b: string): number {
  const utc = (iso: string) => {
    const [year, month, day] = iso.split('-').map(Number)
    return Date.UTC(year!, month! - 1, day!)
  }
  return Math.round((utc(b) - utc(a)) / 86_400_000)
}

/** A sprint moved to start today with the same length (endsOn stays exclusive). */
export function alignedToToday(sprint: Pick<Sprint, 'startsOn' | 'endsOn'>, today = localToday()) {
  return { startsOn: today, endsOn: addDays(sprint.endsOn, daysBetween(sprint.startsOn, today)) }
}

/** The team's other sprint the dates would overlap, if any: the API refuses them with a 409. */
export function overlappingSprint(
  sprints: Sprint[],
  sprintId: string,
  dates: { startsOn: string; endsOn: string },
): Sprint | undefined {
  return sprints.find(
    (other) =>
      other.id !== sprintId && other.startsOn < dates.endsOn && dates.startsOn < other.endsOn,
  )
}

/** "Sprint 7" is followed by "Sprint 8", keeping zero padding ("Sprint 09" -> "Sprint 10"). */
export function nextSprintName(previous: string | undefined): string {
  const match = previous?.match(/^(.*?)(\d+)\s*$/)
  if (!match) return previous ? '' : 'Sprint 1'
  const digits = match[2]!
  return `${match[1]}${String(Number(digits) + 1).padStart(digits.length, '0')}`
}

/**
 * Defaults for a new sprint: it follows the team's latest sprint back to back (or starts
 * today when that one is in the past), runs for the team's sprint length, and continues
 * its numbering.
 */
export function newSprintDefaults(sprints: Sprint[], lengthDays: number, today = localToday()) {
  const latest = [...sprints].sort((a, b) => b.endsOn.localeCompare(a.endsOn))[0]
  const startsOn = latest && latest.endsOn > today ? latest.endsOn : today
  return {
    name: nextSprintName(latest?.name),
    startsOn,
    lastDay: lastDayOf(addDays(startsOn, Math.max(1, lengthDays))),
  }
}

/**
 * How much of a sprint got done. A completed sprint's unfinished work has moved on, so
 * its live contents always look finished; its recorded outcome is the honest number.
 */
export function sprintDone(sprint: Sprint): { done: number; total: number } {
  const outcome = sprint.outcome
  if (sprint.state === 'completed' && outcome?.completedItems != null)
    return {
      done: outcome.completedItems,
      total: outcome.completedItems + (outcome.carriedOverItems ?? 0),
    }
  return { done: sprint.progress.completedItems, total: sprint.progress.totalItems }
}

export function sprintPercent(sprint: Sprint): number {
  const { done, total } = sprintDone(sprint)
  return total ? Math.round((done / total) * 100) : 0
}
