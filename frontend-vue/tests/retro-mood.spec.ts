import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import { getRetroMood, retroMoodKey, setRetroMood, type RetroMood } from '@/api/retroMood'
import { getRetro, updateRetroSettings, type RetroBoard } from '@/api/retros'
import RetroMoodPrompt from '@/components/retros/RetroMoodPrompt.vue'
import RetroMoodResults from '@/components/retros/RetroMoodResults.vue'
import RetroPrivacySettings from '@/components/retros/RetroPrivacySettings.vue'
import { RETRO_THROTTLE_MS } from '@/composables/useProjectRealtime'
import { ConflictError } from '@/utils/api'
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
vi.mock('@/api/retroMood', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retroMood')>()),
  getRetroMood: vi.fn(),
  setRetroMood: vi.fn(),
}))
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  listRetroActions: vi.fn(async () => ({ actions: [], previousRetro: null, previous: [] })),
  updateRetroSettings: vi.fn(),
}))
vi.mock('@/api/sprints', async (original) =>
  (await import('./retroFactsMocks')).sprintsApi(await original()),
)
vi.mock('@/api/teams', async (original) =>
  (await import('./retroFactsMocks')).teamsApi(await original()),
)

const SERVER_NOW = '2030-01-01T10:00:00.000Z'
const person = { id: 'u-fay', displayName: 'Fay Facilitator', avatarKey: null, isAgent: false }
const facilitator = {
  canParticipate: true,
  isFacilitator: true,
  canHandOff: true,
  readOnlyReason: 'none' as const,
}
const participant = { ...facilitator, isFacilitator: false, canHandOff: false }
const guest = { ...participant, canParticipate: false }
const board = (overrides: Partial<RetroBoard> = {}): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'write',
  facilitator: person,
  isAnonymous: false,
  hideCardsWhileWriting: true,
  moodCheck: true,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
  timer: null,
  serverNow: SERVER_NOW,
  viewer: participant,
  columns: [
    { id: 'c1', name: 'Went well', position: 0, cardCount: 0, cards: [] },
    { id: 'c2', name: 'To improve', position: 1, cardCount: 0, cards: [] },
  ],
  groups: [],
  ranking: null,
  version: 7,
  createdAt: SERVER_NOW,
  ...overrides,
})
const mood = (overrides: Partial<RetroMood> = {}): RetroMood => ({
  enabled: true,
  open: true,
  voters: 0,
  myVoteCast: false,
  minVoters: 3,
  average: null,
  distribution: null,
  ...overrides,
})

let client: QueryClient

beforeEach(() => {
  handlers.clear()
  setActivePinia(createPinia())
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  client.clear()
  vi.clearAllMocks()
  document.body.innerHTML = ''
})

const global = () => ({
  plugins: [
    createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
    }),
    [VueQueryPlugin, { queryClient: client }] as [
      typeof VueQueryPlugin,
      { queryClient: QueryClient },
    ],
  ],
  stubs: {
    AppShell: { template: '<div><slot /></div>' },
    Teleport: { template: '<div><slot /></div>' },
  },
})

async function prompt(retro: RetroBoard) {
  const wrapper = mount(RetroMoodPrompt, {
    props: { slug: 'acme', retro },
    attachTo: document.body,
    global: global(),
  })
  await flushPromises()
  return wrapper
}
type Wrapper = Awaited<ReturnType<typeof prompt>>
const scale = (wrapper: Wrapper) => wrapper.findAll('[aria-label="Your score"] button[aria-label]')

describe('the mood prompt', () => {
  it('asks once, says only that the score is in, and lets the person pick again', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood({ voters: 1 }))
    vi.mocked(setRetroMood).mockResolvedValue(mood({ voters: 2, myVoteCast: true }))
    const wrapper = await prompt(board())

    expect(scale(wrapper).map((b) => b.attributes('aria-label'))).toEqual([
      '1 of 5: Rough',
      '2 of 5: Meh',
      '3 of 5: Okay',
      '4 of 5: Good',
      '5 of 5: Great',
    ])
    // Someone yet to score sees how many have, as everyone does.
    expect(wrapper.find('[data-testid="retro-mood-voters"]').text()).toBe(
      '1 person has scored so far.',
    )
    await wrapper.find('[aria-label="4 of 5: Good"]').trigger('click')
    await flushPromises()

    expect(setRetroMood).toHaveBeenCalledWith('acme', 'r1', 4)
    expect(scale(wrapper)).toHaveLength(0)
    const status = wrapper.find('[role="status"]').text()
    expect(status).toContain('Your mood score is in, anonymously.')
    expect(status).toContain('2 people have scored so far.')
    // The server never sends the score back, and nothing here keeps it either.
    expect(status).not.toContain('Good')

    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Change')!
      .trigger('click')
    expect(scale(wrapper)).toHaveLength(5)
    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Keep my score')!
      .trigger('click')
    expect(scale(wrapper)).toHaveLength(0)
    wrapper.unmount()
  })

  it('can be skipped, and asked again', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood())
    const wrapper = await prompt(board())

    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Skip')!
      .trigger('click')
    expect(scale(wrapper)).toHaveLength(0)
    expect(wrapper.text()).toContain('0 people have scored so far.')
    await wrapper
      .findAll('button')
      .find((b) => b.text() === 'Score the sprint')!
      .trigger('click')
    expect(scale(wrapper)).toHaveLength(5)
    expect(setRetroMood).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('offers no scale to someone who cannot take part', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood({ voters: 1 }))
    const wrapper = await prompt(board({ viewer: guest }))

    expect(scale(wrapper)).toHaveLength(0)
    expect(wrapper.find('[data-testid="retro-mood-voters"]').text()).toBe(
      'Mood check: 1 person has scored so far.',
    )
    expect(wrapper.findAll('button')).toHaveLength(0)
    wrapper.unmount()
  })

  it('shows nothing once the check has closed', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood({ open: false, voters: 4 }))
    const wrapper = await prompt(board())
    expect(wrapper.find('[data-testid="retro-mood-prompt"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('refetches the retro when the check closed under the person', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood())
    vi.mocked(setRetroMood).mockRejectedValue(new ConflictError(409, 'The mood check is not open.'))
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const wrapper = await prompt(board())

    await wrapper.find('[aria-label="3 of 5: Okay"]').trigger('click')
    await flushPromises()

    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['retro', 'acme', 'r1'] })
    wrapper.unmount()
  })
})

describe('the mood result', () => {
  async function results(value: RetroMood) {
    vi.mocked(getRetroMood).mockResolvedValue(value)
    const wrapper = mount(RetroMoodResults, {
      props: { slug: 'acme', retroId: 'r1' },
      global: global(),
    })
    await flushPromises()
    return wrapper
  }

  it('shows the average and how many gave each score, highest first', async () => {
    const wrapper = await results(
      mood({ open: false, voters: 3, average: 3.67, distribution: [0, 1, 0, 1, 1] }),
    )

    expect(wrapper.find('[data-testid="retro-mood-average"]').text()).toBe('3.7')
    expect(wrapper.text()).toContain('out of 5, from 3 scores')
    const rows = wrapper.findAll('li').map((row) =>
      row
        .findAll(':scope > span')
        .map((part) => part.text())
        .filter(Boolean)
        .join(' '),
    )
    expect(rows).toEqual(['5 Great 1', '4 Good 1', '3 Okay 0', '2 Meh 1', '1 Rough 0'])
    wrapper.unmount()
  })

  it('says only how many scored when too few did', async () => {
    const wrapper = await results(mood({ open: false, voters: 2 }))

    expect(wrapper.find('[data-testid="retro-mood-average"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-mood-hidden"]').text()).toContain(
      '2 people have scored. The result shows only when at least 3 people score',
    )
    wrapper.unmount()
  })

  it('shows nothing while the check is open or off', async () => {
    for (const value of [mood({ voters: 5 }), mood({ enabled: false, open: false })]) {
      const wrapper = await results(value)
      expect(wrapper.find('[data-testid="retro-mood-results"]').exists()).toBe(false)
      wrapper.unmount()
    }
  })
})

describe('the mood check setting', () => {
  it('is the facilitator’s switch in Prepare, and refreshes the mood check it changes', async () => {
    vi.mocked(updateRetroSettings).mockResolvedValue(
      board({ phase: 'setup', moodCheck: false, version: 8 }),
    )
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    const wrapper = mount(RetroPrivacySettings, {
      props: { slug: 'acme', retro: board({ phase: 'setup', viewer: facilitator }) },
      global: global(),
    })
    const toggle = wrapper.find('[role="switch"][aria-label="Mood check"]')
    expect(toggle.attributes('aria-checked')).toBe('true')
    expect(wrapper.text()).toContain('Turning it off clears the scores.')
    expect(wrapper.text()).toContain('how many gave each score; never who gave which.')

    await toggle.trigger('click')
    await flushPromises()

    expect(updateRetroSettings).toHaveBeenCalledWith('acme', 'r1', { moodCheck: false }, 7)
    expect(wrapper.emitted('changed')?.[0]?.[0]).toMatchObject({ moodCheck: false, version: 8 })
    expect(invalidate).toHaveBeenCalledWith({ queryKey: retroMoodKey('acme', 'r1') })
    wrapper.unmount()
  })
})

describe('the mood check on the retro page', () => {
  async function page(retro: RetroBoard) {
    vi.mocked(getRetro).mockResolvedValue(retro)
    const wrapper = mount(RetroView, {
      props: { slug: 'acme', projectKey: 'WEB', teamId: 't1', retroId: 'r1' },
      attachTo: document.body,
      global: global(),
    })
    await flushPromises()
    return wrapper
  }

  it('asks nothing of a retro without the check', async () => {
    const wrapper = await page(board({ moodCheck: false }))
    expect(wrapper.find('[data-testid="retro-mood-prompt"]').exists()).toBe(false)
    expect(getRetroMood).not.toHaveBeenCalled()
    wrapper.unmount()
  })

  it('asks while writing, and shows the result once a push says grouping started', async () => {
    vi.mocked(getRetroMood).mockResolvedValue(mood({ voters: 2 }))
    const wrapper = await page(board())
    expect(wrapper.find('[data-testid="retro-mood-prompt"]').exists()).toBe(true)

    vi.mocked(getRetro).mockResolvedValue(board({ phase: 'group', version: 8 }))
    vi.mocked(getRetroMood).mockResolvedValue(
      mood({ open: false, voters: 3, average: 4, distribution: [0, 0, 0, 3, 0] }),
    )
    handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    await new Promise((resolve) => setTimeout(resolve, RETRO_THROTTLE_MS + 20))
    await flushPromises()

    expect(wrapper.find('[data-testid="retro-mood-prompt"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-mood-average"]').text()).toBe('4.0')
    wrapper.unmount()
  })
})
