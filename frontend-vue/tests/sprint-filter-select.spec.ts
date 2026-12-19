import { mount } from '@vue/test-utils'
import { describe, expect, it } from 'vitest'
import { defineComponent, h, ref } from 'vue'

import ItemFilterBar from '@/components/items/ItemFilterBar.vue'
import SprintFilterSelect from '@/components/items/SprintFilterSelect.vue'
import {
  sprintFilterChoice,
  sprintFilterGroups,
  withSprintFilter,
  type NamedSprint,
} from '@/lib/item-filters'

const sprint = (id: string, name: string, startsOn: string, state: NamedSprint['state']) => ({
  id,
  name,
  startsOn,
  state,
})
const team = [
  sprint('a1000000-0000-0000-0000-000000000001', 'Sprint 1', '2026-09-01', 'completed'),
  sprint('a1000000-0000-0000-0000-000000000003', 'Sprint 3', '2026-09-29', 'completed'),
  sprint('a1000000-0000-0000-0000-000000000002', 'Sprint 2', '2026-09-15', 'completed'),
  sprint('a1000000-0000-0000-0000-000000000004', 'Sprint 4', '2026-10-13', 'active'),
  sprint('a1000000-0000-0000-0000-000000000006', 'Sprint 6', '2026-11-10', 'planned'),
  sprint('a1000000-0000-0000-0000-000000000005', 'Sprint 5', '2026-10-27', 'planned'),
]
const idOf = (name: string) => team.find((s) => s.name === name)!.id

describe('sprint filter term', () => {
  it('reads the choice from the filter', () => {
    expect(sprintFilterChoice('')).toBe('all')
    expect(sprintFilterChoice('state:active assignee:@me')).toBe('all')
    expect(sprintFilterChoice('sprint:current')).toBe('current')
    expect(sprintFilterChoice('state:active sprint:next')).toBe('next')
    expect(sprintFilterChoice('sprint:Backlog label:ui')).toBe('backlog')
  })
  it('calls a sprint id, or any value without an option, custom', () => {
    expect(sprintFilterChoice('sprint:01a27494-7bf2-787a-8e8d-061d6f8abcee')).toBe('custom')
    expect(sprintFilterChoice('sprint:')).toBe('custom')
  })
  it('follows the last term when several are written, as the server does', () => {
    expect(sprintFilterChoice('sprint:current sprint:backlog')).toBe('backlog')
  })
  it('adds the term after the others', () => {
    expect(withSprintFilter('', 'current')).toBe('sprint:current')
    expect(withSprintFilter('state:active assignee:@me', 'next')).toBe(
      'state:active assignee:@me sprint:next',
    )
  })
  it('replaces an existing term where it stands and keeps the rest', () => {
    expect(withSprintFilter('state:active sprint:current label:ui', 'backlog')).toBe(
      'state:active sprint:backlog label:ui',
    )
    expect(withSprintFilter('sprint:01a27494-7bf2-787a-8e8d-061d6f8abcee type:bug', 'next')).toBe(
      'sprint:next type:bug',
    )
  })
  it('leaves one term when several were written', () => {
    expect(withSprintFilter('sprint:current state:active sprint:next', 'backlog')).toBe(
      'sprint:backlog state:active',
    )
  })
  it('removes the term for all sprints', () => {
    expect(withSprintFilter('state:active sprint:current label:ui', 'all')).toBe(
      'state:active label:ui',
    )
    expect(withSprintFilter('sprint:backlog', 'all')).toBe('')
    expect(withSprintFilter('state:active', 'all')).toBe('state:active')
  })
})

describe('SprintFilterSelect', () => {
  const render = (filter: string) => mount(SprintFilterSelect, { props: { filter } })
  const select = (wrapper: ReturnType<typeof render>) =>
    wrapper.get<HTMLSelectElement>('select').element
  const labels = (wrapper: ReturnType<typeof render>) =>
    wrapper.findAll('option').map((option) => option.text())

  it('offers the four options, with all sprints as the default', () => {
    const wrapper = render('')
    expect(labels(wrapper)).toEqual(['All sprints', 'Current sprint', 'Next sprint', 'Backlog'])
    expect(select(wrapper).value).toBe('all')
    expect(wrapper.get('select').attributes('aria-label')).toBe('Filter by sprint')
  })

  it.each([
    ['current', 'state:active sprint:current'],
    ['next', 'state:active sprint:next'],
    ['backlog', 'state:active sprint:backlog'],
  ])('writes the %s term into the filter', async (option, expected) => {
    const wrapper = render('state:active')
    await wrapper.get('select').setValue(option)
    expect(wrapper.emitted('update:filter')).toEqual([[expected]])
  })

  it('replaces an existing sprint term instead of adding a second one', async () => {
    const wrapper = render('sprint:current assignee:@me')
    await wrapper.get('select').setValue('backlog')
    expect(wrapper.emitted('update:filter')).toEqual([['sprint:backlog assignee:@me']])
  })

  it('clears the sprint term with all sprints and keeps the other terms', async () => {
    const wrapper = render('label:ui sprint:next')
    await wrapper.get('select').setValue('all')
    expect(wrapper.emitted('update:filter')).toEqual([['label:ui']])
  })

  it.each(['current', 'next', 'backlog'])('shows a hand-typed sprint:%s', async (option) => {
    const wrapper = render('')
    await wrapper.setProps({ filter: `type:bug sprint:${option}` })
    expect(select(wrapper).value).toBe(option)
  })

  it('shows a neutral custom state for a sprint id and leaves the term alone', async () => {
    const wrapper = render('sprint:01a27494-7bf2-787a-8e8d-061d6f8abcee')
    expect(select(wrapper).value).toBe('custom')
    const custom = wrapper.findAll('option').at(-1)!
    expect(custom.text()).toBe('Custom sprint')
    expect(custom.attributes('disabled')).toBeDefined()
    expect(wrapper.emitted('update:filter')).toBeUndefined()

    await wrapper.setProps({ filter: 'sprint:current' })
    expect(labels(wrapper)).not.toContain('Custom sprint')
  })

  it('stays in step with the filter bar in both directions', async () => {
    // The board's wiring: both controls read one filter and write back into it.
    const filter = ref('state:active')
    const wrapper = mount(
      defineComponent(() => () => [
        h(ItemFilterBar, {
          filter: filter.value,
          search: '',
          'onUpdate:filter': (value: string) => (filter.value = value),
        }),
        h(SprintFilterSelect, {
          filter: filter.value,
          'onUpdate:filter': (value: string) => (filter.value = value),
        }),
      ]),
    )
    const bar = wrapper.get<HTMLInputElement>('input[aria-label="Advanced filter"]')
    const dropdown = wrapper.get<HTMLSelectElement>('select')

    await dropdown.setValue('current')
    expect(filter.value).toBe('state:active sprint:current')
    expect(bar.element.value).toBe('state:active sprint:current')

    await bar.setValue('sprint:backlog label:ui')
    await wrapper.get('form').trigger('submit')
    expect(filter.value).toBe('sprint:backlog label:ui')
    expect(dropdown.element.value).toBe('backlog')

    await dropdown.setValue('all')
    expect(bar.element.value).toBe('label:ui')
  })
})

describe('sprint filter groups', () => {
  it('lists planned then completed sprints, newest first, without the active one', () => {
    expect(
      sprintFilterGroups(team).map((group) => [group.label, group.sprints.map((s) => s.name)]),
    ).toEqual([
      ['Planned sprints', ['Sprint 6', 'Sprint 5']],
      ['Completed sprints', ['Sprint 3', 'Sprint 2', 'Sprint 1']],
    ])
  })
  it('leaves out an empty group', () => {
    expect(
      sprintFilterGroups(team.filter((s) => s.state !== 'planned')).map((g) => g.label),
    ).toEqual(['Completed sprints'])
    expect(sprintFilterGroups([])).toEqual([])
  })
  it('writes a sprint id as the term', () => {
    expect(withSprintFilter('state:active sprint:current', idOf('Sprint 2'))).toBe(
      `state:active sprint:${idOf('Sprint 2')}`,
    )
  })
})

describe('SprintFilterSelect with the team sprints', () => {
  const render = (filter: string) => mount(SprintFilterSelect, { props: { filter, sprints: team } })
  const select = (wrapper: ReturnType<typeof render>) =>
    wrapper.get<HTMLSelectElement>('select').element

  it('offers current, next and backlog first, then the sprints by name in groups', () => {
    const wrapper = render('')
    expect(wrapper.findAll('select > option').map((o) => o.text())).toEqual([
      'All sprints',
      'Current sprint',
      'Next sprint',
      'Backlog',
    ])
    expect(
      wrapper
        .findAll('optgroup')
        .map((g) => [g.attributes('label'), g.findAll('option').map((o) => o.text())]),
    ).toEqual([
      ['Planned sprints', ['Sprint 6', 'Sprint 5']],
      ['Completed sprints', ['Sprint 3', 'Sprint 2', 'Sprint 1']],
    ])
  })

  it('filters by a past sprint and shows it by name', async () => {
    const wrapper = render('type:bug')
    await wrapper.get('select').setValue(idOf('Sprint 2'))
    const next = `type:bug sprint:${idOf('Sprint 2')}`
    expect(wrapper.emitted('update:filter')).toEqual([[next]])

    await wrapper.setProps({ filter: next })
    expect(select(wrapper).value).toBe(idOf('Sprint 2'))
    expect(select(wrapper).selectedOptions[0]!.text).toBe('Sprint 2')
    expect(wrapper.text()).not.toContain('Custom sprint')
  })

  it('matches a hand-typed id without regard to case', () => {
    const wrapper = render(`sprint:${idOf('Sprint 1').toUpperCase()}`)
    expect(select(wrapper).value).toBe(idOf('Sprint 1'))
  })

  it('names the active sprint when its id is the term, without listing it otherwise', () => {
    expect(render('').text()).not.toContain('Sprint 4')
    const wrapper = render(`sprint:${idOf('Sprint 4')}`)
    expect(select(wrapper).value).toBe(idOf('Sprint 4'))
    const shown = wrapper.findAll('option').at(-1)!
    expect(shown.text()).toBe('Sprint 4')
    expect(shown.attributes('disabled')).toBeDefined()
  })

  it('keeps an unknown id as a custom sprint', () => {
    const wrapper = render('sprint:01a27494-7bf2-787a-8e8d-061d6f8abcee')
    expect(select(wrapper).value).toBe('custom')
    expect(wrapper.findAll('option').at(-1)!.text()).toBe('Custom sprint')
  })

  it('goes back to a fixed option from a sprint', async () => {
    const wrapper = render(`sprint:${idOf('Sprint 3')} label:ui`)
    await wrapper.get('select').setValue('backlog')
    expect(wrapper.emitted('update:filter')).toEqual([['sprint:backlog label:ui']])
  })
})
