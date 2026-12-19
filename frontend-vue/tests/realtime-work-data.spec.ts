import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin, type QueryKey } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'

import { REALTIME_BATCH_MS, useProjectRealtime } from '@/composables/useProjectRealtime'
import { touchesWorkData } from '@/lib/workQueries'
import { useSessionStore } from '@/stores/session'

/**
 * During stand-up one person moves a task, edits a sprint or bulk-plans the backlog and
 * everyone else's open sprint screens refetch. Pushes are only invalidations, so what each
 * screen shows live depends on its query keys matching one rule.
 */
const handlers = vi.hoisted(() => new Map<string, (event: unknown) => void>())
vi.mock('@/utils/realtime', () => ({
  createHubConnection: () => ({
    state: 'Disconnected',
    on: (name: string, handler: (event: unknown) => void) => handlers.set(name, handler),
    onreconnected: () => {},
    start: async () => {},
    stop: async () => {},
    invoke: async () => {},
  }),
}))

// Every key the sprints list, the backlog and the sprint page read through, as they build them.
const sprintScreens: QueryKey[] = [
  ['acme', 'team-1', 'sprint', 'sprints'],
  ['acme', 'team-1', 'sprint', 'velocity'],
  ['acme', 'team-1', 'items', 'backlog', '', '', {}],
  ['acme', 'team-1', 'velocity'],
  ['capacity', 'acme', 'sprint-1', 'sprint'],
  ['sprint-report', 'acme', 'sprint-1', 'sprint'],
  ['taskboard', 'acme', 'sprint-1', 'category', 'sprint'],
  ['burndown', 'acme', 'sprint-1', 'points', 'sprint'],
  ['sprint-health', 'acme', 'sprint-1', 'sprint'],
  ['board', 'acme', 'team-1'],
  ['acme', 'WEB-1', 'children'],
]
const unrelated: QueryKey[] = [
  ['team', 'acme', 'WEB', 'team-1'],
  ['project-members', 'acme', 'WEB'],
  ['workflow', 'acme', 'WEB'],
  ['other-org', 'team-1', 'sprint', 'sprints'],
]

describe('touchesWorkData', () => {
  it('covers every sprint, backlog and taskboard query and leaves settings alone', () => {
    const touches = touchesWorkData('acme')
    for (const key of sprintScreens) expect(touches(key), JSON.stringify(key)).toBe(true)
    for (const key of unrelated) expect(touches(key), JSON.stringify(key)).toBe(false)
  })

  it('names a changed item’s own queries only when told its key', () => {
    expect(touchesWorkData('acme', ['WEB-7'])(['acme', 'WEB-7'])).toBe(true)
    expect(touchesWorkData('acme', ['WEB-7'])(['acme', 'WEB-8'])).toBe(false)
  })
})

describe('useProjectRealtime', () => {
  let client: QueryClient

  beforeEach(() => {
    vi.useFakeTimers()
    handlers.clear()
    setActivePinia(createPinia())
    useSessionStore().user = { id: 'me' } as never
    client = new QueryClient({ defaultOptions: { queries: { retry: false, staleTime: Infinity } } })
    for (const key of [...sprintScreens, ...unrelated]) client.setQueryData(key, 'cached')
  })
  afterEach(() => {
    client.clear()
    vi.useRealTimers()
  })

  function mountRealtime() {
    const harness = defineComponent({
      setup() {
        useProjectRealtime(
          () => 'acme',
          () => 'WEB',
        )
        return () => h('div')
      },
    })
    return mount(harness, { global: { plugins: [[VueQueryPlugin, { queryClient: client }]] } })
  }
  const invalidated = (key: QueryKey) => client.getQueryState(key)?.isInvalidated

  it.each([
    ['sprint.changed', { id: 'sprint-1', teamId: 'team-1', actorId: 'ana' }],
    ['items.changed', { keys: ['WEB-3', 'WEB-4'], actorId: 'ana' }],
    ['item.changed', { id: 'i3', key: 'WEB-3', actorId: 'ana', changedFields: ['updated'] }],
    ['board.moved', { id: 'i3', key: 'WEB-3', actorId: 'ana' }],
  ])('%s refreshes every sprint screen, nothing else', async (name, event) => {
    const wrapper = mountRealtime()
    await flushPromises()

    handlers.get(name)!(event)
    expect(invalidated(sprintScreens[0]!)).toBe(false)
    await vi.advanceTimersByTimeAsync(REALTIME_BATCH_MS)

    for (const key of sprintScreens) expect(invalidated(key), JSON.stringify(key)).toBe(true)
    for (const key of unrelated) expect(invalidated(key), JSON.stringify(key)).toBe(false)
    wrapper.unmount()
  })

  it('a bulk edit refreshes the open detail of each edited item', async () => {
    client.setQueryData(['acme', 'WEB-3'], 'cached')
    client.setQueryData(['acme', 'WEB-9'], 'cached')
    const wrapper = mountRealtime()
    await flushPromises()

    handlers.get('items.changed')!({ keys: ['WEB-3', 'WEB-4'], actorId: 'ana' })
    await vi.advanceTimersByTimeAsync(REALTIME_BATCH_MS)

    expect(invalidated(['acme', 'WEB-3'])).toBe(true)
    expect(invalidated(['acme', 'WEB-9'])).toBe(false)
    wrapper.unmount()
  })

  it('folds a burst of pushes into one refresh', async () => {
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const wrapper = mountRealtime()
    await flushPromises()

    for (let index = 1; index <= 50; index++)
      handlers.get('item.changed')!({
        id: `i${index}`,
        key: `WEB-${index}`,
        actorId: 'ana',
        changedFields: ['stateId'],
      })
    handlers.get('items.changed')!({ keys: ['WEB-1', 'WEB-2'], actorId: 'ana' })
    await vi.advanceTimersByTimeAsync(REALTIME_BATCH_MS)

    expect(invalidate).toHaveBeenCalledTimes(1)
    wrapper.unmount()
  })
})
