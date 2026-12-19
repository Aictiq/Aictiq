import { HubConnectionState, type HubConnection } from '@microsoft/signalr'
import { onBeforeUnmount, onMounted, watch, type MaybeRefOrGetter, toValue } from 'vue'
import { useQueryClient } from '@tanstack/vue-query'

import { useToast } from '@/composables/useToast'
import { useSessionStore } from '@/stores/session'
import { touchesWorkData } from '@/lib/workQueries'
import { createHubConnection } from '@/utils/realtime'

interface ItemChanged { id: string; key: string; actorId: string; changedFields: string[] }
interface ItemsChanged { keys: string[]; actorId: string }
interface CommentAdded { itemId: string; itemKey: string; commentId: string; actorId: string }
interface RunChanged {
  runId: string
  /** Null for a project chat run, which has no item. */
  itemId: string | null
  itemKey: string | null
  status?: string
  agentId?: string
  cancelRequested?: boolean
}

/** How long the pushes must go quiet before the screens refetch. */
export const REALTIME_QUIET_MS = 250
/** The longest a steady stream of pushes holds a refetch back. */
export const REALTIME_MAX_WAIT_MS = 1000
/** Item pushes that cannot change velocity: a move, logged time, an agent's claim. */
const leavesVelocity = new Set(['stateId', 'time', 'claim'])
/** What a new comment changes: the thread, and the watchers its author joins. */
const commentQueries = new Set(['comments', 'watchers'])

/**
 * Keeps a project view fresh without trusting pushes as a data source. Hub messages are
 * deliberately only invalidations; each affected screen refetches through its normal,
 * authorized HTTP endpoint and retains its usual optimistic-concurrency behaviour.
 */
/**
 * @param organizationSlug Which organization's project this page is showing. It is passed
 * in rather than read from the store because a project key is unique per organization,
 * not per instance: the page's own scope is the truth, and someone who is in two
 * organizations that both have a `WEB` must not subscribe to the other one's.
 * @param nameOf The display name for an actor id, when the page knows it. An id the page
 * cannot name (a GitHub commit author, a member it has not loaded) is "Someone else".
 */
export function useProjectRealtime(
  organizationSlug: MaybeRefOrGetter<string | null>,
  projectKey: MaybeRefOrGetter<string>,
  openItemKey?: MaybeRefOrGetter<string | undefined>,
  onBoardMoved?: (event: ItemChanged) => void,
  nameOf?: (actorId: string) => string | undefined,
) {
  const client = useQueryClient()
  const toast = useToast()
  const session = useSessionStore()
  let connection: HubConnection | null = null

  // Pushes come in bursts: a bulk edit of fifty items is fifty item pushes and a summary that
  // reach the hub over a second or more, as the outbox works through them. Each invalidation
  // cancels and restarts the refetches of the one before, so a burst is folded into one
  // refetch once it goes quiet, or every REALTIME_MAX_WAIT_MS while it keeps going.
  const pendingKeys = new Set<string>()
  let pendingVelocity = false
  let quiet: ReturnType<typeof setTimeout> | null = null
  let deadline: ReturnType<typeof setTimeout> | null = null
  function flush() {
    clearTimers()
    const touches = touchesWorkData(toValue(organizationSlug), [...pendingKeys], { velocity: pendingVelocity })
    pendingKeys.clear()
    pendingVelocity = false
    void client.invalidateQueries({ predicate: (query) => touches(query.queryKey) })
  }
  function clearTimers() {
    if (quiet) clearTimeout(quiet)
    if (deadline) clearTimeout(deadline)
    quiet = deadline = null
  }
  function invalidate(velocity: boolean, ...itemKeys: (string | null | undefined)[]) {
    for (const key of itemKeys) if (key) pendingKeys.add(key)
    pendingVelocity ||= velocity
    if (quiet) clearTimeout(quiet)
    quiet = setTimeout(flush, REALTIME_QUIET_MS)
    deadline ??= setTimeout(flush, REALTIME_MAX_WAIT_MS)
  }

  async function start() {
    const key = toValue(projectKey)
    if (!key) return
    connection = createHubConnection('/hubs/projects')

    connection.on('item.changed', (event: ItemChanged) => {
      invalidate(event.changedFields.some((field) => !leavesVelocity.has(field)), event.key)
      // The viewer's own save comes back through the hub too; the save already said so.
      if (toValue(openItemKey) !== event.key || event.actorId === session.user?.id) return
      toast.activity(`${nameOf?.(event.actorId) ?? 'Someone else'} updated this item.`)
    })
    // A comment changes its thread and its watchers (the author joins them), and the item's
    // own query for its watcher count; no list, board or sprint shows comments.
    connection.on('comment.added', (event: CommentAdded) => {
      const slug = toValue(organizationSlug)
      void client.invalidateQueries({
        predicate: ({ queryKey: [org, key, part, ...rest] }) =>
          org === slug && key === event.itemKey && rest.length === 0 && (part === undefined || commentQueries.has(part as string)),
      })
    })
    connection.on('comment.reactions.changed', (event: { itemKey: string }) => {
      void client.invalidateQueries({ queryKey: [toValue(organizationSlug), event.itemKey, 'comments'] })
    })
    connection.on('comment.changed', (event: { itemKey: string; commentId: string }) => {
      void client.invalidateQueries({ queryKey: [toValue(organizationSlug), event.itemKey, 'comments'] })
    })
    // A bulk edit, or a deletion: one message for many items.
    // A bulk plan or a deletion can change the next sprint's scope, so velocity's forecast.
    connection.on('items.changed', (event: ItemsChanged) => invalidate(true, ...event.keys))
    connection.on('board.moved', (event: ItemChanged) => { onBoardMoved?.(event); invalidate(false, event.key) })
    // A sprint's dates, state or capacity: its lists, backlog headers, sprint page and velocity.
    connection.on('sprint.changed', () => invalidate(true))
    // A dispatch claims the item for its agent and a finish releases it, so the item and
    // its lists go stale with every run change; the run's own screens refetch too.
    connection.on('run.changed', (event: RunChanged) => {
      invalidate(false, event.itemKey)
      void client.invalidateQueries({
        predicate: (query) => query.queryKey.includes('runs') || query.queryKey.includes(event.runId),
      })
    })
    // A refine run answers before it finishes: only the item's refinement panel refetches.
    connection.on('refinement.changed', (event: { itemKey: string }) => {
      void client.invalidateQueries({
        predicate: (query) => query.queryKey.includes(event.itemKey) && query.queryKey.includes('refinement'),
      })
    })
    // A project key is unique per organization, not per instance: the slug says which
    // organization's project this page is showing.
    const join = () => connection?.invoke('JoinProject', toValue(projectKey), toValue(organizationSlug))
    connection.onreconnected(() => join())
    await connection.start()
    await join()
  }

  async function stop() {
    clearTimers()
    pendingKeys.clear()
    const active = connection
    connection = null
    if (active && active.state !== HubConnectionState.Disconnected) await active.stop()
  }

  // Realtime is an enhancement over polling-free refetches, never the data source, so a
  // hub that will not connect degrades to "screens refresh when they ask" rather than
  // taking the page down with an unhandled rejection.
  const warn = (error: unknown) => { if (import.meta.env.DEV) console.warn('[realtime]', error) }

  onMounted(() => { start().catch(warn) })
  onBeforeUnmount(() => { stop().catch(warn) })
  watch(
    () => [toValue(organizationSlug), toValue(projectKey)] as const,
    () => { stop().then(start).catch(warn) },
  )
}
