import type { Board, BoardColumn } from '@/api/boards'
import type { WorkItem } from '@/api/items'
import type { Sprint } from '@/api/sprints'
import { priorityOptions } from '@/lib/inline-edits'

export function columnForState(board: Board, stateId: string): BoardColumn | undefined {
  return board.columns.find((column) => column.stateIds.includes(stateId))
}

/** Pure optimistic move/reorder: the caller can restore its original query value on a rejected write. */
export function moveBoardCard(board: Board, card: WorkItem, toStateId: string, toColumnId: string, afterKey?: string | null): Board {
  const from = board.columns.find((column) => column.cards.some((entry) => entry.id === card.id))
  const to = board.columns.find((column) => column.id === toColumnId)
  if (!from || !to) return board
  const moved = { ...card, stateId: toStateId, boardColumnId: toColumnId }
  const destination = to.cards.filter((entry) => entry.id !== card.id)
  const index = afterKey === null ? 0 : afterKey ? destination.findIndex((entry) => entry.key === afterKey) + 1 : destination.length
  destination.splice(Math.max(0, index), 0, moved)
  return {
    ...board,
    columns: board.columns.map((column) => {
      if (column === from && column === to) return { ...column, cards: destination }
      if (column === from) return { ...column, count: column.count - 1, cards: column.cards.filter((entry) => entry.id !== card.id) }
      if (column === to) return { ...column, count: column.count + 1, cards: destination }
      return column
    }),
  }
}

export function destinationIsAtWipLimit(column: BoardColumn, card: WorkItem): boolean {
  return !column.stateIds.includes(card.stateId) && column.wipLimit !== null && column.count >= column.wipLimit
}

/** Workflow states no column shows yet - cards in them would be invisible on the board. */
export function unmappedStates<T extends { id: string }>(columns: ReadonlyArray<{ stateIds: readonly string[] }>, states: readonly T[]): T[] {
  const mapped = new Set(columns.flatMap((column) => column.stateIds))
  return states.filter((state) => !mapped.has(state.id))
}

/**
 * A card as an edit returned it, put back on the board. Only the board endpoint knows what a
 * card sits under and when its run starts, so those stay until the refetch; without them the
 * card would jump to "No epic" for a moment.
 */
export function replaceBoardCard(board: Board, updated: WorkItem): Board {
  return {
    ...board,
    columns: board.columns.map((column) => ({
      ...column,
      cards: column.cards.map((card) =>
        card.id === updated.id
          ? { ...updated, epic: card.epic, feature: card.feature, scheduledRunAt: card.scheduledRunAt }
          : card,
      ),
    })),
  }
}

/** What a board can group its cards by: the viewer's choice and the team default offer the same. */
export const boardGroupings = [
  { value: 'none', label: 'None' },
  { value: 'assignee', label: 'Assignee' },
  { value: 'epic', label: 'Epic' },
  { value: 'feature', label: 'Feature' },
  { value: 'label', label: 'Label' },
  { value: 'priority', label: 'Priority' },
  { value: 'sprint', label: 'Sprint' },
] as const
export type BoardGrouping = (typeof boardGroupings)[number]['value']

/** A grouping read from the URL or the board's settings; null when it names none we offer. */
export function parseBoardGrouping(value: string | null | undefined): BoardGrouping | null {
  const wanted = value?.toLowerCase()
  return boardGroupings.find((option) => option.value === wanted)?.value ?? null
}

/** The viewer's own choice wins, `none` included; the team default fills in when there is none. */
export function effectiveBoardGrouping(
  choice: string | null | undefined,
  teamDefault: string | null | undefined,
): BoardGrouping {
  return parseBoardGrouping(choice) ?? parseBoardGrouping(teamDefault) ?? 'none'
}

/** Names a card does not carry itself. */
export interface BoardGroupNames {
  members?: readonly { userId: string; displayName: string }[]
  /** The team's sprints; undefined while they load. */
  sprints?: readonly Pick<Sprint, 'id' | 'name' | 'startsOn'>[]
}

/**
 * One appearance of a card. Grouped by label a card appears under each of its labels, so its
 * id alone cannot say which copy has the focus. The first copy's slot is the card id whatever
 * the grouping, so focus and an open subtask form survive regrouping.
 */
export interface BoardGroupEntry {
  slot: string
  card: WorkItem
}
export interface BoardGroup {
  /** The grouped value's id; empty for the cards without one. */
  key: string
  /** Null when the board is not grouped. */
  label: string | null
  entries: BoardGroupEntry[]
}

/** Groups compare by `section` (valued, unresolved, without a value), then `order`, then name. */
interface GroupValue {
  key: string
  label: string
  section: 0 | 1 | 2
  order: string
}

const withoutValue = (label: string): GroupValue => ({ key: '', label, section: 2, order: '' })
const valued = (key: string, label: string, order = ''): GroupValue => ({ key, label, section: 0, order })

function groupValues(
  card: WorkItem,
  grouping: Exclude<BoardGrouping, 'none'>,
  names: BoardGroupNames,
): GroupValue[] {
  switch (grouping) {
    case 'assignee': {
      if (!card.assigneeId) return [withoutValue('Unassigned')]
      const member = names.members?.find((entry) => entry.userId === card.assigneeId)
      return [valued(card.assigneeId, member?.displayName ?? card.assigneeName ?? 'Unknown person')]
    }
    case 'epic':
    case 'feature': {
      const above = card[grouping]
      if (!above) return [withoutValue(grouping === 'epic' ? 'No epic' : 'No feature')]
      // Read as "KEY Title", sorted by the title.
      return [valued(above.key, `${above.key} ${above.title}`, above.title)]
    }
    case 'label':
      if (!card.labels.length) return [withoutValue('No label')]
      return card.labels.map((label) =>
        valued(label.id, label.group ? `${label.group}: ${label.name}` : label.name),
      )
    case 'priority': {
      const index = priorityOptions.findIndex((option) => option.value === card.priority)
      return [valued(card.priority, priorityOptions[index]?.label ?? card.priority, String(index))]
    }
    case 'sprint': {
      if (!card.sprintId) return [withoutValue('No sprint')]
      const sprint = names.sprints?.find((entry) => entry.id === card.sprintId)
      if (sprint) return [valued(sprint.id, sprint.name, sprint.startsOn)]
      const label = names.sprints ? 'Unknown sprint' : 'Loading sprint…'
      return [{ key: card.sprintId, label, section: 1, order: '' }]
    }
  }
}

const compareText = (a: string, b: string) =>
  a.localeCompare(b, undefined, { numeric: true, sensitivity: 'base' })

/**
 * A column's cards under their group headings. The order depends only on the groups
 * themselves, never on which cards a column holds, so every column lists them alike; inside
 * a group the cards keep their rank order.
 */
export function groupBoardCards(
  cards: readonly WorkItem[],
  grouping: BoardGrouping,
  names: BoardGroupNames = {},
): BoardGroup[] {
  if (grouping === 'none')
    return [{ key: '', label: null, entries: cards.map((card) => ({ slot: card.id, card })) }]
  const groups = new Map<string, { value: GroupValue; cards: WorkItem[] }>()
  for (const card of cards)
    for (const value of groupValues(card, grouping, names)) {
      const group = groups.get(value.key)
      if (group) group.cards.push(card)
      else groups.set(value.key, { value, cards: [card] })
    }
  const shown = new Set<string>()
  return [...groups.values()]
    .sort(
      ({ value: a }, { value: b }) =>
        a.section - b.section ||
        compareText(a.order, b.order) ||
        compareText(a.label, b.label) ||
        a.key.localeCompare(b.key),
    )
    .map(({ value, cards: grouped }) => ({
      key: value.key,
      label: value.label,
      entries: grouped.map((card) => {
        const slot = shown.has(card.id) ? `${card.id}:${value.key}` : card.id
        shown.add(card.id)
        return { slot, card }
      }),
    }))
}
