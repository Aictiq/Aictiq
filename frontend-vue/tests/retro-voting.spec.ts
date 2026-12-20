import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  getRetro,
  setRetroVote,
  updateRetroSettings,
  type RetroBoard,
  type RetroCard,
  type RetroGroup,
} from '@/api/retros'
import {
  canAddRetroVote,
  retroRankedEntries,
  retroVoteLimitsProblem,
  retroVotesLeftText,
} from '@/lib/retro'
import { ConflictError } from '@/utils/api'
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
  listRetroActions: vi.fn(async () => ({ actions: [], previousRetro: null, previous: [] })),
  setRetroVote: vi.fn(),
  updateRetroSettings: vi.fn(),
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
const card = (id: string, overrides: Partial<RetroCard> = {}): RetroCard => ({
  id,
  columnId: 'c1',
  groupId: null,
  text: `Card ${id}`,
  author: null,
  mine: false,
  canEdit: false,
  votes: null,
  myVotes: 0,
  version: 0,
  ...overrides,
})
const deploys = (overrides: Partial<RetroGroup> = {}): RetroGroup => ({
  id: 'g1',
  columnId: 'c1',
  title: 'Deploys',
  votes: null,
  myVotes: 0,
  version: 4,
  ...overrides,
})
/** Column 1: k1 and k2 grouped as "Deploys", then k3 on its own; column 2: k4. */
const voting = (
  overrides: Partial<RetroBoard> = {},
  cards: Partial<Record<'k1' | 'k2' | 'k3' | 'k4', Partial<RetroCard>>> = {},
  group: Partial<RetroGroup> = {},
): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'vote',
  facilitator: person,
  isAnonymous: true,
  hideCardsWhileWriting: true,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 4, totalsVisible: false },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: false, canHandOff: false, readOnlyReason: 'none' },
  columns: [
    {
      id: 'c1',
      name: 'Went well',
      position: 0,
      cardCount: 3,
      cards: [
        card('k1', { groupId: 'g1', ...cards.k1 }),
        card('k3', { myVotes: 1, ...cards.k3 }),
        card('k2', { groupId: 'g1', ...cards.k2 }),
      ],
    },
    {
      id: 'c2',
      name: 'To improve',
      position: 1,
      cardCount: 1,
      cards: [card('k4', { columnId: 'c2', ...cards.k4 })],
    },
  ],
  groups: [deploys(group)],
  ranking: null,
  version: 7,
  createdAt: '2030-01-01T00:00:00Z',
  ...overrides,
})
/** Discuss, not anonymous: k4 (by Alice) has 3, the group 2 (k1 by Bob), k3 none. */
const discussing = (overrides: Partial<RetroBoard> = {}) =>
  voting(
    {
      phase: 'discuss',
      isAnonymous: false,
      voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 4, totalsVisible: true },
      ranking: [
        { groupId: null, cardId: 'k4', votes: 3 },
        { groupId: 'g1', cardId: null, votes: 2 },
        { groupId: null, cardId: 'k3', votes: 0 },
      ],
      ...overrides,
    },
    {
      k1: { votes: 0, author: { ...person, id: 'u-bob', displayName: 'Bob' } },
      k2: { votes: 0 },
      k3: { votes: 0, myVotes: 0 },
      k4: { votes: 3, author: { ...person, displayName: 'Alice' } },
    },
    { votes: 2 },
  )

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

async function render(retro: RetroBoard) {
  vi.mocked(getRetro).mockResolvedValue(retro)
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
const cardEl = (wrapper: Wrapper, text: string) =>
  wrapper.findAll('[data-testid="retro-card"]').find((x) => x.text().includes(text))!
const filledDots = (el: ReturnType<Wrapper['find']>) =>
  el.findAll('[data-testid="retro-vote-dot"]').filter((x) => x.attributes('data-filled') === 'true')
    .length

describe('the voting rules', () => {
  it('checks the limits the way the server does', () => {
    expect(retroVoteLimitsProblem(5, 3)).toBeNull()
    expect(retroVoteLimitsProblem(20, 20)).toBeNull()
    expect(retroVoteLimitsProblem(0, 1)).toContain('1 to 20 votes')
    expect(retroVoteLimitsProblem(21, 1)).toContain('1 to 20 votes')
    expect(retroVoteLimitsProblem(4, 5)).toContain('most votes on one card')
    expect(retroVoteLimitsProblem(4, 0)).toContain('most votes on one card')
    expect(retroVoteLimitsProblem(2.5, 1)).not.toBeNull()
  })

  it('says how many votes are left', () => {
    expect(retroVotesLeftText(5)).toBe('5 votes left')
    expect(retroVotesLeftText(1)).toBe('1 vote left')
    expect(retroVotesLeftText(0)).toBe('No votes left')
  })

  it('adds a vote only with votes left and under the per-target limit', () => {
    expect(canAddRetroVote(voting(), 2)).toBe(true)
    expect(canAddRetroVote(voting(), 3)).toBe(false)
    const spent = voting({
      voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 0, totalsVisible: false },
    })
    expect(canAddRetroVote(spent, 0)).toBe(false)
  })

  it('reads the ranking as groups with their cards and cards with their columns', () => {
    const entries = retroRankedEntries(discussing())
    expect(
      entries.map((x) =>
        x.kind === 'group'
          ? `${x.group.title} [${x.cards.map((c) => c.id)}] ${x.column.name} ${x.votes}`
          : `${x.card.id} ${x.column.name} ${x.votes}`,
      ),
    ).toEqual(['k4 To improve 3', 'Deploys [k1,k2] Went well 2', 'k3 Went well 0'])
    expect(retroRankedEntries(voting())).toEqual([])
  })
})

describe('voting', () => {
  it('shows the viewer their own dots and votes left, on groups and lone cards only', async () => {
    const wrapper = await render(voting())

    expect(wrapper.find('[data-testid="retro-votes-left"]').text()).toBe('4 votes left')
    expect(wrapper.find('[data-testid="retro-voting-hint"]').text()).toContain(
      'up to 3 votes on one card or group',
    )
    const group = wrapper.find('[data-testid="retro-group"]')
    expect(group.findAll('[data-testid="retro-vote-controls"]')).toHaveLength(1)
    expect(filledDots(group)).toBe(0)
    expect(filledDots(cardEl(wrapper, 'Card k3'))).toBe(1)
    expect(cardEl(wrapper, 'Card k1').find('[data-testid="retro-vote-controls"]').exists()).toBe(
      false,
    )
    expect(wrapper.find('[data-testid="retro-discuss-list"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('sets the new count on a card or a group and shows the board that comes back', async () => {
    vi.mocked(setRetroVote).mockResolvedValue(voting({}, { k3: { myVotes: 2 } }))
    const wrapper = await render(voting())

    await cardEl(wrapper, 'Card k3').find('[aria-label^="Vote for the card"]').trigger('click')
    await flushPromises()
    expect(setRetroVote).toHaveBeenCalledWith('acme', 'r1', { cardId: 'k3' }, 2)
    expect(filledDots(cardEl(wrapper, 'Card k3'))).toBe(2)

    await wrapper.find('[aria-label="Vote for the group Deploys"]').trigger('click')
    expect(setRetroVote).toHaveBeenLastCalledWith('acme', 'r1', { groupId: 'g1' }, 1)
    await flushPromises()
    expect(setRetroVote).toHaveBeenCalledTimes(2)
    await cardEl(wrapper, 'Card k3').find('[aria-label^="Take a vote back"]').trigger('click')
    expect(setRetroVote).toHaveBeenLastCalledWith('acme', 'r1', { cardId: 'k3' }, 1)
    wrapper.unmount()
  })

  it('holds every vote control while one vote is saving, so answers cannot cross', async () => {
    let answer: (board: RetroBoard) => void = () => {}
    vi.mocked(setRetroVote).mockImplementation(
      () => new Promise<RetroBoard>((resolve) => (answer = resolve)),
    )
    const wrapper = await render(voting())
    const buttons = () => wrapper.findAll('[data-testid="retro-vote-controls"] button')

    await wrapper.find('[aria-label="Vote for the group Deploys"]').trigger('click')
    expect(buttons().every((x) => x.attributes('disabled') !== undefined)).toBe(true)
    await cardEl(wrapper, 'Card k3').find('[aria-label^="Vote for the card"]').trigger('click')
    expect(setRetroVote).toHaveBeenCalledTimes(1)

    answer(voting({}, {}, { myVotes: 1 }))
    await flushPromises()
    expect(
      cardEl(wrapper, 'Card k3').find('[aria-label^="Vote for the card"]').attributes('disabled'),
    ).toBeUndefined()
    wrapper.unmount()
  })

  it('offers no more votes than are left or allowed on one target', async () => {
    const wrapper = await render(
      voting(
        { voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 0, totalsVisible: false } },
        { k3: { myVotes: 3 } },
        { myVotes: 2 },
      ),
    )
    expect(wrapper.find('[data-testid="retro-votes-left"]').text()).toBe('No votes left')
    const add = wrapper.findAll('[aria-label^="Vote for"]')
    expect(add).toHaveLength(3)
    expect(add.every((x) => x.attributes('disabled') !== undefined)).toBe(true)
    expect(
      wrapper.find('[aria-label^="Take a vote back from the card"]').attributes('disabled'),
    ).toBeUndefined()
    wrapper.unmount()
  })

  it('refetches the board when a vote is refused as over the limit', async () => {
    vi.mocked(setRetroVote).mockRejectedValue(
      new ConflictError(409, 'That is more votes than the retrospective allows.'),
    )
    const wrapper = await render(voting())
    expect(getRetro).toHaveBeenCalledTimes(1)
    await wrapper.find('[aria-label="Vote for the group Deploys"]').trigger('click')
    await flushPromises()
    expect(getRetro).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('shows no vote controls to someone who cannot take part', async () => {
    const wrapper = await render(
      voting({
        voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: null, totalsVisible: false },
        viewer: {
          canParticipate: false,
          isFacilitator: false,
          canHandOff: false,
          readOnlyReason: 'none',
        },
      }),
    )
    expect(wrapper.find('[data-testid="retro-vote-controls"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-votes-left"]').exists()).toBe(false)
    wrapper.unmount()
  })
})

describe('discussing', () => {
  it('lists groups and cards by votes, most first, with totals only', async () => {
    const wrapper = await render(discussing())

    const rows = wrapper.findAll('[data-testid="retro-ranked"]')
    expect(rows.map((x) => x.find('[data-testid="retro-ranked-votes"]').text())).toEqual([
      '3 votes',
      '2 votes',
      '0 votes',
    ])
    expect(rows[0]!.text()).toContain('Card k4')
    expect(rows[0]!.text()).toContain('To improve')
    expect(rows[0]!.text()).toContain('Alice')
    expect(rows[1]!.text()).toContain('Deploys')
    expect(rows[1]!.text()).toContain('Card k1')
    expect(rows[1]!.text()).toContain('Card k2')
    expect(rows[2]!.text()).toContain('Card k3')
    expect(wrapper.find('[data-testid="retro-vote-controls"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-votes-left"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('names the author of every card, grouped or not, unless the retro is anonymous', async () => {
    const named = await render(discussing())
    expect(named.findAll('[data-testid="retro-ranked-author"]').map((x) => x.text())).toEqual([
      'Alice',
      '(Bob)',
    ])
    named.unmount()

    const anonymous = await render(discussing({ isAnonymous: true }))
    expect(anonymous.find('[data-testid="retro-ranked-author"]').exists()).toBe(false)
    expect(anonymous.text()).not.toContain('Alice')
    anonymous.unmount()
  })
})

describe('preparing the vote limits', () => {
  const preparing = (overrides: Partial<RetroBoard> = {}) =>
    voting({
      phase: 'setup',
      columns: [],
      groups: [],
      voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
      viewer: {
        canParticipate: true,
        isFacilitator: true,
        canHandOff: true,
        readOnlyReason: 'none',
      },
      ...overrides,
    })

  it('lets the facilitator set both limits before writing starts', async () => {
    vi.mocked(updateRetroSettings).mockResolvedValue(
      preparing({
        voting: { votesPerPerson: 8, maxPerTarget: 2, remaining: 8, totalsVisible: false },
        version: 8,
      }),
    )
    const wrapper = await render(preparing())
    const limits = wrapper.find('[data-testid="retro-vote-limits"]')
    const [perPerson, perTarget] = limits.findAll('input')
    const save = () => limits.findAll('button').find((x) => x.text() === 'Save limits')!

    expect(save().attributes('disabled')).toBeDefined()
    await perPerson!.setValue('8')
    await perTarget!.setValue('9')
    expect(limits.find('[role="alert"]').text()).toContain('most votes on one card')
    expect(save().attributes('disabled')).toBeDefined()
    await perTarget!.setValue('2')
    expect(save().attributes('disabled')).toBeUndefined()
    await limits.find('form').trigger('submit')
    await flushPromises()

    expect(updateRetroSettings).toHaveBeenCalledWith(
      'acme',
      'r1',
      { votesPerPerson: 8, maxVotesPerTarget: 2 },
      7,
    )
    expect((perPerson!.element as HTMLInputElement).value).toBe('8')
    wrapper.unmount()
  })

  it('is not offered to anyone but the facilitator', async () => {
    const wrapper = await render(
      preparing({
        viewer: {
          canParticipate: true,
          isFacilitator: false,
          canHandOff: false,
          readOnlyReason: 'none',
        },
      }),
    )
    expect(wrapper.find('[data-testid="retro-vote-limits"]').exists()).toBe(false)
    wrapper.unmount()
  })
})
