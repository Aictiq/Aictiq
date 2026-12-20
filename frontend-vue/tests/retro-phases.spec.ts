import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import { getRetro, moveRetroPhase, setRetroTimer, type RetroBoard } from '@/api/retros'
import { RETRO_THROTTLE_MS } from '@/composables/useProjectRealtime'
import { createServerClock, SERVER_CLOCK_SAMPLE_TTL_MS } from '@/composables/useServerClock'
import {
  formatRetroCountdown,
  nextRetroPhase,
  retroTimerRemaining,
  skippedRetroPhases,
} from '@/lib/retro'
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
vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  getRetro: vi.fn(),
  moveRetroPhase: vi.fn(),
  setRetroTimer: vi.fn(),
}))

const SERVER_NOW = '2030-01-01T10:00:00.000Z'
const serverMs = Date.parse(SERVER_NOW)
const person = { id: 'u-fay', displayName: 'Fay Facilitator', avatarKey: null, isAgent: false }
const facilitator = {
  canParticipate: true,
  isFacilitator: true,
  canHandOff: true,
  readOnlyReason: 'none' as const,
}
const participant = { ...facilitator, isFacilitator: false, canHandOff: false }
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
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: false },
  timer: null,
  serverNow: SERVER_NOW,
  viewer: facilitator,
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

let client: QueryClient

beforeEach(() => {
  handlers.clear()
  setActivePinia(createPinia())
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
})
afterEach(() => {
  client.clear()
  vi.useRealTimers()
  vi.clearAllMocks()
  document.body.innerHTML = ''
})

async function render(overrides: Partial<RetroBoard> = {}) {
  vi.mocked(getRetro).mockResolvedValue(board(overrides))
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
      stubs: {
        AppShell: { template: '<div><slot /></div>' },
        Teleport: { template: '<div><slot /></div>' },
      },
    },
  })
  await flushPromises()
  return wrapper
}
type Wrapper = Awaited<ReturnType<typeof render>>
const button = (wrapper: Wrapper, text: string) =>
  wrapper.findAll('button').find((b) => b.text().trim() === text)
const timerText = (wrapper: Wrapper) => wrapper.find('[data-testid="retro-timer"]').text()

describe('the server clock', () => {
  it('takes the server time as stamped halfway through the request', () => {
    const clock = createServerClock(() => 50_000)
    // Sent at 10 000, answered at 10 400: the server said 70 000 at about 10 200.
    clock.sample(new Date(70_000).toISOString(), 10_000, 10_400)

    expect(clock.offset.value).toBe(59_800)
    expect(clock.now()).toBe(109_800)
  })

  it('keeps the reading from the fastest request until it grows old', () => {
    const clock = createServerClock()
    clock.sample(new Date(100_000).toISOString(), 0, 100)
    // Slower, so less certain: ignored.
    clock.sample(new Date(500_000).toISOString(), 1_000, 1_900)
    expect(clock.offset.value).toBe(99_950)
    // Faster: taken.
    clock.sample(new Date(200_000).toISOString(), 2_000, 2_020)
    expect(clock.offset.value).toBe(197_990)
    // Slower but the best is stale, so the device clock may have been corrected since.
    const later = 2_020 + SERVER_CLOCK_SAMPLE_TTL_MS
    clock.sample(new Date(later + 1_000).toISOString(), later - 200, later)
    expect(clock.offset.value).toBe(1_100)
  })

  it('ignores a reading it cannot use', () => {
    const clock = createServerClock()
    clock.sample('not a date', 0, 10)
    clock.sample(new Date(5_000).toISOString(), 10, 0)
    expect(clock.offset.value).toBe(0)
  })
})

describe('retro phase and timer rules', () => {
  it('knows the next phase and which phases a move skips', () => {
    expect(nextRetroPhase('setup')).toBe('write')
    expect(nextRetroPhase('discuss')).toBe('done')
    expect(nextRetroPhase('done')).toBeNull()
    expect(skippedRetroPhases('write', 'group')).toEqual([])
    expect(skippedRetroPhases('write', 'discuss')).toEqual(['group', 'vote'])
  })

  it('counts whole seconds down to the end and stops at zero', () => {
    const endsAt = new Date(serverMs + 300_000).toISOString()
    expect(retroTimerRemaining(endsAt, serverMs)).toBe(300)
    expect(retroTimerRemaining(endsAt, serverMs + 400)).toBe(300)
    expect(retroTimerRemaining(endsAt, serverMs + 299_001)).toBe(1)
    expect(retroTimerRemaining(endsAt, serverMs + 301_000)).toBe(0)
    expect(formatRetroCountdown(300)).toBe('5:00')
    expect(formatRetroCountdown(65)).toBe('1:05')
    expect(formatRetroCountdown(0)).toBe('0:00')
  })
})

describe('the phase bar', () => {
  it('shows every phase with the current one marked, and moves the facilitator to the next', async () => {
    vi.mocked(moveRetroPhase).mockResolvedValue(board({ phase: 'group', version: 8 }))
    const wrapper = await render()

    const steps = wrapper.findAll('[data-testid="retro-phase-bar"] li').map((li) => li.text())
    expect(steps).toEqual(['Prepare', 'Write', 'Group', 'Vote', 'Discuss', 'Done'])
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Write')

    await button(wrapper, 'Next: Group')!.trigger('click')
    await flushPromises()
    expect(moveRetroPhase).toHaveBeenCalledWith('acme', 'r1', 'group', 7)
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Group')
    expect(button(wrapper, 'Next: Vote')).toBeDefined()
    wrapper.unmount()
  })

  it('asks before skipping a phase, and moves only once confirmed', async () => {
    vi.mocked(moveRetroPhase).mockResolvedValue(board({ phase: 'discuss', version: 8 }))
    const wrapper = await render()

    await button(wrapper, 'Discuss')!.trigger('click')
    await flushPromises()
    const dialog = wrapper.get('[role="dialog"]')
    expect(dialog.text()).toContain('Skip to Discuss?')
    expect(dialog.text()).toContain('This skips Group, Vote.')
    expect(moveRetroPhase).not.toHaveBeenCalled()

    await button(wrapper, 'Cancel')!.trigger('click')
    await flushPromises()
    expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
    expect(moveRetroPhase).not.toHaveBeenCalled()

    await button(wrapper, 'Discuss')!.trigger('click')
    await flushPromises()
    await button(wrapper, 'Skip to Discuss')!.trigger('click')
    await flushPromises()
    expect(moveRetroPhase).toHaveBeenCalledWith('acme', 'r1', 'discuss', 7)
    expect(wrapper.find('[role="dialog"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('asks before finishing, then shows the retro as read-only', async () => {
    vi.mocked(moveRetroPhase).mockResolvedValue(
      board({ phase: 'done', version: 8, viewer: { ...facilitator, readOnlyReason: 'done' } }),
    )
    const wrapper = await render({ phase: 'discuss' })

    await button(wrapper, 'Next: Done')!.trigger('click')
    await flushPromises()
    expect(wrapper.get('[role="dialog"]').text()).toContain('Finish the retro?')
    await button(wrapper, 'Finish the retro')!.trigger('click')
    await flushPromises()

    expect(moveRetroPhase).toHaveBeenCalledWith('acme', 'r1', 'done', 7)
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Done')
    expect(wrapper.text()).toContain('This retro is done.')
    expect(wrapper.findAll('[data-testid="retro-phase-bar"] button')).toHaveLength(0)
    expect(wrapper.find('[data-testid="retro-timer"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('reloads the board when someone else moved the retro first', async () => {
    vi.mocked(moveRetroPhase).mockRejectedValue(new ConflictError(409, 'Conflict'))
    const wrapper = await render()
    vi.mocked(getRetro).mockResolvedValue(board({ phase: 'vote', version: 9 }))

    await button(wrapper, 'Next: Group')!.trigger('click')
    await flushPromises()

    expect(getRetro).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Vote')
    wrapper.unmount()
  })

  it('gives everyone but the facilitator the phases and no way to move them', async () => {
    const wrapper = await render({ viewer: participant })

    expect(wrapper.find('[aria-current="step"]').text()).toBe('Write')
    expect(wrapper.findAll('[data-testid="retro-phase-bar"] button')).toHaveLength(0)
    expect(wrapper.find('[data-testid="retro-timer"]').exists()).toBe(false)
    wrapper.unmount()
  })

  it('leaves starting the retro to the column editor while preparing', async () => {
    const wrapper = await render({ phase: 'setup' })

    expect(wrapper.find('[aria-current="step"]').text()).toBe('Prepare')
    expect(wrapper.findAll('[data-testid="retro-phase-bar"] button')).toHaveLength(0)
    expect(button(wrapper, 'Start writing')).toBeDefined()
    wrapper.unmount()
  })
})

describe('the timer', () => {
  const running = (seconds = 300) => ({
    endsAt: new Date(serverMs + seconds * 1000).toISOString(),
    seconds,
  })

  it('counts down on the server clock, however wrong this device is, and never moves the phase', async () => {
    // This device runs two minutes ahead of the server.
    vi.useFakeTimers({ now: serverMs + 120_000 })
    const wrapper = await render({ viewer: participant, timer: running() })

    expect(timerText(wrapper)).toContain('5:00')
    await vi.advanceTimersByTimeAsync(61_000)
    expect(timerText(wrapper)).toContain('3:59')

    await vi.advanceTimersByTimeAsync(240_000)
    expect(wrapper.find('[role="status"]').text()).toBe("Time's up")
    expect(wrapper.find('[role="timer"]').exists()).toBe(false)
    expect(moveRetroPhase).not.toHaveBeenCalled()
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Write')
    wrapper.unmount()
  })

  it('lets the facilitator start a preset and stop it', async () => {
    vi.useFakeTimers({ now: serverMs })
    vi.mocked(setRetroTimer)
      .mockResolvedValueOnce(board({ timer: running(180), version: 8 }))
      .mockResolvedValueOnce(board({ timer: null, version: 9 }))
    const wrapper = await render()
    expect(button(wrapper, 'Stop')).toBeUndefined()

    await wrapper.get('[aria-label="Start a 3 minute timer"]').trigger('click')
    await flushPromises()
    expect(setRetroTimer).toHaveBeenCalledWith('acme', 'r1', 180, 7)
    expect(timerText(wrapper)).toContain('3:00')
    expect(['3 min', '5 min', '10 min'].every((label) => button(wrapper, label))).toBe(true)

    await button(wrapper, 'Stop')!.trigger('click')
    await flushPromises()
    expect(setRetroTimer).toHaveBeenLastCalledWith('acme', 'r1', null, 8)
    expect(wrapper.find('[role="timer"]').exists()).toBe(false)
    wrapper.unmount()
  })
})

describe('another client moving the retro', () => {
  it('shows the new phase within the realtime throttle', async () => {
    const wrapper = await render({ viewer: participant })
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Write')
    vi.mocked(getRetro).mockResolvedValue(
      board({ viewer: participant, phase: 'group', version: 8, timer: null }),
    )

    handlers.get('retro.changed')!({ id: 'r1', teamId: 't1', sprintId: 's1' })
    await new Promise((resolve) => setTimeout(resolve, RETRO_THROTTLE_MS + 20))
    await flushPromises()

    expect(getRetro).toHaveBeenCalledTimes(2)
    expect(wrapper.find('[aria-current="step"]').text()).toBe('Group')
    wrapper.unmount()
  })
})
