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

function mountLinks(canUpdate: boolean) {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/:pathMatch(.*)*', component: { template: '<div />' } }],
  })
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return mount(RetroSummaryLinks, {
    props: { slug: 'acme', projectKey: 'WEB', retroId: 'r1', canUpdate },
    global: { plugins: [router, [VueQueryPlugin, { queryClient }]] },
  })
}

describe('a done retro’s wiki summary', () => {
  beforeEach(() => {
    setActivePinia(createPinia())
    vi.useFakeTimers({ shouldAdvanceTime: true })
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.resetAllMocks()
  })

  it('links to the page once it is written, looking again until it is there', async () => {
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
    const calls = vi.mocked(getRetroWikiPage).mock.calls.length
    await vi.advanceTimersByTimeAsync(9000)
    expect(vi.mocked(getRetroWikiPage).mock.calls.length).toBe(calls)
  })

  it('stops looking after a while when the page never comes', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(null)
    mountLinks(false)
    await flushPromises()
    await vi.advanceTimersByTimeAsync(40_000)
    const calls = vi.mocked(getRetroWikiPage).mock.calls.length
    expect(calls).toBeLessThanOrEqual(12)
    await vi.advanceTimersByTimeAsync(30_000)
    expect(vi.mocked(getRetroWikiPage).mock.calls.length).toBe(calls)
  })

  it('offers "Update summary" to the facilitator only, and asks the server to rewrite the page', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(page)
    vi.mocked(updateRetroSummary).mockResolvedValue(undefined)
    const others = mountLinks(false)
    await flushPromises()
    expect(others.find('[data-testid="retro-summary-update"]').exists()).toBe(false)

    const wrapper = mountLinks(true)
    await flushPromises()
    const before = vi.mocked(getRetroWikiPage).mock.calls.length
    await wrapper.get('[data-testid="retro-summary-update"]').trigger('click')
    await flushPromises()
    expect(updateRetroSummary).toHaveBeenCalledWith('acme', 'r1')
    // The page is looked up again while the workers rewrite it.
    await vi.advanceTimersByTimeAsync(3000)
    expect(vi.mocked(getRetroWikiPage).mock.calls.length).toBeGreaterThan(before + 1)
    expect(
      wrapper.get('[data-testid="retro-summary-update"]').attributes('disabled'),
    ).toBeUndefined()
  })

  it('keeps the button usable when the update is refused', async () => {
    vi.mocked(getRetroWikiPage).mockResolvedValue(page)
    vi.mocked(updateRetroSummary).mockRejectedValue(new ApiError(409, 'Not done'))
    const wrapper = mountLinks(true)
    await flushPromises()
    await wrapper.get('[data-testid="retro-summary-update"]').trigger('click')
    await flushPromises()
    expect(updateRetroSummary).toHaveBeenCalledTimes(1)
    expect(
      wrapper.get('[data-testid="retro-summary-update"]').attributes('disabled'),
    ).toBeUndefined()
  })
})

describe('the retro-completed notification kind', () => {
  it('has a label but is no personal setting: only shared channels get it', () => {
    expect(notificationKindLabel('retroCompleted')).toBe('Retro completed')
    expect(notificationKinds).not.toContain('retroCompleted')
  })
})
