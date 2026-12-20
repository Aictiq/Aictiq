import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { nextTick } from 'vue'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  getRetro,
  groupRetroCard,
  retroKey,
  renameRetroGroup,
  ungroupRetroCard,
  type RetroBoard,
  type RetroCard,
  type RetroGroup,
} from '@/api/retros'
import { retroColumnEntries, retroGroupTargets } from '@/lib/retro'
import { ApiError, ConflictError } from '@/utils/api'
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
  groupRetroCard: vi.fn(),
  ungroupRetroCard: vi.fn(),
  renameRetroGroup: vi.fn(),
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
const deploys: RetroGroup = {
  id: 'g1',
  columnId: 'c1',
  title: 'Deploys',
  votes: null,
  myVotes: 0,
  version: 4,
}
/** Column 1: k1 and k2 grouped as "Deploys", then k3 on its own; column 2: k4. */
const grouping = (overrides: Partial<RetroBoard> = {}): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'group',
  facilitator: person,
  isAnonymous: true,
  hideCardsWhileWriting: true,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: false, canHandOff: false, readOnlyReason: 'none' },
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
      cards: [card('k4', { columnId: 'c2' })],
    },
  ],
  groups: [deploys],
  ranking: null,
  version: 7,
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

describe('laying out a column', () => {
  it('puts each group where its first card is, its cards in the server’s order', () => {
    const board = grouping()
    const entries = retroColumnEntries(board.columns[0]!, board.groups)
    expect(
      entries.map((x) =>
        x.kind === 'group' ? `${x.group.title}: ${x.cards.map((c) => c.id)}` : x.card.id,
      ),
    ).toEqual(['Deploys: k1,k2', 'k3'])
  })

  it('offers every other group once and every card on its own as a target', () => {
    const board = grouping()
    const entries = retroColumnEntries(board.columns[0]!, board.groups)
    const of = (id: string) =>
      retroGroupTargets(
        board.columns[0]!.cards.find((x) => x.id === id)!,
        entries,
      ).map((x) => `${x.label} -> ${x.target.id}`)
    expect(of('k3')).toEqual(['Group: Deploys -> k1'])
    expect(of('k1')).toEqual(['Card k3 -> k3'])
    const untitled = retroColumnEntries(board.columns[0]!, [{ ...deploys, title: '' }])
    expect(retroGroupTargets(card('k3'), untitled)[0]!.label).toBe('Group: Untitled group')
  })
})

describe('grouping cards', () => {
  it('shows each group under its title with its cards', async () => {
    const wrapper = await render(grouping())

    const group = wrapper.find('[data-testid="retro-group"]')
    expect(group.find('[data-testid="retro-group-title"]').text()).toBe('Deploys')
    expect(group.findAll('[data-testid="retro-card"]').map((x) => x.text())).toEqual([
      expect.stringContaining('Card k1'),
      expect.stringContaining('Card k2'),
    ])
    expect(wrapper.find('[data-testid="retro-grouping-hint"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('groups a card dragged onto another of its column, with the groups it saw', async () => {
    vi.mocked(groupRetroCard).mockResolvedValue(grouping())
    const wrapper = await render(grouping())

    const k3 = cardEl(wrapper, 'Card k3')
    expect(k3.attributes('draggable')).toBe('true')
    await k3.trigger('dragstart')
    await cardEl(wrapper, 'Card k1').trigger('dragover')
    await cardEl(wrapper, 'Card k1').trigger('drop')
    await flushPromises()

    expect(groupRetroCard).toHaveBeenCalledWith(
      'acme',
      'r1',
      expect.objectContaining({ id: 'k3', groupId: null }),
      expect.objectContaining({ id: 'k1', groupId: 'g1' }),
    )
    wrapper.unmount()
  })

  it('does not group across columns or with a card of the same group', async () => {
    const wrapper = await render(grouping())

    await cardEl(wrapper, 'Card k3').trigger('dragstart')
    await cardEl(wrapper, 'Card k4').trigger('drop')
    await cardEl(wrapper, 'Card k1').trigger('dragstart')
    await cardEl(wrapper, 'Card k2').trigger('drop')
    await flushPromises()

    expect(groupRetroCard).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('takes a grouped card dropped on its column’s free space out of its group', async () => {
    vi.mocked(ungroupRetroCard).mockResolvedValue(grouping())
    const wrapper = await render(grouping())

    await cardEl(wrapper, 'Card k2').trigger('dragstart')
    await nextTick()
    const zone = wrapper.find('[data-testid="retro-ungroup-zone"]')
    expect(zone.text()).toContain('Drop here to take the card out of its group')
    await zone.trigger('drop')
    await flushPromises()

    expect(ungroupRetroCard).toHaveBeenCalledWith(
      'acme',
      'r1',
      expect.objectContaining({ id: 'k2', groupId: 'g1' }),
    )
    expect(wrapper.find('[data-testid="retro-ungroup-zone"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('groups and ungroups from the keyboard with the "Group with" menu', async () => {
    vi.mocked(groupRetroCard).mockResolvedValue(grouping())
    vi.mocked(ungroupRetroCard).mockResolvedValue(grouping())
    const wrapper = await render(grouping())
    const open = async (text: string) => {
      await cardEl(wrapper, text)
        .find('[aria-label="Group with…"]')
        .trigger('keydown', { key: 'Enter' })
      await nextTick()
      return [...document.querySelectorAll<HTMLElement>('[role="menuitem"]')]
    }

    const forK3 = await open('Card k3')
    expect(forK3.map((x) => x.textContent?.trim())).toEqual(['Group: Deploys'])
    forK3[0]!.click()
    await flushPromises()
    expect(groupRetroCard).toHaveBeenCalledWith(
      'acme',
      'r1',
      expect.objectContaining({ id: 'k3' }),
      expect.objectContaining({ id: 'k1' }),
    )

    const forK2 = await open('Card k2')
    expect(forK2.map((x) => x.textContent?.trim())).toEqual(['Card k3', 'Remove from group'])
    forK2[1]!.click()
    await flushPromises()
    expect(ungroupRetroCard).toHaveBeenCalledWith(
      'acme',
      'r1',
      expect.objectContaining({ id: 'k2', groupId: 'g1' }),
    )
    wrapper.unmount()
  })

  it('renames a group on the version it showed, trimmed', async () => {
    vi.mocked(renameRetroGroup).mockResolvedValue(
      grouping({ groups: [{ ...deploys, title: 'Releases', version: 5 }] }),
    )
    const wrapper = await render(grouping())

    await wrapper.find('[aria-label="Edit group title"]').trigger('click')
    const input = wrapper.find('input[aria-label="Group title"]')
    await input.setValue('  Releases ')
    await wrapper.find('[data-testid="retro-group"] form').trigger('submit')
    await flushPromises()

    expect(renameRetroGroup).toHaveBeenCalledWith('acme', 'r1', 'g1', 'Releases', 4)
    expect(wrapper.find('[data-testid="retro-group-title"]').text()).toBe('Releases')
    wrapper.unmount()
  })

  it('refetches the board when someone regrouped the cards in the meantime', async () => {
    vi.mocked(groupRetroCard).mockRejectedValue(
      new ConflictError(409, 'The cards were regrouped in the meantime.'),
    )
    const wrapper = await render(grouping())
    expect(getRetro).toHaveBeenCalledTimes(1)

    await cardEl(wrapper, 'Card k3').trigger('dragstart')
    await cardEl(wrapper, 'Card k1').trigger('drop')
    await flushPromises()

    expect(getRetro).toHaveBeenCalledTimes(2)
    wrapper.unmount()
  })

  it('waits for one regroup before the "Group with" menu offers another', async () => {
    let answer: (board: RetroBoard) => void = () => {}
    vi.mocked(groupRetroCard).mockReturnValue(new Promise((resolve) => (answer = resolve)))
    const wrapper = await render(grouping())
    const menus = () => wrapper.findAll('[aria-label="Group with…"]')

    await cardEl(wrapper, 'Card k3').trigger('dragstart')
    await cardEl(wrapper, 'Card k1').trigger('drop')
    await flushPromises()
    expect(menus()).toHaveLength(4)
    expect(menus().every((x) => x.attributes('disabled') !== undefined)).toBe(true)

    answer(grouping())
    await flushPromises()
    expect(menus().every((x) => x.attributes('disabled') === undefined)).toBe(true)
    wrapper.unmount()
  })

  it('ignores a file dropped on the column while a grouped card is armed', async () => {
    const wrapper = await render(grouping())

    await cardEl(wrapper, 'Card k2').trigger('dragstart')
    await nextTick()
    await wrapper
      .find('[data-testid="retro-ungroup-zone"]')
      .trigger('drop', { dataTransfer: { types: ['Files'], getData: () => '' } })
    await flushPromises()

    expect(ungroupRetroCard).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('drops a drag whose card a refetch has moved, and one that ended anywhere', async () => {
    const wrapper = await render(grouping())
    const zone = () => wrapper.find('[data-testid="retro-ungroup-zone"]')

    await cardEl(wrapper, 'Card k2').trigger('dragstart')
    await nextTick()
    expect(zone().exists()).toBe(true)
    const [first, second] = grouping().columns
    client.setQueryData(
      retroKey('acme', 'r1'),
      grouping({
        columns: [
          { ...first!, cards: first!.cards.map((x) => ({ ...x, groupId: null })) },
          second!,
        ],
        groups: [],
      }),
    )
    await flushPromises()
    expect(zone().exists()).toBe(false)

    client.setQueryData(retroKey('acme', 'r1'), grouping())
    await flushPromises()
    await cardEl(wrapper, 'Card k2').trigger('dragstart')
    await nextTick()
    expect(zone().exists()).toBe(true)
    document.dispatchEvent(new Event('dragend'))
    await nextTick()
    expect(zone().exists()).toBe(false)
    wrapper.unmount()
  })

  it('closes the title form and refetches when the group is gone, or grouping is over', async () => {
    vi.mocked(renameRetroGroup).mockRejectedValue(new ApiError(404, 'Not found.'))
    const wrapper = await render(grouping())

    await wrapper.find('[aria-label="Edit group title"]').trigger('click')
    await wrapper.find('input[aria-label="Group title"]').setValue('Releases')
    await wrapper.find('[data-testid="retro-group"] form').trigger('submit')
    await flushPromises()
    expect(wrapper.find('input[aria-label="Group title"]').exists()).toBe(false)
    expect(getRetro).toHaveBeenCalledTimes(2)

    await wrapper.find('[aria-label="Edit group title"]').trigger('click')
    expect(wrapper.find('input[aria-label="Group title"]').exists()).toBe(true)
    client.setQueryData(retroKey('acme', 'r1'), grouping({ phase: 'vote' }))
    await flushPromises()
    expect(wrapper.find('input[aria-label="Group title"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('freezes the groups from Vote on, and for anyone who cannot take part', async () => {
    for (const retro of [
      grouping({ phase: 'vote' }),
      grouping({
        viewer: {
          canParticipate: false,
          isFacilitator: false,
          canHandOff: false,
          readOnlyReason: 'none',
        },
      }),
    ]) {
      const wrapper = await render(retro)
      expect(wrapper.find('[data-testid="retro-group-title"]').text()).toBe('Deploys')
      expect(cardEl(wrapper, 'Card k3').attributes('draggable')).toBeUndefined()
      expect(wrapper.find('[aria-label="Group with…"]').exists()).toBe(false)
      expect(wrapper.find('[aria-label="Edit group title"]').exists()).toBe(false)
      expect(wrapper.find('[data-testid="retro-grouping-hint"]').exists()).toBe(false)
      await cardEl(wrapper, 'Card k3').trigger('dragstart')
      await cardEl(wrapper, 'Card k1').trigger('drop')
      await flushPromises()
      expect(groupRetroCard).not.toHaveBeenCalled()
      wrapper.unmount()
    }
  })
})
