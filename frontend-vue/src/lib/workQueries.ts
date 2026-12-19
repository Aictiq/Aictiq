import type { QueryKey } from '@tanstack/vue-query'

// Keys that start with one of these hold a board, a sprint's taskboard or a sprint chart.
const heads = new Set(['board', 'taskboard', 'burndown', 'sprint-report', 'sprint-health'])
// Keys that carry one of these anywhere hold item lists, backlogs, sprints and their capacity,
// velocity, an item's children, or the board an item page looks up.
const parts = new Set(['items', 'sprint', 'capacity', 'velocity', 'children', 'item-board'])

/**
 * Every cached query an item or sprint change can make stale: the item lists, backlogs,
 * boards, sprint screens (lists, capacity, burndown, report, health, taskboard), velocity,
 * children and the changed items' own detail. Their keys grew up independently, so this
 * matches on the parts they share rather than on one prefix.
 *
 * One rule for a bulk edit's own refresh and for every realtime push, so a screen that
 * refreshes after its own save also refreshes when someone else saves. A new sprint or item
 * query whose key carries none of these parts is never refreshed by a push.
 *
 * @param slug The organization the queries belong to; null matches every organization.
 * @param velocity Whether velocity can have changed. Its history only moves when a sprint
 * completes or reopens and its forecast when the next sprint's scope does, so a push that
 * only moved, timed or claimed items leaves it alone.
 */
export function touchesWorkData(
  slug: string | null,
  itemKeys: readonly string[] = [],
  { velocity = true }: { velocity?: boolean } = {},
) {
  const keys = new Set(itemKeys)
  return (key: QueryKey) =>
    (slug === null || key.includes(slug)) &&
    (velocity || !key.includes('velocity')) &&
    ((typeof key[0] === 'string' && heads.has(key[0])) ||
      key.some((part) => typeof part === 'string' && (parts.has(part) || keys.has(part))))
}
