import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin, type QueryKey } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { defineComponent, h } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'

import { getSubscription } from '@/api/billing'
import { getProject } from '@/api/projects'
import {
  addRetroCard,
  deleteRetroCard,
  editRetroCard,
  getRetro,
  listRetros,
  listRetroTemplates,
  moveRetroPhase,
  replaceRetroColumns,
  startRetro,
  updateRetroSettings,
  type RetroBoard,
  type RetroCard,
  type RetroSummary,
} from '@/api/retros'
import RetroStartDialog from '@/components/retros/RetroStartDialog.vue'
import { RETRO_THROTTLE_MS, useProjectRealtime } from '@/composables/useProjectRealtime'
import { useSprintRetros } from '@/composables/useSprintRetros'
import { canMoveRetro, hiddenCardCount, retroColumnsProblem } from '@/lib/retro'
import { ApiError, ConflictError } from '@/utils/api'
import RetroView from '@/views/RetroView.vue'

const handlers = vi.hoisted(() => new Map<string, (event: unknown) => void>())
const reconnected = vi.hoisted(() => ({ handler: null as null | (() => unknown) }))
vi.mock('@/utils/realtime', () => ({
  createHubConnection: () => ({
    state: 'Disconnected',
    on: (name: string, handler: (event: unknown) => void) => handlers.set(name, handler),
    onreconnected: (handler: () => unknown) => {
      reconnected.handler = handler
    },
    start: async () => {},
    stop: async () => {},
    invoke: async () => {},
  }),
}))
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  listRetroActions: vi.fn(async () => ({ actions: [], previousRetro: null, previous: [] })),
  listRetros: vi.fn(),
  startRetro: vi.fn(),
  listRetroTemplates: vi.fn(),
  replaceRetroColumns: vi.fn(),
  moveRetroPhase: vi.fn(),
  updateRetroSettings: vi.fn(),
  addRetroCard: vi.fn(),
  editRetroCard: vi.fn(),
  deleteRetroCard: vi.fn(),
}))
// The sprint facts beside the board read the sprint report, the team's velocity and the team.
vi.mock('@/api/sprints', async (original) =>
  (await import('./retroFactsMocks')).sprintsApi(await original()),
)
vi.mock('@/api/teams', async (original) =>
  (await import('./retroFactsMocks')).teamsApi(await original()),
)
const toastWarning = vi.hoisted(() => vi.fn())
vi.mock('@/composables/useToast', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/composables/useToast')>()
  return { ...actual, useToast: () => ({ ...actual.useToast(), warning: toastWarning }) }
})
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
  hideCardsWhileWriting: true,
  moodCheck: false,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: true, canHandOff: true, readOnlyReason: 'none' },
  columns: [
    { id: 'c1', name: 'Went well', position: 0, cardCount: 0, cards: [] },
    { id: 'c2', name: 'To improve', position: 1, cardCount: 0, cards: [] },
    { id: 'c3', name: 'Actions', position: 2, cardCount: 0, cards: [] },
  ],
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
  createdAt: '2030-01-02T09:00:00Z',
  completedAt: null,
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
      ['retros', 'acme', 't1', 'items'],
    ]
    const others: QueryKey[] = [
      ['retro', 'acme', 'r2'],
      ['retros', 'acme', 't2', 'items'],
      ['retro', 'other-org', 'r1'],
      ['acme', 't1', 'sprint', 'sprints'],
    ]
    for (const key of [...own, ...others]) client.setQueryData(key, 'cached')
    // Discussing: actions can change, so they refetch with the board.
    client.setQueryData(own[0]!, { phase: 'discuss' })
    const wrapper = mountRealtime()
    await flushPromises()

    handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    expect(invalidated(own[0]!)).toBe(false)
    await vi.advanceTimersByTimeAsync(RETRO_THROTTLE_MS)

    for (const key of own) expect(invalidated(key), JSON.stringify(key)).toBe(true)
    for (const key of others) expect(invalidated(key), JSON.stringify(key)).toBe(false)
    wrapper.unmount()
  })

  it('leaves the actions alone before Discuss, until a reconnect refreshes everything', async () => {
    vi.useFakeTimers()
    const actions: QueryKey = ['retro', 'acme', 'r1', 'actions', 'items']
    client.setQueryData(['retro', 'acme', 'r1'], { phase: 'write' })
    client.setQueryData(actions, 'cached')
    const wrapper = mountRealtime()
    await flushPromises()

    handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    await vi.advanceTimersByTimeAsync(RETRO_THROTTLE_MS)
    expect(invalidated(['retro', 'acme', 'r1'])).toBe(true)
    expect(invalidated(actions)).toBe(false)

    await reconnected.handler!()
    expect(invalidated(actions)).toBe(true)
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
    expect(wrapper.find('[data-testid="retro-columns-editor"]').exists()).toBe(true)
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

    api.choose({ id: 's-done', name: 'Sprint 8' })
    expect(api.choosing.value?.id).toBe('s-done')
    await api.start({ id: 's-done' }, 'mad-sad-glad')
    await flushPromises()

    expect(startRetro).toHaveBeenCalledWith('acme', 's-done', 'mad-sad-glad')
    expect(api.choosing.value).toBeNull()
    expect(appRouter.currentRoute.value.path).toBe('/o/acme/p/WEB/teams/t1/retros/r9')
    expect(client.getQueryData(['retro', 'acme', 'r9'])).toMatchObject({ id: 'r9' })
    wrapper.unmount()
  })
})

describe('retro rules', () => {
  it('moves phases forward only, skipping allowed, and nothing after done', () => {
    expect(canMoveRetro('setup', 'write')).toBe(true)
    expect(canMoveRetro('setup', 'discuss')).toBe(true)
    expect(canMoveRetro('group', 'write')).toBe(false)
    expect(canMoveRetro('vote', 'vote')).toBe(false)
    expect(canMoveRetro('done', 'done')).toBe(false)
  })

  it('accepts 2 to 6 distinct columns named with up to 60 characters', () => {
    expect(retroColumnsProblem(['Start', 'Stop'])).toBeNull()
    expect(retroColumnsProblem(['x'.repeat(60), ' Padded '])).toBeNull()
    expect(retroColumnsProblem(['Alone'])).toContain('2 to 6')
    expect(retroColumnsProblem(['1', '2', '3', '4', '5', '6', '7'])).toContain('2 to 6')
    expect(retroColumnsProblem(['Named', '  '])).toContain('needs a name')
    expect(retroColumnsProblem(['x'.repeat(61), 'Other'])).toContain('60')
    expect(retroColumnsProblem(['Same', 'same '])).toContain('same name')
  })
})

describe('preparing a retro', () => {
  async function render(overrides: Partial<RetroBoard> = {}) {
    vi.mocked(getRetro).mockResolvedValue(board(overrides))
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      global: {
        plugins: [router(), [VueQueryPlugin, { queryClient: client }]],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    await flushPromises()
    return wrapper
  }
  const button = (wrapper: Awaited<ReturnType<typeof render>>, text: string) =>
    wrapper.findAll('button').find((b) => b.text().includes(text))!

  it('saves the edited list in order, keeping ids, and starts writing only from saved columns', async () => {
    vi.mocked(replaceRetroColumns).mockImplementation(async (_slug, _id, columns) =>
      board({
        version: 8,
        columns: columns.map((c, position) => ({
          id: c.id ?? 'c-new',
          name: c.name,
          position,
          cardCount: 0,
          cards: [],
        })),
      }),
    )
    vi.mocked(moveRetroPhase).mockResolvedValue(board({ phase: 'write', version: 9 }))
    const wrapper = await render()
    const inputs = () => wrapper.findAll('[data-testid="retro-columns-editor"] input')

    await inputs()[0]!.setValue('Liked')
    await wrapper.find('[aria-label="Remove column 3"]').trigger('click')
    await button(wrapper, 'Add column').trigger('click')
    await inputs()[2]!.setValue('  Longed for ')
    await wrapper.find('[aria-label="Move column 2 up"]').trigger('click')
    expect(button(wrapper, 'Start writing').attributes('disabled')).toBeDefined()

    await wrapper.find('[data-testid="retro-columns-editor"] form').trigger('submit')
    await flushPromises()
    expect(replaceRetroColumns).toHaveBeenCalledWith(
      'acme',
      'r1',
      [{ id: 'c2', name: 'To improve' }, { id: 'c1', name: 'Liked' }, { name: 'Longed for' }],
      7,
    )

    expect(button(wrapper, 'Start writing').attributes('disabled')).toBeUndefined()
    await button(wrapper, 'Start writing').trigger('click')
    await flushPromises()
    expect(moveRetroPhase).toHaveBeenCalledWith('acme', 'r1', 'write', 8)
    expect(wrapper.find('[data-testid="retro-columns-editor"]').exists()).toBe(false)
    expect(wrapper.findAll('[data-testid="retro-column"]')).toHaveLength(3)
    wrapper.unmount()
  })

  it('saves against the version its rows came from, and takes the server’s columns when that is stale', async () => {
    const wrapper = await render()
    const inputs = () => wrapper.findAll('[data-testid="retro-columns-editor"] input')
    await inputs()[0]!.setValue('Mine')

    // Someone else's change arrives while these edits are unsaved: the edits stay.
    const theirs = board({
      version: 8,
      columns: [
        { id: 'c1', name: 'Theirs', position: 0, cardCount: 0, cards: [] },
        { id: 'c2', name: 'To improve', position: 1, cardCount: 0, cards: [] },
      ],
    })
    client.setQueryData(['retro', 'acme', 'r1'], theirs)
    await flushPromises()
    expect((inputs()[0]!.element as HTMLInputElement).value).toBe('Mine')

    vi.mocked(replaceRetroColumns).mockRejectedValue(
      new ConflictError(409, 'The retrospective was changed by someone else.', {
        type: 'https://aictiq.com/problems/conflict',
      }),
    )
    vi.mocked(getRetro).mockResolvedValue(theirs)
    await wrapper.find('[data-testid="retro-columns-editor"] form').trigger('submit')
    await flushPromises()

    expect(vi.mocked(replaceRetroColumns).mock.calls[0]![3]).toBe(7)
    expect(inputs().map((input) => (input.element as HTMLInputElement).value)).toEqual([
      'Theirs',
      'To improve',
    ])
    expect(toastWarning).toHaveBeenCalledWith(
      'Someone else changed the retro first.',
      expect.stringContaining('Your column edits were replaced'),
    )
    expect(button(wrapper, 'Start writing').attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })

  it('keeps 2 to 6 columns and refuses a blank name', async () => {
    const wrapper = await render()

    await wrapper.find('[aria-label="Remove column 3"]').trigger('click')
    expect(wrapper.find('[aria-label="Remove column 2"]').attributes('disabled')).toBeDefined()
    for (let i = 0; i < 4; i++) await button(wrapper, 'Add column').trigger('click')
    expect(button(wrapper, 'Add column').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[role="alert"]').text()).toContain('needs a name')
    expect(button(wrapper, 'Save columns').attributes('disabled')).toBeDefined()
    wrapper.unmount()
  })

  it('shows everyone else the columns while the facilitator prepares them', async () => {
    const wrapper = await render({
      viewer: {
        canParticipate: true,
        isFacilitator: false,
        canHandOff: false,
        readOnlyReason: 'none',
      },
    })

    expect(wrapper.find('[data-testid="retro-columns-editor"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-board"]').text()).toContain(
      'Fay Facilitator is preparing',
    )
    expect(wrapper.findAll('[data-testid="retro-column"]').map((c) => c.find('h2').text())).toEqual(
      ['Went well', 'To improve', 'Actions'],
    )
    wrapper.unmount()
  })
})

describe('the start dialog', () => {
  it('offers the built-in templates, the first chosen, and starts from the one picked', async () => {
    vi.mocked(listRetroTemplates).mockResolvedValue([
      {
        key: 'went-well',
        name: 'Went well / To improve / Actions',
        columns: ['Went well', 'To improve', 'Actions'],
      },
      { key: 'four-ls', name: '4Ls', columns: ['Liked', 'Learned', 'Lacked', 'Longed for'] },
    ])
    const wrapper = mount(RetroStartDialog, {
      props: { slug: 'acme', sprintName: 'Sprint 7', starting: false, open: true },
      global: { plugins: [[VueQueryPlugin, { queryClient: client }]] },
    })
    await flushPromises()

    const radios = wrapper.findAll('input[type="radio"]')
    expect(radios).toHaveLength(2)
    expect((radios[0]!.element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.text()).toContain('Liked · Learned · Lacked · Longed for')
    await radios[1]!.setValue()
    await wrapper.find('form').trigger('submit')
    expect(wrapper.emitted('start')).toEqual([['four-ls']])
    wrapper.unmount()
  })
})

describe('card privacy in Prepare', () => {
  it('lets the facilitator hide cards (on by default) and make them anonymous (off by default)', async () => {
    vi.mocked(getRetro).mockResolvedValue(board())
    vi.mocked(updateRetroSettings).mockResolvedValue(board({ isAnonymous: true, version: 8 }))
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      global: {
        plugins: [router(), [VueQueryPlugin, { queryClient: client }]],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    await flushPromises()
    const toggle = (label: string) => wrapper.find(`[role="switch"][aria-label="${label}"]`)

    expect(toggle('Hide cards while writing').attributes('aria-checked')).toBe('true')
    expect(toggle('Anonymous cards').attributes('aria-checked')).toBe('false')
    expect(wrapper.find('[data-testid="retro-hidden-badge"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="retro-anonymous"]').exists()).toBe(false)

    await toggle('Anonymous cards').trigger('click')
    await flushPromises()
    expect(updateRetroSettings).toHaveBeenCalledWith('acme', 'r1', { isAnonymous: true }, 7)
    expect(toggle('Anonymous cards').attributes('aria-checked')).toBe('true')
    expect(wrapper.find('[data-testid="retro-anonymous"]').text()).toBe('Anonymous cards')
    wrapper.unmount()
  })
})

describe('unsaved columns and the facilitator’s own settings', () => {
  it('saves unsaved column edits against the version a privacy change brought', async () => {
    vi.mocked(getRetro).mockResolvedValue(board())
    vi.mocked(updateRetroSettings).mockResolvedValue(board({ isAnonymous: true, version: 8 }))
    vi.mocked(replaceRetroColumns).mockResolvedValue(board({ isAnonymous: true, version: 9 }))
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      global: {
        plugins: [router(), [VueQueryPlugin, { queryClient: client }]],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    await flushPromises()

    await wrapper.findAll('[data-testid="retro-columns-editor"] input')[0]!.setValue('Liked')
    await wrapper.find('[role="switch"][aria-label="Anonymous cards"]').trigger('click')
    await flushPromises()
    await wrapper.find('[data-testid="retro-columns-editor"] form').trigger('submit')
    await flushPromises()

    expect(replaceRetroColumns).toHaveBeenCalledWith(
      'acme',
      'r1',
      [
        { id: 'c1', name: 'Liked' },
        { id: 'c2', name: 'To improve' },
        { id: 'c3', name: 'Actions' },
      ],
      8,
    )
    wrapper.unmount()
  })
})

describe('writing cards', () => {
  const card = (overrides: Partial<RetroCard> = {}): RetroCard => ({
    id: 'k1',
    columnId: 'c1',
    groupId: null,
    text: 'Pairing helped',
    author: { id: 'u-ana', displayName: 'Ana Author', avatarKey: null, isAgent: false },
    mine: true,
    canEdit: true,
    votes: null,
    myVotes: 0,
    version: 3,
    ...overrides,
  })
  const writing = (overrides: Partial<RetroBoard> = {}) =>
    board({
      phase: 'write',
      columns: [
        { id: 'c1', name: 'Went well', position: 0, cardCount: 3, cards: [card()] },
        { id: 'c2', name: 'To improve', position: 1, cardCount: 0, cards: [] },
      ],
      ...overrides,
    })
  async function render(retro: RetroBoard) {
    vi.mocked(getRetro).mockResolvedValue(retro)
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      global: {
        plugins: [router(), [VueQueryPlugin, { queryClient: client }]],
        stubs: { AppShell: { template: '<div><slot /></div>' } },
      },
    })
    await flushPromises()
    return wrapper
  }
  const columns = (wrapper: Awaited<ReturnType<typeof render>>) =>
    wrapper.findAll('[data-testid="retro-column"]')

  it('shows the viewer’s own cards and only a count of everyone else’s', async () => {
    const wrapper = await render(writing())

    const [first, second] = columns(wrapper)
    expect(first!.find('[data-testid="retro-card-count"]').text()).toBe('3')
    expect(first!.findAll('[data-testid="retro-card"]')).toHaveLength(1)
    expect(first!.find('[data-testid="retro-hidden-cards"]').text()).toContain(
      '2 cards from others, shown once the facilitator reveals them',
    )
    expect(second!.text()).toContain('No cards yet.')
    expect(wrapper.find('[data-testid="retro-writing-hint"]').text()).toContain(
      'Everyone else sees only how many there are',
    )
    wrapper.unmount()
  })

  it('adds a card with Enter, trimmed, and shows the board the server answers with', async () => {
    vi.mocked(addRetroCard).mockResolvedValue(
      writing({
        columns: [
          { id: 'c1', name: 'Went well', position: 0, cardCount: 3, cards: [card()] },
          {
            id: 'c2',
            name: 'To improve',
            position: 1,
            cardCount: 1,
            cards: [card({ id: 'k2', columnId: 'c2', text: 'Fewer meetings' })],
          },
        ],
      }),
    )
    const wrapper = await render(writing())

    const box = wrapper.find('textarea[aria-label="New card in To improve"]')
    await box.setValue('  Fewer meetings ')
    await box.trigger('keydown', { key: 'Enter' })
    await flushPromises()

    expect(addRetroCard).toHaveBeenCalledWith('acme', 'r1', 'c2', 'Fewer meetings')
    expect(columns(wrapper)[1]!.text()).toContain('Fewer meetings')
    expect((box.element as HTMLTextAreaElement).value).toBe('')
    wrapper.unmount()
  })

  it('lets the author edit and delete their card while writing', async () => {
    vi.mocked(editRetroCard).mockResolvedValue(writing())
    vi.mocked(deleteRetroCard).mockResolvedValue(writing())
    const wrapper = await render(writing())

    // Each button names its card, so a board of many cards is not a list of identical buttons.
    await wrapper.find('[aria-label="Edit the card “Pairing helped”"]').trigger('click')
    await wrapper.find('textarea[aria-label="Card text"]').setValue(' Pairing helped a lot ')
    await wrapper.find('[data-testid="retro-card"] form').trigger('submit')
    await flushPromises()
    expect(editRetroCard).toHaveBeenCalledWith('acme', 'r1', 'k1', 'Pairing helped a lot', 3)

    await wrapper.find('[aria-label="Delete the card “Pairing helped”"]').trigger('click')
    await flushPromises()
    expect(deleteRetroCard).toHaveBeenCalledWith('acme', 'r1', 'k1')
    wrapper.unmount()
  })

  it('names no author on an anonymous card and offers no edit on someone else’s', async () => {
    const wrapper = await render(
      writing({
        isAnonymous: true,
        hideCardsWhileWriting: false,
        columns: [
          {
            id: 'c1',
            name: 'Went well',
            position: 0,
            cardCount: 1,
            cards: [card({ author: null, mine: false, canEdit: false })],
          },
        ],
      }),
    )

    expect(wrapper.find('[data-testid="retro-card"]').text()).toContain('Pairing helped')
    expect(wrapper.find('[data-testid="retro-card-author"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label^="Edit the card"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-hidden-cards"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-hidden-badge"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-writing-hint"]').text()).toContain(
      'Everyone sees them as they are written',
    )
    wrapper.unmount()
  })

  it('offers the facilitator to reveal hidden cards from the phase bar, and nobody else', async () => {
    const wrapper = await render(writing())
    const bar = (w: typeof wrapper) =>
      w.findAll('[data-testid="retro-phase-bar"] button').map((b) => b.text())

    // Asking first and moving on are the phase bar's tests (retro-phases.spec.ts).
    expect(bar(wrapper)).toContain('Reveal cards')
    expect(bar(wrapper)).not.toContain('Next: Group')
    wrapper.unmount()

    // Cards shown while writing have nothing to reveal: an ordinary step.
    const shown = await render(writing({ hideCardsWhileWriting: false }))
    expect(bar(shown)).toContain('Next: Group')
    expect(bar(shown)).not.toContain('Reveal cards')
    shown.unmount()

    const guest = await render(
      writing({
        viewer: {
          canParticipate: false,
          isFacilitator: false,
          canHandOff: false,
          readOnlyReason: 'none',
        },
      }),
    )
    expect(bar(guest)).toEqual([])
    expect(guest.find('[data-testid="retro-card-composer"]').exists()).toBe(false)
    guest.unmount()
  })

  it('mentions hidden cards only while they are hidden', async () => {
    const wrapper = await render(writing({ hideCardsWhileWriting: false }))

    // A count ahead of the cards is a board between a push and its refetch, not a secret.
    expect(wrapper.find('[data-testid="retro-hidden-cards"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('counts the cards a viewer cannot see', () => {
    expect(
      hiddenCardCount({ id: 'c', name: 'C', position: 0, cardCount: 4, cards: [card()] }),
    ).toBe(3)
    expect(hiddenCardCount({ id: 'c', name: 'C', position: 0, cardCount: 0, cards: [] })).toBe(0)
  })
})
