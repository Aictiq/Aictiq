import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createPinia, setActivePinia } from 'pinia'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'

import { searchOrganization } from '@/api/search'
import CommandPalette from '@/components/shell/CommandPalette.vue'
import { useCommandStore } from '@/composables/useCommands'
import { useOrganizationsStore } from '@/stores/organizations'
import SearchView from '@/views/SearchView.vue'

vi.mock('@/api/search', () => ({ searchOrganization: vi.fn() }))

const wikiHref = '/o/acme/p/OTHER/wiki/page-1/servers-and-network'
const view = { template: '<div />' }
let wrapper: VueWrapper
let router: Router

beforeEach(async () => {
  setActivePinia(createPinia())
  vi.mocked(searchOrganization).mockResolvedValue({
    items: [{ id: 'i1', key: 'PROJ-1', title: 'Move the server', snippet: 'a new room for the <mark>server</mark>', rank: 1 }],
    comments: [{ id: 'c1', itemKey: 'PROJ-2', itemTitle: 'Patch day', snippet: 'reboot the <mark>server</mark>', rank: 1 }],
    pages: [{
      id: 'page-1', projectId: 'p2', projectKey: 'OTHER', slug: 'servers-and-network',
      title: 'Servers and network', snippet: 'how we run every <mark>server</mark>', rank: 1,
    }],
  })
  useOrganizationsStore().select('acme')
  router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/board', component: view },
      { path: '/search', name: 'search', component: view },
      { path: '/o/:slug/p/:projectKey/wiki/:pageId?/:wikiSlug?', name: 'project-wiki', component: view },
    ],
  })
})

afterEach(() => {
  wrapper.unmount()
  vi.useRealTimers()
})

const control = (text: string) => {
  const found = wrapper.findAll('button, a').find((entry) => entry.text().includes(text))
  expect(found, `a control containing '${text}'`).toBeDefined()
  return found!
}

describe('search page', () => {
  beforeEach(async () => {
    await router.push('/search?q=server')
    wrapper = mount(SearchView, {
      global: { plugins: [router], stubs: { AppShell: { template: '<div><slot /></div>' } } },
    })
    await flushPromises()
  })

  it.each(['Move the server', 'a new room for the server'])('opens the item over the results from "%s"', async (text) => {
    await control(text).trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe('/search?q=server&item=PROJ-1')
  })

  it('opens a comment on its item, pointing at the comment, and Back returns to the results', async () => {
    await control('reboot the server').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe('/search?q=server&item=PROJ-2#comment-c1')

    router.back()
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe('/search?q=server')
    expect(searchOrganization).toHaveBeenCalledTimes(1)
  })

  it("links a page, title and snippet, to the wiki of the page's own project", async () => {
    const link = control('how we run every server')
    expect(link.text()).toContain('Servers and network')
    expect(link.attributes('href')).toBe(wikiHref)
    await link.trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe(wikiHref)
  })
})

describe('quick search', () => {
  const store = () => useCommandStore()

  beforeEach(async () => {
    // Not the clock: Vue ignores an event dated before its listener was attached.
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    await router.push('/board?team=t1')
    wrapper = mount(CommandPalette, { global: { plugins: [router] }, attachTo: document.body })
    store().show()
    store().query = 'server'
    await vi.advanceTimersByTimeAsync(200)
    vi.useRealTimers()
    await flushPromises()
  })

  it.each([
    ['an item', 'Move the server', '/board?team=t1&item=PROJ-1'],
    ['a comment', 'reboot the server', '/board?team=t1&item=PROJ-2#comment-c1'],
    ['a page', 'how we run every server', wikiHref],
    ['all results', 'View all results', '/search?q=server'],
  ])('opens %s directly and closes the palette', async (_name, text, path) => {
    await control(text).trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe(path)
    expect(store().open).toBe(false)
  })

  it('still opens the search page on Enter', async () => {
    await wrapper.get('input').trigger('keydown', { key: 'Enter' })
    await flushPromises()
    expect(router.currentRoute.value.fullPath).toBe('/search?q=server')
    expect(store().open).toBe(false)
  })

  it('stays open when a page is opened in a new tab', async () => {
    await control('how we run every server').trigger('click', { ctrlKey: true })
    await flushPromises()
    expect(router.currentRoute.value.path).toBe('/board')
    expect(store().open).toBe(true)
  })
})
