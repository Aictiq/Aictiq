import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin, type QueryKey } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'

import { getSubscription } from '@/api/billing'
import { getProject } from '@/api/projects'
import { getRetro, listRetros, startRetro, type RetroBoard, type RetroSummary } from '@/api/retros'
import { RETRO_THROTTLE_MS, useProjectRealtime } from '@/composables/useProjectRealtime'
import { useSprintRetros } from '@/composables/useSprintRetros'
import { ApiError } from '@/utils/api'
import RetroView from '@/views/RetroView.vue'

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
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  listRetros: vi.fn(),
  startRetro: vi.fn(),
}))
vi.mock('@/api/billing', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/billing')>()),
  getSubscription: vi.fn(),
}))
vi.mock('@/api/projects', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/projects')>()),
  getProject: vi.fn(),
  listProjectMembers: vi.fn(async () => []),
}))

const person = { id: 'u-fay', displayName: 'Fay Facilitator', avatarKey: null, isAgent: false }
const board = (overrides: Partial<RetroBoard> = {}): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'setup',
  facilitator: person,
  isAnonymous: false,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: true, canHandOff: true, readOnlyReason: 'none' },
  columns: [],
  groups: [],
  ranking: null,
  version: 7,
  createdAt: '2030-01-01T00:00:00Z',
  ...overrides,
})
const summary: RetroSummary = {
  id: 'r1',
  sprintId: 's-active',
  sprintName: 'Sprint 7',
  sprintStartsOn: '2030-01-01',
  sprintEndsOn: '2030-01-15',
  phase: 'setup',
  facilitator: person,
  cardCount: 0,
  actionCount: 0,
  openActionCount: 0,
}

let client: QueryClient

/** Mounts a component that only runs a composable, with the test's query client. */
function mountSetup(setup: () => void, plugins: unknown[] = []) {
  const harness = defineComponent({
    setup() {
      setup()
      return () => h('div')
    },
  })
  return mount(harness, {
    global: { plugins: [...plugins, [VueQueryPlugin, { queryClient: client }]] as never },
  })
}
const router = () =>
  createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
  })

beforeEach(() => {
  handlers.clear()
  setActivePinia(createPinia())
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  client.clear()
  vi.useRealTimers()
  vi.clearAllMocks()
})

describe('retro.changed', () => {
  const mountRealtime = () =>
    mountSetup(() =>
      useProjectRealtime(
        () => 'acme',
        () => 'WEB',
      ),
    )
  const invalidated = (key: QueryKey) => client.getQueryState(key)?.isInvalidated

  it('refetches the retro and its team list within the throttle, and nothing else', async () => {
    vi.useFakeTimers()
    const own: QueryKey[] = [
      ['retro', 'acme', 'r1'],
      ['retro', 'acme', 'r1', 'actions', 'items'],
      ['retros', 'acme', 't1'],
    ]
    const others: QueryKey[] = [
      ['retro', 'acme', 'r2'],
      ['retros', 'acme', 't2'],
      ['retro', 'other-org', 'r1'],
      ['acme', 't1', 'sprint', 'sprints'],
    ]
    for (const key of [...own, ...others]) client.setQueryData(key, 'cached')
    const wrapper = mountRealtime()
    await flushPromises()

    handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    expect(invalidated(own[0]!)).toBe(false)
    await vi.advanceTimersByTimeAsync(RETRO_THROTTLE_MS)

    for (const key of own) expect(invalidated(key), JSON.stringify(key)).toBe(true)
    for (const key of others) expect(invalidated(key), JSON.stringify(key)).toBe(false)
    wrapper.unmount()
  })

  it('folds a burst into one refetch per window instead of waiting for it to end', async () => {
    vi.useFakeTimers()
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const wrapper = mountRealtime()
    await flushPromises()

    for (let index = 0; index < 20; index++)
      handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    await vi.advanceTimersByTimeAsync(RETRO_THROTTLE_MS)
    expect(invalidate).toHaveBeenCalledTimes(2)

    // A steady stream still refreshes every window, so a phase change shows within a second.
    for (let tick = 0; tick < 5; tick++) {
      handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
      await vi.advanceTimersByTimeAsync(RETRO_THROTTLE_MS)
    }
    expect(invalidate).toHaveBeenCalledTimes(12)
    wrapper.unmount()
  })
})

describe('the retro page', () => {
  async function render(teamId = 't1') {
    const appRouter = router()
    await appRouter.push(`/o/acme/p/WEB/teams/${teamId}/retros/r1`)
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId, retroId: 'r1' },
      global: {
        plugins: [appRouter, [VueQueryPlugin, { queryClient: client }]],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    await flushPromises()
    return Object.assign(wrapper, { appRouter })
  }

  it('moves a link that names the wrong team to the retro’s own address', async () => {
    vi.mocked(getRetro).mockResolvedValue(board({ teamId: 't2' }))
    const wrapper = await render('t1')

    expect(wrapper.appRouter.currentRoute.value.path).toBe('/o/acme/p/WEB/teams/t2/retros/r1')
    wrapper.unmount()
  })

  it('stays put on the retro’s own address', async () => {
    vi.mocked(getRetro).mockResolvedValue(board())
    const wrapper = await render('t1')

    expect(wrapper.appRouter.currentRoute.value.path).toBe('/o/acme/p/WEB/teams/t1/retros/r1')
    wrapper.unmount()
  })

  it('shows the sprint, the phase and the facilitator, and offers the hand-off it is allowed', async () => {
    vi.mocked(getRetro).mockResolvedValue(board())
    const wrapper = await render()

    expect(wrapper.find('h1').text()).toBe('Retro: Sprint 7')
    expect(wrapper.find('[data-testid="retro-phase"]').text()).toBe('Prepare')
    expect(wrapper.find('[data-testid="retro-facilitator"]').text()).toContain('Fay Facilitator')
    expect(wrapper.find('[data-testid="retro-board"]').text()).toContain('You are facilitating')
    expect(wrapper.findAll('button').some((b) => b.text().includes('Hand off'))).toBe(true)
    wrapper.unmount()
  })

  it('follows the viewer: no hand-off, and says why an archived retro is read-only', async () => {
    vi.mocked(getRetro).mockResolvedValue(
      board({
        viewer: {
          canParticipate: false,
          isFacilitator: false,
          canHandOff: false,
          readOnlyReason: 'archived',
        },
      }),
    )
    const wrapper = await render()

    expect(wrapper.findAll('button').some((b) => b.text().includes('Hand off'))).toBe(false)
    expect(wrapper.find('[role="status"]').text()).toContain('archived')
    expect(wrapper.find('[data-testid="retro-board"]').text()).toContain(
      'Fay Facilitator is preparing the retro',
    )
    wrapper.unmount()
  })

  it('says a retro it may not see does not exist', async () => {
    vi.mocked(getRetro).mockRejectedValue(new ApiError(404, 'Not Found'))
    const wrapper = await render()

    expect(wrapper.text()).toContain('Retro not found')
    wrapper.unmount()
  })
})

describe('sprint screens and their retros', () => {
  async function harness(role: 'admin' | 'member' | 'guest', isArchived = false, readOnly = false) {
    vi.mocked(getProject).mockResolvedValue({ role, isArchived } as never)
    vi.mocked(getSubscription).mockResolvedValue({ readOnly } as never)
    vi.mocked(listRetros).mockResolvedValue([summary])
    const appRouter = router()
    let api!: ReturnType<typeof useSprintRetros>
    const wrapper = mountSetup(() => {
      api = useSprintRetros(
        () => 'acme',
        () => 'WEB',
        () => 't1',
      )
    }, [appRouter])
    await flushPromises()
    return { api, wrapper, appRouter }
  }

  it('opens an existing retro and offers a start only on a started sprint without one', async () => {
    const { api, wrapper } = await harness('member')

    expect(api.retroFor('s-active')?.id).toBe('r1')
    expect(api.linkTo('r1')).toBe('/o/acme/p/WEB/teams/t1/retros/r1')
    expect(api.mayStart({ id: 's-active', state: 'active' })).toBe(false)
    expect(api.mayStart({ id: 's-done', state: 'completed' })).toBe(true)
    expect(api.mayStart({ id: 's-next', state: 'planned' })).toBe(false)
    wrapper.unmount()
  })

  it.each([
    ['guest', false],
    ['member', true],
  ] as const)('offers no start to a %s (project archived: %s)', async (role, isArchived) => {
    const { api, wrapper } = await harness(role, isArchived)

    expect(api.mayStart({ id: 's-done', state: 'completed' })).toBe(false)
    wrapper.unmount()
  })

  it('offers no start while the organization is read-only', async () => {
    const { api, wrapper } = await harness('admin', false, true)

    expect(api.mayStart({ id: 's-done', state: 'completed' })).toBe(false)
    wrapper.unmount()
  })

  it('starts the retro and opens it', async () => {
    vi.mocked(startRetro).mockResolvedValue(board({ id: 'r9', sprintId: 's-done' }))
    const { api, wrapper, appRouter } = await harness('member')

    await api.start({ id: 's-done' })
    await flushPromises()

    expect(startRetro).toHaveBeenCalledWith('acme', 's-done')
    expect(appRouter.currentRoute.value.path).toBe('/o/acme/p/WEB/teams/t1/retros/r9')
    expect(client.getQueryData(['retro', 'acme', 'r9'])).toMatchObject({ id: 'r9' })
    wrapper.unmount()
  })
})
