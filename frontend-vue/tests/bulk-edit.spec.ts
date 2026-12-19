import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { defineComponent, h, reactive } from 'vue'
import { afterEach, describe, expect, it, vi } from 'vitest'

import type { WorkItem } from '@/api/items'
import BulkActionBar from '@/components/common/BulkActionBar.vue'
import { useBulkEdit } from '@/composables/useBulkEdit'
import { pruneSelection, toggleSelection } from '@/lib/bulk-selection'
import { touchesWorkData } from '@/lib/workQueries'

const keys = ['A-1', 'A-2', 'A-3', 'A-4', 'A-5']
const none = { selected: new Set<string>(), anchor: null }

describe('toggleSelection', () => {
  it('toggles one row on a plain click and remembers it as the anchor', () => {
    const one = toggleSelection(none, keys, 'A-2', false)
    expect([...one.selected]).toEqual(['A-2'])
    expect(one.anchor).toBe('A-2')
    expect(toggleSelection(one, keys, 'A-2', false).selected.size).toBe(0)
  })

  it('selects every row between the anchor and a shift click, in either direction', () => {
    const start = toggleSelection(none, keys, 'A-2', false)
    expect([...toggleSelection(start, keys, 'A-4', true).selected].sort()).toEqual([
      'A-2',
      'A-3',
      'A-4',
    ])
    const back = toggleSelection(toggleSelection(none, keys, 'A-5', false), keys, 'A-3', true)
    expect([...back.selected].sort()).toEqual(['A-3', 'A-4', 'A-5'])
  })

  it('a shift click on a selected row clears the range instead', () => {
    const all = { selected: new Set(keys), anchor: 'A-1' }
    const cleared = toggleSelection(all, keys, 'A-3', true)
    expect([...cleared.selected].sort()).toEqual(['A-4', 'A-5'])
  })

  it('falls back to a plain toggle without an anchor that is still listed', () => {
    expect([...toggleSelection(none, keys, 'A-4', true).selected]).toEqual(['A-4'])
    const gone = { selected: new Set<string>(), anchor: 'B-9' }
    expect([...toggleSelection(gone, keys, 'A-4', true).selected]).toEqual(['A-4'])
  })
})

describe('pruneSelection', () => {
  it('drops rows that left the list and keeps the same object when nothing did', () => {
    const state = { selected: new Set(['A-1', 'A-3']), anchor: 'A-3' }
    expect(pruneSelection(state, keys)).toBe(state)
    const pruned = pruneSelection(state, ['A-1', 'A-2'])
    expect([...pruned.selected]).toEqual(['A-1'])
    expect(pruned.anchor).toBeNull()
  })
})

describe('touchesWorkData', () => {
  it('matches the lists, boards, sprint screens and the edited items, nothing else', () => {
    const touches = touchesWorkData('acme', ['A-1'])
    for (const key of [
      ['acme', 'PROJ', 'items', '', '', 'number:desc', 1],
      ['acme', 'team-1', 'items', 'backlog', '', '', {}],
      ['board', 'acme', 'PROJ', 'team-1'],
      ['board', 'acme', 'team-1'],
      ['acme', 'team-1', 'sprint', 'sprints'],
      ['acme', 'sprint-1', 'capacity'],
      ['acme', 'team-1', 'velocity'],
      ['burndown', 'acme', 'sprint-1', 'points', 'sprint'],
      ['taskboard', 'acme', 'sprint-1'],
      ['acme', 'A-1'],
      ['acme', 'A-1', 'history'],
    ])
      expect(touches(key), JSON.stringify(key)).toBe(true)
    for (const key of [
      ['acme', 'A-2'],
      ['project-members', 'acme', 'PROJ'],
      ['acme', 'PROJ', 'workflows'],
      ['other', 'PROJ', 'items'],
    ])
      expect(touches(key), JSON.stringify(key)).toBe(false)
  })
})

const item = (key: string, extra: Partial<WorkItem> = {}): WorkItem => ({
  id: `id-${key}`,
  key,
  type: 'story',
  title: `Title ${key}`,
  descriptionMarkdown: '',
  descriptionHtml: '',
  stateId: 's1',
  stateCategory: 'proposed',
  priority: 'none',
  assigneeId: null,
  teamId: 'team-1',
  sprintId: null,
  parentId: null,
  points: null,
  estimateHours: null,
  remainingHours: null,
  completedHours: null,
  dueDate: null,
  version: 1,
  labels: [],
  updatedAt: '',
  isWatching: false,
  watcherCount: 0,
  claimedBy: null,
  claimedAt: null,
  claimHeartbeatAt: null,
  rollup: {
    totalCount: 0,
    completedCount: 0,
    pointsTotal: 0,
    pointsCompleted: 0,
    remainingHours: 0,
  },
  ...extra,
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } })
const sprint = (id: string, teamId: string, state: string, startsOn: string) => ({
  id,
  teamId,
  name: `Sprint ${id}`,
  state,
  startsOn,
})
const wrappers: VueWrapper[] = []

function stubApi(onBulk?: (body: Record<string, unknown>) => Response) {
  const bulk: Record<string, unknown>[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: unknown, init?: RequestInit) => {
      const url = String(input).split('?')[0] ?? ''
      if (url.endsWith('/items/bulk')) {
        const body = JSON.parse(String(init?.body)) as Record<string, unknown>
        bulk.push(body)
        return onBulk ? onBulk(body) : json({ results: [] })
      }
      if (url.endsWith('/members'))
        return json([
          { userId: 'u1', displayName: 'Ana' },
          { userId: 'u2', displayName: 'Marko' },
        ])
      if (url.endsWith('/workflows'))
        return json([
          {
            id: 'w1',
            isDefault: true,
            transitions: [],
            states: [
              { id: 's2', name: 'Doing', category: 'active', position: 2 },
              { id: 's1', name: 'New', category: 'proposed', position: 1 },
            ],
          },
        ])
      if (url.endsWith('/projects/PROJ/teams'))
        return json([
          { id: 'team-1', name: 'Product' },
          { id: 'team-2', name: 'Platform' },
        ])
      if (url.endsWith('/teams/team-1/sprints'))
        return json([
          sprint('next', 'team-1', 'planned', '2026-02-01'),
          sprint('old', 'team-1', 'completed', '2025-12-01'),
          sprint('now', 'team-1', 'active', '2026-01-01'),
        ])
      if (url.endsWith('/teams/team-2/sprints'))
        return json([sprint('p1', 'team-2', 'planned', '2026-02-01')])
      return json([])
    }),
  )
  return bulk
}

function client() {
  return new QueryClient({ defaultOptions: { queries: { retry: false } } })
}

async function mountBar(items: WorkItem[], apply = vi.fn(async () => undefined), teamId?: string) {
  const wrapper = mount(BulkActionBar, {
    props: { slug: 'acme', projectKey: 'PROJ', items, apply, teamId },
    global: { plugins: [[VueQueryPlugin, { queryClient: client() }]] },
  })
  wrappers.push(wrapper)
  await flushPromises()
  return { wrapper, apply }
}
const options = (wrapper: VueWrapper, label: string) =>
  wrapper
    .get(`select[aria-label="${label}"]`)
    .findAll('option')
    .map((option) => option.text())

afterEach(() => {
  wrappers.splice(0).forEach((wrapper) => wrapper.unmount())
  document.body.innerHTML = ''
  vi.unstubAllGlobals()
})

describe('BulkActionBar', () => {
  it('is a labelled toolbar whose Apply waits for a choice', async () => {
    stubApi()
    const { wrapper } = await mountBar([item('A-1'), item('A-2')])
    const toolbar = wrapper.get('[role="toolbar"]')
    expect(toolbar.attributes('aria-label')).toBe('Bulk edit selected items')
    expect(toolbar.text()).toContain('2 selected')
    expect(wrapper.get('[data-testid="bulk-apply"]').attributes('disabled')).toBeDefined()
    expect(options(wrapper, 'Set state of selected items')).toEqual(['State…', 'New', 'Doing'])
    expect(options(wrapper, 'Set assignee of selected items')).toEqual([
      'Assignee…',
      'Unassigned',
      'Ana',
      'Marko',
    ])
    expect(options(wrapper, 'Set team of selected items')).toEqual(['Team…', 'Product', 'Platform'])
  })

  it('offers the shared team’s open sprints, earliest first, plus the backlog', async () => {
    stubApi()
    const { wrapper } = await mountBar([item('A-1'), item('A-2')])
    expect(options(wrapper, 'Set sprint of selected items')).toEqual([
      'Sprint…',
      'Backlog (no sprint)',
      'Sprint now (active)',
      'Sprint next',
    ])
  })

  it('offers only the backlog for items of different teams until a team is picked', async () => {
    stubApi()
    const { wrapper } = await mountBar([item('A-1'), item('A-2', { teamId: 'team-2' })])
    expect(options(wrapper, 'Set sprint of selected items')).toEqual([
      'Sprint…',
      'Backlog (no sprint)',
    ])
    await wrapper.get('select[aria-label="Set team of selected items"]').setValue('team-2')
    await flushPromises()
    expect(options(wrapper, 'Set sprint of selected items')).toEqual([
      'Sprint…',
      'Backlog (no sprint)',
      'Sprint p1',
    ])
  })

  it('uses the backlog’s team when one is given', async () => {
    stubApi()
    const { wrapper } = await mountBar([item('A-1', { teamId: null })], undefined, 'team-2')
    expect(options(wrapper, 'Set sprint of selected items')).toContain('Sprint p1')
  })

  it('applies only the chosen fields, unassigning and unplanning explicitly, then resets', async () => {
    stubApi()
    const { wrapper, apply } = await mountBar([item('A-1')])
    await wrapper.get('select[aria-label="Set state of selected items"]').setValue('s2')
    await wrapper
      .get('select[aria-label="Set assignee of selected items"]')
      .setValue('__unassigned')
    await wrapper.get('select[aria-label="Set sprint of selected items"]').setValue('__backlog')
    await wrapper.get('[data-testid="bulk-apply"]').trigger('click')
    await flushPromises()
    expect(apply).toHaveBeenCalledWith({ stateId: 's2', removeAssignee: true, removeSprint: true })
    expect(
      wrapper.get<HTMLSelectElement>('select[aria-label="Set state of selected items"]').element
        .value,
    ).toBe('')

    await wrapper.get('select[aria-label="Set assignee of selected items"]').setValue('u2')
    await wrapper.get('select[aria-label="Set priority of selected items"]').setValue('high')
    await wrapper.get('select[aria-label="Set sprint of selected items"]').setValue('next')
    await wrapper.get('[data-testid="bulk-apply"]').trigger('click')
    await flushPromises()
    expect(apply).toHaveBeenLastCalledWith({ assigneeId: 'u2', priority: 'high', sprintId: 'next' })
  })

  it('refuses more items than the server takes in one request', async () => {
    stubApi()
    const many = Array.from({ length: 101 }, (_, index) => item(`A-${index + 1}`))
    const { wrapper, apply } = await mountBar(many)
    await wrapper.get('select[aria-label="Set priority of selected items"]').setValue('low')
    const button = wrapper.get('[data-testid="bulk-apply"]')
    expect(button.attributes('disabled')).toBeDefined()
    expect(button.attributes('title')).toContain('at most 100')
    expect(apply).not.toHaveBeenCalled()
  })

  it('keeps the choices when the request fails', async () => {
    stubApi()
    const apply = vi.fn(async () => {
      throw new Error('offline')
    })
    const { wrapper } = await mountBar([item('A-1')], apply)
    await wrapper.get('select[aria-label="Set priority of selected items"]').setValue('low')
    await wrapper.get('[data-testid="bulk-apply"]').trigger('click')
    await flushPromises()
    expect(
      wrapper.get<HTMLSelectElement>('select[aria-label="Set priority of selected items"]').element
        .value,
    ).toBe('low')
  })

  it('keeps row shortcuts out of its controls but lets Escape through', async () => {
    stubApi()
    const { wrapper } = await mountBar([item('A-1')])
    const seen: string[] = []
    const listener = (event: KeyboardEvent) => seen.push(event.key)
    wrapper.element.parentElement?.addEventListener('keydown', listener)
    const select = wrapper.get('select[aria-label="Set state of selected items"]')
    await select.trigger('keydown', { key: 'Enter' })
    await select.trigger('keydown', { key: 'x' })
    await select.trigger('keydown', { key: 'Escape' })
    expect(seen).toEqual(['Escape'])
  })
})

describe('useBulkEdit', () => {
  const rows = ['A-1', 'A-2', 'A-3', 'A-4'].map((key) => item(key))
  const Harness = defineComponent({
    setup() {
      const bulk = useBulkEdit({ slug: () => 'acme', projectKey: () => 'PROJ', items: () => rows })
      return { bulk: reactive(bulk) }
    },
    render() {
      return h(
        'ul',
        rows.map((row) =>
          h('li', [
            h('input', {
              type: 'checkbox',
              'data-key': row.key,
              checked: this.bulk.selected.has(row.key),
              onClick: (event: MouseEvent) => this.bulk.toggle(row.key, event.shiftKey),
            }),
            this.bulk.failures.get(row.key)
              ? h('span', { 'data-failure': row.key }, this.bulk.failures.get(row.key))
              : null,
          ]),
        ),
      )
    },
  })
  async function mountHarness() {
    const wrapper = mount(Harness, {
      attachTo: document.body,
      global: { plugins: [[VueQueryPlugin, { queryClient: client() }]] },
    })
    wrappers.push(wrapper)
    return wrapper as unknown as VueWrapper<{
      bulk: ReturnType<typeof reactive<ReturnType<typeof useBulkEdit>>>
    }>
  }

  it('selects a range with a shift click and clears it with Escape', async () => {
    stubApi()
    const wrapper = await mountHarness()
    await wrapper.get('[data-key="A-1"]').trigger('click')
    await wrapper.get('[data-key="A-3"]').trigger('click', { shiftKey: true })
    expect([...wrapper.vm.bulk.selected].sort()).toEqual(['A-1', 'A-2', 'A-3'])
    expect(wrapper.vm.bulk.selectedItems.map((row) => row.key)).toEqual(['A-1', 'A-2', 'A-3'])

    // Escape typed into a text field belongs to that field.
    const input = document.createElement('input')
    document.body.appendChild(input)
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    expect(wrapper.vm.bulk.selected.size).toBe(3)

    wrapper
      .get('[data-key="A-2"]')
      .element.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))
    await flushPromises()
    expect(wrapper.vm.bulk.selected.size).toBe(0)
  })

  it('sends each selected item with its version and shows refusals beside their rows', async () => {
    const bulk = stubApi((body) =>
      json({
        results: (body.keys as string[]).map((key) =>
          key === 'A-2'
            ? {
                key,
                status: 422,
                detail: 'Finished work of a completed sprint stays in it.',
                item: null,
              }
            : {
                key,
                status: 200,
                detail: null,
                item: { ...item(key), sprintId: 'next', version: 2 },
              },
        ),
      }),
    )
    const wrapper = await mountHarness()
    await wrapper.get('[data-key="A-1"]').trigger('click')
    await wrapper.get('[data-key="A-3"]').trigger('click', { shiftKey: true })
    await wrapper.vm.bulk.apply({ sprintId: 'next' })
    await flushPromises()
    expect(bulk).toEqual([
      {
        keys: ['A-1', 'A-2', 'A-3'],
        set: { sprintId: 'next' },
        versions: { 'A-1': 1, 'A-2': 1, 'A-3': 1 },
      },
    ])
    expect(
      wrapper.findAll('[data-failure]').map((node) => node.attributes('data-failure')),
    ).toEqual(['A-2'])
    expect(wrapper.get('[data-failure="A-2"]').text()).toContain('completed sprint')
    // The selection stays, so another field can follow.
    expect(wrapper.vm.bulk.selected.size).toBe(3)
  })
})
