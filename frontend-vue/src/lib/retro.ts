import type { RetroPhase } from '@/api/retros'

/** The phases in the order a retro moves through them. */
export const retroPhaseOrder: readonly RetroPhase[] = [
  'setup',
  'write',
  'group',
  'vote',
  'discuss',
  'done',
]

/** The server's rule: forward only, skipping allowed, and nothing after Done. */
export function canMoveRetro(from: RetroPhase, to: RetroPhase): boolean {
  return from !== 'done' && retroPhaseOrder.indexOf(to) > retroPhaseOrder.indexOf(from)
}

export const RETRO_MIN_COLUMNS = 2
export const RETRO_MAX_COLUMNS = 6
export const RETRO_COLUMN_NAME_MAX = 60

/**
 * Why this list of column names cannot be saved, or null when it can. The same rules the
 * server applies: 2 to 6 columns, each named (1 to 60 characters once trimmed), no two alike.
 */
export function retroColumnsProblem(names: string[]): string | null {
  const trimmed = names.map((name) => name.trim())
  if (trimmed.length < RETRO_MIN_COLUMNS || trimmed.length > RETRO_MAX_COLUMNS)
    return `A retro has ${RETRO_MIN_COLUMNS} to ${RETRO_MAX_COLUMNS} columns.`
  if (trimmed.some((name) => !name)) return 'Every column needs a name.'
  if (trimmed.some((name) => name.length > RETRO_COLUMN_NAME_MAX))
    return `Column names are at most ${RETRO_COLUMN_NAME_MAX} characters.`
  if (new Set(trimmed.map((name) => name.toLowerCase())).size !== trimmed.length)
    return 'Two columns cannot have the same name.'
  return null
}
