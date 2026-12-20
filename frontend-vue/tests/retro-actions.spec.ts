import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  addRetroAction,
  getRetro,
  listRetroActions,
  removeRetroAction,
  retroActionsKey,
  type RetroAction,
  type RetroBoard,
  type RetroCard,
} from '@/api/retros'
import { listProjectItems, type WorkItem } from '@/api/items'
import { touchesWorkData } from '@/lib/workQueries'
import {
  canRecordRetroActions,
  retroActionProblem,
  retroActionsFor,
  retroActionTitle,
  retroRankedEntries,
} from '@/lib/retro'
import { ValidationError } from '@/utils/api'
import RetroView from '@/views/RetroView.vue'

vi.mock('@/utils/realtime', () => ({
  createHubConnection: () => ({
    state: 'Disconnected',
    on: () => {},
    onreconnected: () => {},
    start: async () => {},
    stop: async () => {},
    invoke: async () => {},
  }),
}))
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  listRetroActions: vi.fn(),
  addRetroAction: vi.fn(),
  removeRetroAction: vi.fn(),
}))
// The sprint facts beside the board read the sprint report, the team's velocity and the team.
vi.mock('@/api/sprints', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/sprints')>()),
  getSprintReport: vi.fn(async () => ({
    sprintId: 's1',
    state: 'active',
    outcome: {
      committedItems: 3,
      committedPoints: 8,
      completedItems: null,
      completedPoints: null,
      carriedOverItems: null,
      carriedOverPoints: null,
    },
    addedAfterStartItems: 0,
    addedAfterStartPoints: 0,
    removedAfterStartItems: 0,
    removedAfterStartPoints: 0,
    cancelledItems: 0,
    items: [],
  })),
  getTeamVelocity: vi.fn(async () => ({
    sprints: [],
    averageVelocity: 0,
    rollingAverageVelocity: 0,
    forecast: null,
  })),
}))
vi.mock('@/api/teams', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/teams')>()),
  getTeam: vi.fn(async () => ({ estimationUnit: 'points' })),
}))
vi.mock('@/api/items', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/items')>()),
  listProjectItems: vi.fn(async () => ({ items: [], totalCount: 0, page: 1, pageSize: 25 })),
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

const fay = { id: 'u-fay', displayName: 'Fay Facilitator', avatarKey: null, isAgent: false }
const bob = { id: 'u-bob', displayName: 'Bob Builder', avatarKey: null, isAgent: false }
const card = (id: string, overrides: Partial<RetroCard> = {}): RetroCard => ({
  id,
  columnId: 'c1',
  groupId: null,
  text: `Card ${id}`,
  author: null,
  mine: false,
  canEdit: false,
  votes: 0,
  myVotes: 0,
  version: 0,
  ...overrides,
})
/** Discuss: k4 first (3 votes), then the "Deploys" group of k1 and k2, then k3. */
const discussing = (overrides: Partial<RetroBoard> = {}): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'discuss',
  facilitator: fay,
  isAnonymous: true,
  hideCardsWhileWriting: true,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: true },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: true, canHandOff: true, readOnlyReason: 'none' },
  columns: [
    {
      id: 'c1',
      name: 'Went well',
      position: 0,
      cardCount: 3,
      cards: [card('k1', { groupId: 'g1' }), card('k3'), card('k2', { groupId: 'g1' })],
    },
    {
      id: 'c2',
      name: 'To improve',
      position: 1,
      cardCount: 1,
      cards: [card('k4', { columnId: 'c2', text: 'Deploys\n  keep   failing', votes: 3 })],
    },
  ],
  groups: [{ id: 'g1', columnId: 'c1', title: 'Deploys', votes: 2, myVotes: 0, version: 4 }],
  ranking: [
    { groupId: null, cardId: 'k4', votes: 3 },
    { groupId: 'g1', cardId: null, votes: 2 },
    { groupId: null, cardId: 'k3', votes: 0 },
  ],
  version: 7,
  createdAt: '2030-01-01T00:00:00Z',
  ...overrides,
})
const action = (overrides: Partial<RetroAction> = {}): RetroAction => ({
  id: 'a1',
  itemId: 'i1',
  itemKey: 'WEB-42',
  type: 'story',
  title: 'Stabilise deploys',
  stateName: 'Active',
  stateCategory: 'active',
  assignee: bob,
  dueDate: '2030-02-01',
  sprintId: null,
  cardId: 'k4',
  groupId: null,
  createdAt: '2030-01-01T00:00:00Z',
  ...overrides,
})

let client: QueryClient
beforeEach(() => {
  setActivePinia(createPinia())
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  client.clear()
  vi.clearAllMocks()
  document.body.innerHTML = ''
})

async function render(retro: RetroBoard, actions: RetroAction[] = []) {
  vi.mocked(getRetro).mockResolvedValue(retro)
  vi.mocked(listRetroActions).mockResolvedValue({ actions, previousRetro: null, previous: [] })
  const wrapper = mount(RetroView, {
    props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
    attachTo: document.body,
    global: {
      plugins: [
        createRouter({
          history: createMemoryHistory(),
          routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
        }),
        [VueQueryPlugin, { queryClient: client }],
      ],
      stubs: { AppShell: { template: '<div><slot /></div>' } },
    },
  })
  await flushPromises()
  return wrapper
}
type Wrapper = Awaited<ReturnType<typeof render>>
const makeActionOn = async (wrapper: Wrapper, text: string) => {
  const entry = wrapper
    .findAll('[data-testid="retro-ranked"]')
    .find((x) => x.text().includes(text))!
  await entry.find('[data-testid="retro-make-action"]').trigger('click')
  return wrapper.find('[data-testid="retro-action-dialog"]')
}

describe('the action rules', () => {
  it('lets only the facilitator record actions, from Discuss on, while the project can change', () => {
    expect(canRecordRetroActions(discussing())).toBe(true)
    expect(
      canRecordRetroActions(
        discussing({
          phase: 'done',
          viewer: {
            canParticipate: false,
            isFacilitator: true,
            canHandOff: true,
            readOnlyReason: 'done',
          },
        }),
      ),
    ).toBe(true)
    expect(canRecordRetroActions(discussing({ phase: 'vote' }))).toBe(false)
    const viewer = discussing().viewer
    expect(canRecordRetroActions(discussing({ viewer: { ...viewer, isFacilitator: false } }))).toBe(
      false,
    )
    expect(
      canRecordRetroActions(discussing({ viewer: { ...viewer, readOnlyReason: 'archived' } })),
    ).toBe(false)
  })

  it('starts the title from the card text on one line, or the group title', () => {
    const entries = retroRankedEntries(discussing())
    expect(retroActionTitle(entries[0]!)).toBe('Deploys keep failing')
    expect(retroActionTitle(entries[1]!)).toBe('Deploys')
    const untitled = retroRankedEntries(
      discussing({ groups: [{ ...discussing().groups[0]!, title: '' }] }),
    )
    expect(retroActionTitle(untitled[1]!)).toBe('Card k1')
    expect(
      retroActionTitle({ ...entries[0]!, card: card('x', { text: 'a'.repeat(600) }) } as never),
    ).toHaveLength(500)
  })

  it('matches actions to the card or group they came from', () => {
    const entries = retroRankedEntries(discussing())
    const fromGroup = action({ id: 'a2', cardId: null, groupId: 'g1' })
    expect(retroActionsFor([action(), fromGroup], entries[0]!)).toEqual([action()])
    expect(retroActionsFor([action(), fromGroup], entries[1]!)).toEqual([fromGroup])
    expect(retroActionsFor([action(), fromGroup], entries[2]!)).toEqual([])
  })

  it('needs a title, and a parent for a task', () => {
    expect(retroActionProblem({ title: 'Fix it', type: 'story', parentKey: null })).toBeNull()
    expect(retroActionProblem({ title: '  ', type: 'story', parentKey: null })).toContain('title')
    expect(retroActionProblem({ title: 'Fix it', type: 'task', parentKey: null })).toContain(
      'story or bug',
    )
    expect(retroActionProblem({ title: 'Fix it', type: 'task', parentKey: 'WEB-1' })).toBeNull()
  })

  it('keeps the actions under the retro key and in reach of item changes', () => {
    const key = retroActionsKey('acme', 'r1')
    expect(key.slice(0, 3)).toEqual(['retro', 'acme', 'r1'])
    expect(touchesWorkData('acme')(key)).toBe(true)
  })
})

describe('recording actions', () => {
  it('lists each action with its key, live state and owner, and marks the line it came from', async () => {
    const wrapper = await render(discussing(), [action()])
    const row = wrapper.find('[data-testid="retro-action"]')
    expect(row.find('[data-testid="retro-action-key"]').attributes('href')).toBe(
      '/o/acme/p/WEB/items/WEB-42',
    )
    expect(row.text()).toContain('Stabilise deploys')
    expect(row.text()).toContain('Active')
    expect(row.find('[data-testid="retro-action-assignee"]').text()).toContain('Bob Builder')
    expect(row.text()).toContain('Due 2030-02-01')
    const chips = wrapper.findAll('[data-testid="retro-ranked-action"]')
    expect(chips.map((x) => x.text())).toEqual(['WEB-42'])
    wrapper.unmount()
  })

  it('makes a story from a card, prefilled, optionally in the next sprint', async () => {
    vi.mocked(addRetroAction).mockResolvedValue(action({ id: 'a9', itemKey: 'WEB-43' }))
    const wrapper = await render(discussing())
    const dialog = await makeActionOn(wrapper, 'keep')
    const title = dialog.find<HTMLInputElement>('[data-testid="retro-action-title"]')
    expect(title.element.value).toBe('Deploys keep failing')
    await dialog.find('[data-testid="retro-action-due"]').setValue('2030-02-01')
    await dialog.find('[data-testid="retro-action-next-sprint"]').setValue(true)
    await dialog.trigger('submit')
    await flushPromises()

    expect(addRetroAction).toHaveBeenCalledWith('acme', 'r1', {
      cardId: 'k4',
      title: 'Deploys keep failing',
      type: 'story',
      parentKey: undefined,
      assigneeId: undefined,
      dueDate: '2030-02-01',
      sprint: 'next',
    })
    expect(wrapper.find('[data-testid="retro-action-dialog"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('makes an action from a group, and a task only with a parent and never planned on its own', async () => {
    const wrapper = await render(discussing())
    const dialog = await makeActionOn(wrapper, 'Card k1')
    expect(dialog.find<HTMLInputElement>('[data-testid="retro-action-title"]').element.value).toBe(
      'Deploys',
    )
    await dialog.find('[data-testid="retro-action-task"]').setValue(true)
    expect(dialog.find('[data-testid="retro-action-parent"]').exists()).toBe(true)
    expect(
      dialog.find<HTMLInputElement>('[data-testid="retro-action-next-sprint"]').element.disabled,
    ).toBe(true)
    expect(dialog.find('[data-testid="retro-action-save"]').attributes('disabled')).toBeDefined()

    await dialog.find('[data-testid="retro-action-story"]').setValue(true)
    vi.mocked(addRetroAction).mockResolvedValue(action({ cardId: null, groupId: 'g1' }))
    await dialog.trigger('submit')
    await flushPromises()
    expect(vi.mocked(addRetroAction).mock.calls[0]![2]).toMatchObject({
      groupId: 'g1',
      type: 'story',
    })
    wrapper.unmount()
  })

  it('offers ten open stories and ten open bugs as a task parent', async () => {
    const items = (type: 'story' | 'bug') =>
      Array.from({ length: 15 }, (_, i) => ({
        id: `${type}${i}`,
        key: `WEB-${type}${i}`,
        type,
        title: `${type} ${i}`,
      }))
    vi.mocked(listProjectItems).mockImplementation(async (_slug, _key, options = {}) => {
      const page = options.filter?.startsWith('type:bug') ? items('bug') : items('story')
      return {
        items: page as unknown as WorkItem[],
        totalCount: page.length,
        page: 1,
        pageSize: 50,
      }
    })
    const wrapper = await render(discussing())
    const dialog = await makeActionOn(wrapper, 'Card k1')
    await dialog.find('[data-testid="retro-action-task"]').setValue(true)
    await flushPromises()

    const filters = vi.mocked(listProjectItems).mock.calls.map(([, , options]) => options?.filter)
    expect(filters).toEqual(
      expect.arrayContaining([
        'type:story state:proposed,active,resolved',
        'type:bug state:proposed,active,resolved',
      ]),
    )
    const offered = dialog
      .findAll('[data-testid="retro-action-parent"] li button')
      .map((x) => x.text())
    expect(offered.filter((x) => x.includes('story'))).toHaveLength(10)
    expect(offered.filter((x) => x.includes('bug'))).toHaveLength(10)
    wrapper.unmount()
    vi.mocked(listProjectItems).mockImplementation(async () => ({
      items: [],
      totalCount: 0,
      page: 1,
      pageSize: 25,
    }))
  })

  it("says the server's reasons in the dialog when it refuses", async () => {
    vi.mocked(addRetroAction).mockRejectedValue(
      new ValidationError(422, 'One or more validation errors occurred.', {
        errors: { sprint: ['The team has no planned sprint; plan one first.'] },
      }),
    )
    const wrapper = await render(discussing())
    const dialog = await makeActionOn(wrapper, 'keep')
    await dialog.find('[data-testid="retro-action-next-sprint"]').setValue(true)
    await dialog.trigger('submit')
    await flushPromises()
    expect(wrapper.find('[data-testid="retro-action-errors"]').text()).toContain(
      'no planned sprint',
    )
    expect(wrapper.find('[data-testid="retro-action-dialog"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('lets the facilitator unlink an action, and shows everyone else the list only', async () => {
    vi.mocked(removeRetroAction).mockResolvedValue(undefined)
    const wrapper = await render(discussing(), [action()])
    await wrapper.find('[aria-label="Unlink WEB-42 from this retro"]').trigger('click')
    await flushPromises()
    expect(removeRetroAction).toHaveBeenCalledWith('acme', 'r1', 'a1')
    wrapper.unmount()

    const viewer = discussing().viewer
    const member = await render(discussing({ viewer: { ...viewer, isFacilitator: false } }), [
      action(),
    ])
    expect(member.find('[data-testid="retro-make-action"]').exists()).toBe(false)
    expect(member.find('[aria-label="Unlink WEB-42 from this retro"]').exists()).toBe(false)
    expect(member.find('[data-testid="retro-action"]').exists()).toBe(true)
    member.unmount()
  })
})
