import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  getRetro,
  listRetros,
  retroExportHref,
  type RetroBoard,
  type RetroPhase,
  type RetroSummary,
} from '@/api/retros'
import { REALTIME_MAX_WAIT_MS } from '@/composables/useProjectRealtime'
import RetroView from '@/views/RetroView.vue'
import RetrosView from '@/views/RetrosView.vue'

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
// The Discuss list loads the retro's comments and reactions; none here.
vi.mock('@/api/retroDiscussion', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retroDiscussion')>()),
  getRetroDiscussion: vi.fn(async (_slug: string, retroId: string) => ({
    retroId,
    phase: 'discuss',
    isAnonymous: false,
    canWrite: false,
    threads: [],
  })),
}))
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  listRetros: vi.fn(),
  listRetroActions: vi.fn(async () => ({ actions: [], previousRetro: null, previous: [] })),
}))
vi.mock('@/api/wiki', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/wiki')>()),
  // A done retro looks up its wiki summary.
  getRetroWikiPage: vi.fn(async () => null),
}))
vi.mock('@/api/sprints', async (original) =>
  (await import('./retroFactsMocks')).sprintsApi(await original()),
)
vi.mock('@/api/teams', async (original) => ({
  ...(await (await import('./retroFactsMocks')).teamsApi(await original())),
  getTeam: vi.fn(async () => ({ name: 'Platform', estimationUnit: 'points' })),
}))
vi.mock('@/api/projects', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/projects')>()),
  listProjectMembers: vi.fn(async () => []),
}))

const fay = { id: 'u-fay', displayName: 'Fay Facilitator', avatarKey: null, isAgent: false }
const summary = (overrides: Partial<RetroSummary>): RetroSummary => ({
  id: 'r1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintStartsOn: '2030-01-01',
  sprintEndsOn: '2030-01-15',
  phase: 'done',
  facilitator: fay,
  cardCount: 4,
  actionCount: 0,
  openActionCount: 0,
  createdAt: '2030-01-14T09:00:00Z',
  completedAt: '2030-01-14T10:00:00Z',
  ...overrides,
})
const board = (phase: RetroPhase): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'completed',
  phase,
  facilitator: fay,
  isAnonymous: false,
  hideCardsWhileWriting: true,
  moodCheck: false,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: phase === 'done' },
  timer: null,
  serverNow: '2030-01-14T10:00:00Z',
  viewer: {
    canParticipate: phase !== 'done',
    isFacilitator: true,
    canHandOff: true,
    readOnlyReason: phase === 'done' ? 'done' : 'none',
  },
  columns: [{ id: 'c1', name: 'Went well', position: 0, cardCount: 0, cards: [] }],
  groups: [],
  ranking: phase === 'discuss' || phase === 'done' ? [] : null,
  version: 3,
  createdAt: '2030-01-14T09:00:00Z',
})

let client: QueryClient
const appRouter = () =>
  createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
  })
const global = (router: ReturnType<typeof appRouter>) => ({
  plugins: [router, [VueQueryPlugin, { queryClient: client }]] as never,
  stubs: { AppShell: { template: '<div><slot /></div>' } },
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

describe('a team’s retro history', () => {
  async function render() {
    const router = appRouter()
    await router.push('/o/acme/p/WEB/teams/t1/retros')
    const wrapper = mount(RetrosView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1' },
      global: global(router),
    })
    await flushPromises()
    return wrapper
  }

  it('lists running retros apart from past ones, each past one with its date, sprint and actions', async () => {
    vi.mocked(listRetros).mockResolvedValue([
      summary({
        id: 'r3',
        sprintName: 'Sprint 9',
        phase: 'vote',
        completedAt: null,
        actionCount: 0,
      }),
      summary({ id: 'r2', sprintName: 'Sprint 8', actionCount: 3, openActionCount: 1 }),
      summary({ id: 'r1', sprintName: 'Sprint 7', actionCount: 1, openActionCount: 0 }),
      summary({ id: 'r0', sprintName: 'Sprint 6', actionCount: 0, openActionCount: 0 }),
    ])
    const wrapper = await render()

    const running = wrapper.findAll('[data-testid="retro-running"]')
    expect(running.map((row) => row.find('.font-medium').text())).toEqual(['Sprint 9'])
    expect(running[0]!.text()).toContain('Vote')
    expect(running[0]!.find('a').attributes('href')).toBe('/o/acme/p/WEB/teams/t1/retros/r3')

    const past = wrapper.findAll('[data-testid="retro-past"]')
    expect(past.map((row) => row.find('.font-medium').text())).toEqual([
      'Sprint 8',
      'Sprint 7',
      'Sprint 6',
    ])
    expect(past[0]!.text()).toContain('2030-01-01 – 2030-01-14')
    expect(past[0]!.find('[data-testid="retro-done-on"]').text()).toMatch(/^Done 2030-01-1[45]$/)
    expect(past.map((row) => row.find('[data-testid="retro-actions-open"]').text())).toEqual([
      '3 actions, 1 still open',
      '1 action, none still open',
      'No actions',
    ])
    // A past retro opens its board, which the server serves read-only once it is done.
    expect(past[1]!.find('a').attributes('href')).toBe('/o/acme/p/WEB/teams/t1/retros/r1')
  })

  it('says when no retro is done yet', async () => {
    vi.mocked(listRetros).mockResolvedValue([summary({ phase: 'write', completedAt: null })])
    const wrapper = await render()

    expect(wrapper.findAll('[data-testid="retro-past"]')).toHaveLength(0)
    expect(wrapper.text()).toContain('None yet.')
  })

  it('refetches the open-actions count when an action’s item changes anywhere', async () => {
    vi.useFakeTimers()
    vi.mocked(listRetros)
      .mockResolvedValueOnce([summary({ actionCount: 2, openActionCount: 2 })])
      .mockResolvedValue([summary({ actionCount: 2, openActionCount: 1 })])
    const wrapper = await render()
    expect(wrapper.find('[data-testid="retro-actions-open"]').text()).toBe(
      '2 actions, 2 still open',
    )

    // Closing the item says nothing about retros: the list counts open actions from items, so
    // any item push refetches it.
    handlers.get('item.changed')!({
      id: 'i1',
      key: 'WEB-12',
      actorId: 'u-ann',
      changedFields: ['stateId'],
    })
    await vi.advanceTimersByTimeAsync(REALTIME_MAX_WAIT_MS)
    await flushPromises()

    expect(listRetros).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[data-testid="retro-actions-open"]').text()).toBe(
      '2 actions, 1 still open',
    )
  })
})

describe('exporting a retro', () => {
  async function render(phase: RetroPhase) {
    vi.mocked(getRetro).mockResolvedValue(board(phase))
    const router = appRouter()
    await router.push('/o/acme/p/WEB/teams/t1/retros/r1')
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      global: global(router),
    })
    await flushPromises()
    return wrapper
  }

  it.each(['discuss', 'done'] as const)(
    'offers Markdown and CSV downloads in %s',
    async (phase) => {
      const wrapper = await render(phase)

      const markdown = wrapper.find('[data-testid="retro-export-md"]')
      const csv = wrapper.find('[data-testid="retro-export-csv"]')
      expect(markdown.attributes('href')).toBe('/api/v1/orgs/acme/retros/r1/export?format=md')
      expect(csv.attributes('href')).toBe('/api/v1/orgs/acme/retros/r1/export?format=csv')
      expect(markdown.attributes()).toHaveProperty('download')
      expect(csv.attributes()).toHaveProperty('download')
    },
  )

  it.each(['setup', 'write', 'group', 'vote'] as const)('offers none in %s', async (phase) => {
    const wrapper = await render(phase)

    expect(wrapper.find('[data-testid="retro-export"]').exists()).toBe(false)
  })

  it('builds same-origin links under the API', () => {
    expect(retroExportHref('acme', 'r9', 'csv')).toBe(
      '/api/v1/orgs/acme/retros/r9/export?format=csv',
    )
  })
})
