import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import {
  getRetro,
  listRetroActions,
  type RetroAction,
  type RetroActions,
  type RetroBoard,
} from '@/api/retros'
import {
  getSprintReport,
  getTeamVelocity,
  type SprintReport,
  type TeamVelocity,
} from '@/api/sprints'
import { getTeam, type Team } from '@/api/teams'
import { retroVelocityComparison } from '@/lib/retro'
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
}))
vi.mock('@/api/sprints', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/sprints')>()),
  getSprintReport: vi.fn(),
  getTeamVelocity: vi.fn(),
}))
vi.mock('@/api/teams', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/teams')>()),
  getTeam: vi.fn(),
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
const writing = (overrides: Partial<RetroBoard> = {}): RetroBoard => ({
  id: 'r3',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's3',
  sprintName: 'Sprint 9',
  sprintState: 'completed',
  phase: 'write',
  facilitator: fay,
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
  ],
  groups: [],
  ranking: null,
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
  stateName: 'In progress',
  stateCategory: 'active',
  assignee: bob,
  dueDate: '2030-02-01',
  sprintId: null,
  cardId: 'k4',
  groupId: null,
  createdAt: '2030-01-01T00:00:00Z',
  ...overrides,
})
const report = (overrides: Partial<SprintReport> = {}): SprintReport => ({
  sprintId: 's3',
  state: 'completed',
  outcome: {
    committedItems: 6,
    committedPoints: 20,
    completedItems: 5,
    completedPoints: 18,
    carriedOverItems: 1,
    carriedOverPoints: 3,
  },
  addedAfterStartItems: 2,
  addedAfterStartPoints: 5,
  removedAfterStartItems: 1,
  removedAfterStartPoints: 2,
  cancelledItems: 1,
  items: [],
  ...overrides,
})
const velocityLine = (sprintId: string, completedPoints: number) => ({
  sprintId,
  sprintName: sprintId,
  startsOn: '2030-01-01',
  endsOn: '2030-01-15',
  committedPoints: completedPoints,
  completedPoints,
})
/** The retro's own sprint (s3, 18 points) is in the window; the other two average 12. */
const velocity: TeamVelocity = {
  sprints: [velocityLine('s3', 18), velocityLine('s2', 10), velocityLine('s1', 14)],
  averageVelocity: 14,
  rollingAverageVelocity: 14,
  forecast: null,
}

let client: QueryClient
beforeEach(() => {
  setActivePinia(createPinia())
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  vi.mocked(getSprintReport).mockResolvedValue(report())
  vi.mocked(getTeamVelocity).mockResolvedValue(velocity)
  vi.mocked(getTeam).mockResolvedValue({ estimationUnit: 'points' } as Team)
})
afterEach(() => {
  client.clear()
  vi.clearAllMocks()
  document.body.innerHTML = ''
})

async function render(retro: RetroBoard, actions: Partial<RetroActions> = {}) {
  vi.mocked(getRetro).mockResolvedValue(retro)
  vi.mocked(listRetroActions).mockResolvedValue({
    actions: [],
    previousRetro: null,
    previous: [],
    ...actions,
  })
  const wrapper = mount(RetroView, {
    props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r3' },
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

const previousRetro = { id: 'r2', sprintId: 's2', sprintName: 'Sprint 8' }

describe('the velocity comparison', () => {
  it("leaves the retro's own sprint out of the team average", () => {
    expect(retroVelocityComparison('s3', 18, velocity.sprints)).toEqual({
      points: 18,
      average: 12,
      sprintCount: 2,
      difference: 6,
    })
  })

  it("falls back to the sprint's velocity line when no outcome was recorded", () => {
    expect(retroVelocityComparison('s2', null, velocity.sprints)).toMatchObject({
      points: 10,
      average: 16,
      difference: -6,
    })
  })

  it('has no points for a running sprint and no average without another sprint', () => {
    expect(retroVelocityComparison('s4', null, velocity.sprints)).toEqual({
      points: null,
      average: 14,
      sprintCount: 3,
      difference: null,
    })
    expect(retroVelocityComparison('s3', 18, [velocityLine('s3', 18)])).toEqual({
      points: 18,
      average: null,
      sprintCount: 0,
      difference: null,
    })
  })
})

describe('previous actions', () => {
  it('say so when they could not be loaded', async () => {
    vi.mocked(getRetro).mockResolvedValue(writing())
    vi.mocked(listRetroActions).mockRejectedValue(new Error('down'))
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r3' },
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
    expect(wrapper.get('[data-testid="retro-previous-error"]').text()).toBe(
      "The previous retro's actions could not be loaded.",
    )
    expect(wrapper.find('[data-testid="retro-previous-link"]').exists()).toBe(false)
  })

  it("open the board in every phase with each item's key, live state and owner", async () => {
    const wrapper = await render(writing(), {
      previousRetro,
      previous: [action(), action({ id: 'a2', itemKey: 'WEB-43', assignee: null, dueDate: null })],
    })
    const section = wrapper.get('[data-testid="retro-previous-actions"]')
    expect(section.text()).toContain('Previous actions')
    expect(section.text()).toContain('(2 open)')
    expect(section.get('[data-testid="retro-previous-link"]').text()).toBe(
      'From the Sprint 8 retro',
    )
    const rows = section.findAll('[data-testid="retro-previous-action"]')
    expect(rows).toHaveLength(2)
    expect(rows[0]!.text()).toContain('WEB-42')
    expect(rows[0]!.text()).toContain('In progress')
    expect(rows[0]!.text()).toContain('Bob Builder')
    expect(rows[0]!.text()).toContain('Due 2030-02-01')
    expect(rows[1]!.text()).toContain('Unassigned')
    expect(rows[0]!.get('a').attributes('href')).toContain('/WEB-42')
    // Above the board, not inside it.
    expect(
      wrapper
        .get('[data-testid="retro-board"]')
        .find('[data-testid="retro-previous-actions"]')
        .exists(),
    ).toBe(false)
  })

  it('collapse and expand', async () => {
    const wrapper = await render(writing({ phase: 'setup' }), {
      previousRetro,
      previous: [action()],
    })
    const toggle = wrapper.get('[data-testid="retro-previous-toggle"]')
    expect(toggle.attributes('aria-expanded')).toBe('true')
    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.get('#retro-previous-list').isVisible()).toBe(false)
    await toggle.trigger('click')
    expect(wrapper.get('#retro-previous-list').isVisible()).toBe(true)
  })

  it("say so in a line when nothing is left open, and show nothing for a team's first retro", async () => {
    const closed = await render(writing(), { previousRetro, previous: [] })
    expect(closed.get('[data-testid="retro-previous-actions"]').text()).toContain(
      'Everything from last time is done or dropped.',
    )
    closed.unmount()
    client.clear()

    const first = await render(writing(), { previousRetro: null, previous: [] })
    expect(first.find('[data-testid="retro-previous-actions"]').exists()).toBe(false)
  })
})

describe('sprint facts', () => {
  it('show the recorded outcome and velocity against the average of the other sprints', async () => {
    const wrapper = await render(writing())
    const facts = wrapper.get('[data-testid="retro-sprint-facts"]')
    const lines = facts.findAll('[data-testid="retro-fact"]').map((x) => x.text())
    expect(lines).toEqual([
      'Committed6 items · 20 pts',
      'Completed5 items · 18 pts',
      'Added mid-sprint2 items · 5 pts',
      'Removed mid-sprint1 item · 2 pts',
      'Carried over1 item · 3 pts',
      'Cancelled1 item',
    ])
    expect(facts.find('[data-testid="retro-facts-provisional"]').exists()).toBe(false)
    const velocityText = facts.get('[data-testid="retro-facts-velocity"]').text()
    expect(velocityText).toContain('18 pts completed, 6 above')
    expect(velocityText).toContain('Team average 12 pts over 2 other sprints.')
  })

  it("share the sprint page's report and velocity queries", async () => {
    await render(writing())
    expect(client.getQueryData(['sprint-report', 'acme', 's3', 'sprint'])).toEqual(report())
    expect(client.getQueryData(['acme', 't1', 'sprint', 'velocity'])).toEqual(velocity)
    expect(getTeamVelocity).toHaveBeenCalledWith('acme', 't1', 6)
  })

  it('for a running sprint show only what the report has, and say what is recorded when it completes', async () => {
    vi.mocked(getSprintReport).mockResolvedValue(
      report({
        sprintId: 's4',
        state: 'active',
        outcome: {
          committedItems: 4,
          committedPoints: 13,
          completedItems: null,
          completedPoints: null,
          carriedOverItems: null,
          carriedOverPoints: null,
        },
      }),
    )
    const wrapper = await render(writing({ sprintId: 's4', sprintState: 'active' }))
    const facts = wrapper.get('[data-testid="retro-sprint-facts"]')
    expect(facts.get('[data-testid="retro-facts-provisional"]').text()).toBe(
      'The sprint is still running. Completed and carried-over work are recorded when it completes.',
    )
    const labels = facts.findAll('[data-testid="retro-fact"] dt').map((x) => x.text())
    expect(labels).toEqual(['Committed', 'Added mid-sprint', 'Removed mid-sprint', 'Cancelled'])
    const velocityText = facts.get('[data-testid="retro-facts-velocity"]').text()
    expect(velocityText).not.toContain('completed,')
    expect(velocityText).toContain('Team average 14 pts over 3 other sprints.')
  })

  it('for a team in hours leave out zero points and say velocity counts points', async () => {
    vi.mocked(getTeam).mockResolvedValue({ estimationUnit: 'hours' } as Team)
    const zero = { committedItems: 6, committedPoints: 0, completedItems: 5, completedPoints: 0 }
    vi.mocked(getSprintReport).mockResolvedValue(
      report({
        outcome: { ...zero, carriedOverItems: 1, carriedOverPoints: 0 },
        addedAfterStartPoints: 0,
        removedAfterStartPoints: 0,
      }),
    )
    vi.mocked(getTeamVelocity).mockResolvedValue({
      ...velocity,
      sprints: [velocityLine('s3', 0), velocityLine('s2', 0)],
    })
    const wrapper = await render(writing())
    const facts = wrapper.get('[data-testid="retro-sprint-facts"]')
    expect(facts.text()).not.toContain('pts')
    expect(facts.get('[data-testid="retro-facts-velocity"]').text()).toContain(
      'Velocity counts story points, and this team estimates in hours.',
    )
  })

  it('compare velocity for a team in hours that did count points', async () => {
    vi.mocked(getTeam).mockResolvedValue({ estimationUnit: 'hours' } as Team)
    const wrapper = await render(writing())
    expect(wrapper.get('[data-testid="retro-facts-velocity"]').text()).toContain(
      'Team average 12 pts over 2 other sprints.',
    )
  })

  it('show no velocity and no points until the team is known', async () => {
    vi.mocked(getTeam).mockReturnValue(new Promise(() => {}))
    const wrapper = await render(writing())
    const facts = wrapper.get('[data-testid="retro-sprint-facts"]')
    expect(facts.find('[data-testid="retro-facts-velocity"]').exists()).toBe(false)
    expect(facts.find('[data-testid="retro-fact"]').exists()).toBe(false)
  })
})
