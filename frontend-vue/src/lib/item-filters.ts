/** Normalizes the grammar so URLs, saved views and API requests round-trip identically. */
export function parseItemFilter(value: string): string[] {
  return value.trim().split(/\s+/).filter(Boolean)
}
export function serializeItemFilter(tokens: Iterable<string>): string {
  return [...tokens].map((token) => token.trim()).filter(Boolean).join(' ')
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
  const term = parseItemFilter(filter).filter(isSprintTerm).at(-1)
  if (term === undefined) return 'all'
  const value = term.slice('sprint:'.length).toLowerCase()
  return value === 'current' || value === 'next' || value === 'backlog' ? value : 'custom'
}

/**
 * The filter with its `sprint:` term set to the choice: an existing term is replaced where it
 * stands rather than joined by a second one, `all` removes it, and every other term is kept.
 */
export function withSprintFilter(filter: string, choice: SprintFilterOption): string {
  const tokens = parseItemFilter(filter)
  const term = choice === 'all' ? null : `sprint:${choice}`
  const at = tokens.findIndex(isSprintTerm)
  const rest = tokens.filter((token) => !isSprintTerm(token))
  if (term) rest.splice(at < 0 ? rest.length : at, 0, term)
  return serializeItemFilter(rest)
}
