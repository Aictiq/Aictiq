import type {
  RetroAction,
  RetroBoard,
  RetroCard,
  RetroColumn,
  RetroGroup,
  RetroPhase,
} from '@/api/retros'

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

export const RETRO_TEMPLATE_NAME_MAX = 80

/**
 * Why a retro template cannot be saved, or null when it can: a name of 1 to 80 characters,
 * columns by the rules of a retro's own, and 1 to 20 votes each with at most that many on one
 * card or group. The server applies the same rules.
 */
export function retroTemplateProblem(template: {
  name: string
  columns: string[]
  votesPerPerson: number
  maxVotesPerTarget: number
}): string | null {
  const name = template.name.trim()
  if (!name || name.length > RETRO_TEMPLATE_NAME_MAX)
    return `A template needs a name of 1 to ${RETRO_TEMPLATE_NAME_MAX} characters.`
  return (
    retroColumnsProblem(template.columns) ??
    retroVoteLimitsProblem(template.votesPerPerson, template.maxVotesPerTarget)
  )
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
 * What a control acting on one card calls it, for screen readers: its text, cut short, so
 * "Vote for", "Edit" and "Delete" say which card on a board of many.
 */
export function retroCardLabel(card: Pick<RetroCard, 'text'>): string {
  return `the card “${card.text.length > 40 ? `${card.text.slice(0, 39)}…` : card.text}”`
}

/**
 * How many of a column's cards this viewer cannot see: while writing with cards hidden, the
 * count is the only sign of other people's cards.
 */
export function hiddenCardCount(column: RetroColumn): number {
  return Math.max(0, column.cardCount - column.cards.length)
}

export const RETRO_GROUP_TITLE_MAX = 120

/** A group's title, or what to call it until someone gives it one. */
export function retroGroupTitle(group: RetroGroup): string {
  return group.title || 'Untitled group'
}

export type RetroColumnEntry =
  { kind: 'card'; card: RetroCard } | { kind: 'group'; group: RetroGroup; cards: RetroCard[] }

/**
 * A column's cards as the board lays them out: each group where its first card is, holding
 * its cards in the server's order, and every other card on its own.
 */
export function retroColumnEntries(column: RetroColumn, groups: RetroGroup[]): RetroColumnEntry[] {
  const known = new Map(groups.map((group) => [group.id, group]))
  const placed = new Map<string, { kind: 'group'; group: RetroGroup; cards: RetroCard[] }>()
  const entries: RetroColumnEntry[] = []
  for (const card of column.cards) {
    const group = card.groupId ? known.get(card.groupId) : undefined
    if (!group) {
      entries.push({ kind: 'card', card })
      continue
    }
    const entry = placed.get(group.id)
    if (entry) entry.cards.push(card)
    else {
      const created = { kind: 'group' as const, group, cards: [card] }
      placed.set(group.id, created)
      entries.push(created)
    }
  }
  return entries
}

/**
 * What a card can be grouped with from the keyboard, in board order: every other group of its
 * column once (joining it means dropping on any of its cards) and every card on its own.
 */
export function retroGroupTargets(
  card: RetroCard,
  entries: RetroColumnEntry[],
): { label: string; target: RetroCard }[] {
  return entries.flatMap((entry) => {
    if (entry.kind === 'group')
      return entry.group.id === card.groupId
        ? []
        : [{ label: `Group: ${retroGroupTitle(entry.group)}`, target: entry.cards[0]! }]
    if (entry.card.id === card.id) return []
    const text = entry.card.text
    return [{ label: text.length > 60 ? `${text.slice(0, 59)}…` : text, target: entry.card }]
  })
}

export const RETRO_MAX_VOTES_PER_PERSON = 20

/**
 * Why these vote limits cannot be saved, or null when they can: the server's rule, 1 to 20
 * votes each, and 1 to that many on one card or group.
 */
export function retroVoteLimitsProblem(perPerson: number, perTarget: number): string | null {
  if (!Number.isInteger(perPerson) || perPerson < 1 || perPerson > RETRO_MAX_VOTES_PER_PERSON)
    return `Each person has 1 to ${RETRO_MAX_VOTES_PER_PERSON} votes.`
  if (!Number.isInteger(perTarget) || perTarget < 1 || perTarget > perPerson)
    return 'The most votes on one card or group is 1 to the votes each person has.'
  return null
}

/** The viewer's remaining votes as the board says them. */
export function retroVotesLeftText(remaining: number): string {
  if (remaining <= 0) return 'No votes left'
  return remaining === 1 ? '1 vote left' : `${remaining} votes left`
}

/** Whether the viewer can put one more vote on a target that already holds `mine` of theirs. */
export function canAddRetroVote(board: RetroBoard, mine: number): boolean {
  return (board.voting.remaining ?? 0) > 0 && mine < board.voting.maxPerTarget
}

export type RetroRankedEntry =
  | { kind: 'group'; group: RetroGroup; cards: RetroCard[]; column: RetroColumn; votes: number }
  | { kind: 'card'; card: RetroCard; column: RetroColumn; votes: number }

/**
 * The Discuss ranking with what each line stands for: a group with its cards, or a card, and
 * its column. The order is the server's (most votes first, ties in board order); a line whose
 * group or card this board does not hold is left out.
 */
export function retroRankedEntries(board: RetroBoard): RetroRankedEntry[] {
  const columns = new Map(board.columns.map((column) => [column.id, column]))
  const cards = board.columns.flatMap((column) => column.cards)
  const groups = new Map(board.groups.map((group) => [group.id, group]))
  return (board.ranking ?? []).flatMap((rank): RetroRankedEntry[] => {
    if (rank.groupId) {
      const group = groups.get(rank.groupId)
      const column = group && columns.get(group.columnId)
      if (!group || !column) return []
      const members = cards.filter((card) => card.groupId === group.id)
      return [{ kind: 'group', group, cards: members, column, votes: rank.votes }]
    }
    const card = cards.find((candidate) => candidate.id === rank.cardId)
    const column = card && columns.get(card.columnId)
    return card && column ? [{ kind: 'card', card, column, votes: rank.votes }] : []
  })
}

/**
 * Whether the viewer records actions on this retro now: the facilitator, while discussing or
 * once done, in a project and organization that can still change.
 */
export function canRecordRetroActions(board: RetroBoard): boolean {
  const { isFacilitator, readOnlyReason } = board.viewer
  return (
    isFacilitator &&
    (board.phase === 'discuss' || board.phase === 'done') &&
    (readOnlyReason === 'none' || readOnlyReason === 'done')
  )
}

export const RETRO_ACTION_TITLE_MAX = 500

/** The title an action starts with: the group's title, or the (first) card's text, on one line. */
export function retroActionTitle(entry: RetroRankedEntry): string {
  const text =
    entry.kind === 'group' ? entry.group.title || entry.cards[0]?.text || '' : entry.card.text
  const line = text.replace(/\s+/g, ' ').trim()
  return line.length > RETRO_ACTION_TITLE_MAX
    ? `${line.slice(0, RETRO_ACTION_TITLE_MAX - 1)}…`
    : line
}

/** The actions made from this line of the Discuss list. */
export function retroActionsFor(actions: RetroAction[], entry: RetroRankedEntry): RetroAction[] {
  return actions.filter((action) =>
    entry.kind === 'group' ? action.groupId === entry.group.id : action.cardId === entry.card.id,
  )
}

/**
 * Why this action cannot be created yet, or null when it can: a title of 1 to 500 characters,
 * and a parent for a task (a task never stands alone).
 */
export function retroActionProblem(action: {
  title: string
  type: 'story' | 'task'
  parentKey: string | null
}): string | null {
  const title = action.title.trim()
  if (!title) return 'Give the action a title.'
  if (title.length > RETRO_ACTION_TITLE_MAX)
    return `A title has at most ${RETRO_ACTION_TITLE_MAX} characters.`
  if (action.type === 'task' && !action.parentKey)
    return 'Choose the story or bug the task belongs to.'
  return null
}

/** A retro's sprint against the team's average velocity. Points, as velocity counts them. */
export interface RetroVelocityComparison {
  /** The sprint's completed points; null until it is completed. */
  points: number | null
  /** The average completed points of the team's other sprints; null when there are none. */
  average: number | null
  /** How many sprints the average is over. */
  sprintCount: number
  /** `points - average`; null while either is missing. */
  difference: number | null
}

/**
 * Compares a retro's sprint with the team's average velocity. The average is over the team's
 * other completed sprints in the velocity window: the sprint itself is left out, so it is never
 * measured against an average it is part of. Its own points are the recorded outcome, or, for a
 * sprint completed before outcomes were recorded, its line in the velocity list.
 */
export function retroVelocityComparison(
  sprintId: string,
  completedPoints: number | null,
  sprints: readonly { sprintId: string; completedPoints: number }[],
): RetroVelocityComparison {
  const others = sprints.filter((sprint) => sprint.sprintId !== sprintId)
  const points =
    completedPoints ??
    sprints.find((sprint) => sprint.sprintId === sprintId)?.completedPoints ??
    null
  const average = others.length
    ? others.reduce((sum, sprint) => sum + sprint.completedPoints, 0) / others.length
    : null
  return {
    points,
    average,
    sprintCount: others.length,
    difference: points !== null && average !== null ? points - average : null,
  }
}
