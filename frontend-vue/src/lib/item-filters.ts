/** Normalizes the grammar so URLs, saved views and API requests round-trip identically. */
export function parseItemFilter(value: string): string[] {
  return value.trim().split(/\s+/).filter(Boolean)
}
export function serializeItemFilter(tokens: Iterable<string>): string {
  return [...tokens]
    .map((token) => token.trim())
    .filter(Boolean)
    .join(' ')
}

/** The sprint choices a board offers as one click; anything else typed by hand is `custom`. */
export const sprintFilterOptions = [
  { value: 'all', label: 'All sprints' },
  { value: 'current', label: 'Current sprint' },
  { value: 'next', label: 'Next sprint' },
  { value: 'backlog', label: 'Backlog' },
] as const
export type SprintFilterOption = (typeof sprintFilterOptions)[number]['value']
export type SprintFilterChoice = SprintFilterOption | 'custom'

const isSprintTerm = (token: string) => token.startsWith('sprint:')

/**
 * What the filter's `sprint:` term selects. The server takes the last term when several are
 * written, and reads the value without regard to case, so this does too. A sprint id, or
 * anything else the dropdown has no option for, is `custom`.
 */
export function sprintFilterChoice(filter: string): SprintFilterChoice {
  const value = sprintFilterValue(filter)
  if (value === null) return 'all'
  return value === 'current' || value === 'next' || value === 'backlog' ? value : 'custom'
}

/** The value of the filter's effective `sprint:` term, lower-cased, or null without one. */
export function sprintFilterValue(filter: string): string | null {
  const term = parseItemFilter(filter).filter(isSprintTerm).at(-1)
  return term === undefined ? null : term.slice('sprint:'.length).toLowerCase()
}

/** What a sprint needs for the dropdown to list it by name. */
export interface NamedSprint {
  id: string
  name: string
  startsOn: string
  state: 'planned' | 'active' | 'completed'
}

/**
 * The team's planned and completed sprints as the dropdown lists them after the fixed options,
 * newest first in each group. The active sprint is not repeated: it is the current sprint.
 * Empty groups are left out.
 */
export function sprintFilterGroups<T extends NamedSprint>(
  sprints: readonly T[],
): { label: string; sprints: T[] }[] {
  const newestFirst = (a: T, b: T) =>
    b.startsOn.localeCompare(a.startsOn) || a.name.localeCompare(b.name)
  return [
    { label: 'Planned sprints', state: 'planned' },
    { label: 'Completed sprints', state: 'completed' },
  ]
    .map(({ label, state }) => ({
      label,
      sprints: sprints.filter((sprint) => sprint.state === state).sort(newestFirst),
    }))
    .filter((group) => group.sprints.length > 0)
}

/**
 * The filter with its `sprint:` term set to the choice, an option or a sprint id: an existing
 * term is replaced where it stands rather than joined by a second one, `all` removes it, and
 * every other term is kept.
 */
export function withSprintFilter(
  filter: string,
  choice: SprintFilterOption | (string & {}),
): string {
  const tokens = parseItemFilter(filter)
  const term = choice === 'all' ? null : `sprint:${choice}`
  const at = tokens.findIndex(isSprintTerm)
  const rest = tokens.filter((token) => !isSprintTerm(token))
  if (term) rest.splice(at < 0 ? rest.length : at, 0, term)
  return serializeItemFilter(rest)
}
