import type { RetroColumn, RetroPhase } from '@/api/retros'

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

/** The phase after this one, or null once the retro is done. */
export function nextRetroPhase(phase: RetroPhase): RetroPhase | null {
  return retroPhaseOrder[retroPhaseOrder.indexOf(phase) + 1] ?? null
}

/** The phases a move from `from` to `to` passes over without stopping. */
export function skippedRetroPhases(from: RetroPhase, to: RetroPhase): RetroPhase[] {
  return retroPhaseOrder.slice(retroPhaseOrder.indexOf(from) + 1, retroPhaseOrder.indexOf(to))
}

/** The countdowns the facilitator can start with one click, in seconds. */
export const RETRO_TIMER_PRESETS = [180, 300, 600] as const

/** Whole seconds left until `endsAt` at the given server time, never below zero. */
export function retroTimerRemaining(endsAt: string, serverNowMs: number): number {
  return Math.max(0, Math.ceil((Date.parse(endsAt) - serverNowMs) / 1000))
}

/** A countdown as minutes and seconds, such as 4:05. */
export function formatRetroCountdown(seconds: number): string {
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`
}

export const RETRO_CARD_TEXT_MAX = 500

/**
 * How many of a column's cards this viewer cannot see: while writing with cards hidden, the
 * count is the only sign of other people's cards.
 */
export function hiddenCardCount(column: RetroColumn): number {
  return Math.max(0, column.cardCount - column.cards.length)
}
