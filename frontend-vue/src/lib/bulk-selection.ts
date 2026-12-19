import type { QueryKey } from '@tanstack/vue-query'

export interface BulkSelection {
  selected: Set<string>
  /** The row the last plain or shift click started from; a shift click extends from it. */
  anchor: string | null
}

/**
 * One click on a row's checkbox. A plain click toggles that row; a shift click gives every
 * row between the anchor and this one, both included, the state the clicked row takes, the
 * way mail clients do. An anchor that has left the list (another page, a filter) is ignored.
 */
export function toggleSelection(
  state: BulkSelection,
  keys: readonly string[],
  key: string,
  shift: boolean,
): BulkSelection {
  const selected = new Set(state.selected)
  const checked = !selected.has(key)
  const from = shift && state.anchor ? keys.indexOf(state.anchor) : -1
  const to = keys.indexOf(key)
  if (from < 0 || to < 0) {
    if (checked) selected.add(key)
    else selected.delete(key)
  } else {
    for (const each of keys.slice(Math.min(from, to), Math.max(from, to) + 1)) {
      if (checked) selected.add(each)
      else selected.delete(each)
    }
  }
  return { selected, anchor: key }
}

/** Drops selected rows that are no longer listed, so a hidden row is never edited. */
export function pruneSelection(state: BulkSelection, keys: readonly string[]): BulkSelection {
  const listed = new Set(keys)
  const kept = [...state.selected].filter((key) => listed.has(key))
  if (kept.length === state.selected.size && (!state.anchor || listed.has(state.anchor)))
    return state
  return {
    selected: new Set(kept),
    anchor: state.anchor && listed.has(state.anchor) ? state.anchor : null,
  }
}

/**
 * Every cached query a bulk edit can make stale: the item lists, backlogs, boards, sprint
 * screens (lists, capacity, burndown, report, health, taskboard), velocity, children and the
 * edited items' own detail. Their keys grew up independently, so this matches on the parts
 * they share rather than on one prefix.
 */
export function bulkEditTouches(slug: string, itemKeys: readonly string[]) {
  const heads = new Set(['board', 'taskboard', 'burndown', 'sprint-report', 'sprint-health'])
  const parts = new Set([
    'items',
    'sprint',
    'capacity',
    'velocity',
    'children',
    'item-board',
    ...itemKeys,
  ])
  return (key: QueryKey) =>
    key.includes(slug) &&
    ((typeof key[0] === 'string' && heads.has(key[0])) ||
      key.some((part) => typeof part === 'string' && parts.has(part)))
}
