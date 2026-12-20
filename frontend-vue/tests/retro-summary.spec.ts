import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter } from 'vue-router'

import { updateRetroSummary } from '@/api/retros'
import { getRetroWikiPage, type WikiTreePage } from '@/api/wiki'
import RetroSummaryLinks from '@/components/retros/RetroSummaryLinks.vue'
import { ApiError } from '@/utils/api'
import { notificationKindLabel, notificationKinds } from '@/utils/notifications'

vi.mock('@/api/retros', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retros')>()),
  updateRetroSummary: vi.fn(),
}))
vi.mock('@/api/wiki', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/wiki')>()),
  getRetroWikiPage: vi.fn(),
}))

const page: WikiTreePage = {
  id: 'p1',
  slug: 'retro-sprint-7-core',
  title: 'Retro: Sprint 7 (Core)',
  parentId: 'retros',
  position: 0,
  updatedAt: '2030-01-01T10:00:00.000Z',
}

const SERVER_NOW = '2030-01-01T10:00:00.000Z'
const JUST_NOW = '2030-01-01T09:59:58.000Z'
const LONG_AGO = '2029-12-01T10:00:00.000Z'

function mountLinks(canUpdate: boolean, completedAt: string | null = JUST_NOW) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
  })
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return mount(RetroSummaryLinks, {
    props: {
      slug: 'acme',
      projectKey: 'WEB',
      retroId: 'r1',
      canUpdate,
      completedAt,
      serverNow: SERVER_NOW,
    },
    global: { plugins: [router, [VueQueryPlugin, { queryClient }]] },
  })
}

const lookups = () => vi.mocked(getRetroWikiPage).mock.calls.length

describe('a done retro’s wiki summary', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.useFakeTimers({ shouldAdvanceTime: true })
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.resetAllMocks()
  })

  it('links to the page once it is written after a close, looking again until it is there', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValueOnce(null).mockResolvedValue(page)
    const wrapper = mountLinks(false)
    await flushPromises()
    expect(wrapper.find('[data-testid="retro-summary-link"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('The wiki summary is being written.')

    await vi.advanceTimersByTimeAsync(3000)
    await flushPromises()
    const link = wrapper.get('[data-testid="retro-summary-link"]')
    expect(link.attributes('href')).toBe('/o/acme/p/WEB/wiki/p1/retro-sprint-7-core')
    expect(getRetroWikiPage).toHaveBeenCalledWith('acme', 'WEB', 'r1')
    // Found: no more lookups.
    const calls = lookups()
    await vi.advanceTimersByTimeAsync(9000)
    expect(lookups()).toBe(calls)
  })

  it('stops waiting two minutes after the close and then says nothing to others', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(null)
    const wrapper = mountLinks(false)
    await flushPromises()
    await vi.advanceTimersByTimeAsync(125_000)
    await flushPromises()
    const calls = lookups()
    expect(calls).toBeGreaterThan(30)
    expect(calls).toBeLessThanOrEqual(42)
    expect(wrapper.find('[data-testid="retro-summary-pending"]').exists()).toBe(false)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(lookups()).toBe(calls)
  })

  it('looks once for a retro closed long ago, and only the facilitator hears there is no page', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(null)
    const other = mountLinks(false, LONG_AGO)
    await flushPromises()
    expect(other.find('[data-testid="retro-summary-pending"]').exists()).toBe(false)
    expect(other.text()).toBe('')

    const facilitator = mountLinks(true, LONG_AGO)
    await flushPromises()
    expect(facilitator.get('[data-testid="retro-summary-pending"]').text()).toBe(
      'No wiki summary yet. Choose Update summary to write it.',
    )
    await vi.advanceTimersByTimeAsync(30_000)
    expect(lookups()).toBe(2)
  })

  it('offers "Update summary" to the facilitator only, and watches the page while it is rewritten', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(page)
    vi.mocked(updateRetroSummary).mockResolvedValue(undefined)
    const others = mountLinks(false, LONG_AGO)
    await flushPromises()
    expect(others.find('[data-testid="retro-summary-update"]').exists()).toBe(false)

    const wrapper = mountLinks(true, LONG_AGO)
    await flushPromises()
    const before = lookups()
    await wrapper.get('[data-testid="retro-summary-update"]').trigger('click')
    await flushPromises()
    expect(updateRetroSummary).toHaveBeenCalledWith('acme', 'r1')
    // The page is there, but it is looked up again while the workers rewrite it...
    await vi.advanceTimersByTimeAsync(6000)
    expect(lookups()).toBeGreaterThan(before + 2)
    // ...for a while only.
    await vi.advanceTimersByTimeAsync(30_000)
    const after = lookups()
    await vi.advanceTimersByTimeAsync(30_000)
    expect(lookups()).toBe(after)
    expect(
      wrapper.get('[data-testid="retro-summary-update"]').attributes('disabled'),
    ).toBeUndefined()
  })

  it('keeps the button usable when the update is refused', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(page)
    vi.mocked(updateRetroSummary).mockRejectedValue(new ApiError(409, 'Not done'))
    const wrapper = mountLinks(true, LONG_AGO)
    await flushPromises()
    await wrapper.get('[data-testid="retro-summary-update"]').trigger('click')
    await flushPromises()
    expect(updateRetroSummary).toHaveBeenCalledTimes(1)
    expect(
      wrapper.get('[data-testid="retro-summary-update"]').attributes('disabled'),
    ).toBeUndefined()
  })

  it('stops its wait when it goes away', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(null)
    const clear = vi.spyOn(globalThis, 'clearTimeout')
    const wrapper = mountLinks(false)
    await flushPromises()
    clear.mockClear()
    wrapper.unmount()
    expect(clear).toHaveBeenCalled()
    const calls = lookups()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(lookups()).toBe(calls)
  })
})

describe('the retro-completed notification kind', () => {
  it('has a label but is no personal setting: only shared channels get it', () => {
    expect(notificationKindLabel('retroCompleted')).toBe('Retro completed')
    expect(notificationKinds).not.toContain('retroCompleted')
  })
})
