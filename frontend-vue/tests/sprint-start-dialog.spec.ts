import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { getSprintCapacity, startSprint, type Sprint } from '@/api/sprints'
import SprintStartDialog from '@/components/sprints/SprintStartDialog.vue'

vi.mock('@/api/sprints', () => ({ getSprintCapacity: vi.fn(), startSprint: vi.fn() }))
vi.mock('@/composables/useToast', () => ({
  useToast: () => ({ success: vi.fn(), error: vi.fn() }),
}))

const sprint = (overrides: Partial<Sprint> = {}): Sprint => ({
  id: 's1',
  teamId: 't',
  name: 'Sprint 1',
  goal: '',
  startsOn: '2030-03-09',
  endsOn: '2030-03-23',
  state: 'planned',
  autoCreateNext: false,
  daysLeft: 14,
  progress: { totalItems: 3, completedItems: 0, pointsTotal: 8, pointsDone: 0, remainingHours: 12 },
  version: 1,
  outcome: null,
  ...overrides,
})

function render(sprints: Sprint[], today: string, estimationUnit: 'points' | 'hours' = 'points') {
  return mount(SprintStartDialog, {
    props: { slug: 'acme', sprint: sprints[0]!, sprints, estimationUnit, today, open: true },
    global: {
      plugins: [
        [
          VueQueryPlugin,
          { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) },
        ],
      ],
    },
  })
}

describe('SprintStartDialog', () => {
  beforeEach(() => {
    vi.mocked(getSprintCapacity).mockResolvedValue({
      sprintId: 's1',
      workingDays: 10,
      members: [],
      capacityHours: 160,
      assignedRemainingHours: 12,
      utilizationPercent: 7.5,
    })
    vi.mocked(startSprint).mockImplementation(async () => sprint({ state: 'active' }))
  })

  it('shows scope, capacity and dates, and starts today with the same length', async () => {
    const wrapper = render([sprint()], '2030-03-04')
    await flushPromises()
    expect(wrapper.get('[data-testid="start-scope"]').text()).toBe('3 items · 8 points')
    expect(wrapper.get('[data-testid="start-capacity"]').text()).toContain(
      '160h over 10 working days',
    )
    expect(wrapper.get('[data-testid="start-dates"]').text()).toContain(
      '2030-03-09 – 2030-03-22 (14 days)',
    )
    expect(wrapper.text()).toContain('Its first day is 5 days away.')

    await wrapper.get('input[value="today"]').setValue(true)
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(startSprint).toHaveBeenCalledWith('acme', 's1', {
      startsOn: '2030-03-04',
      endsOn: '2030-03-18',
    })
    expect(wrapper.emitted('started')).toHaveLength(1)
  })

  it('keeps the planned dates by default and offers no choice on the first day', async () => {
    const wrapper = render([sprint()], '2030-03-09', 'hours')
    await flushPromises()
    expect(wrapper.find('input[type="radio"]').exists()).toBe(false)
    expect(wrapper.get('[data-testid="start-scope"]').text()).toBe('3 items · 12h remaining')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(startSprint).toHaveBeenLastCalledWith('acme', 's1', undefined)
  })

  it('refuses to align when the new dates would overlap the next sprint', async () => {
    const next = sprint({
      id: 's2',
      name: 'Sprint 2',
      startsOn: '2030-03-23',
      endsOn: '2030-04-06',
    })
    const wrapper = render([sprint(), next], '2030-03-12')
    await flushPromises()
    expect(wrapper.get('[data-testid="start-overlap"]').text()).toContain('overlap Sprint 2')
    expect(wrapper.get<HTMLInputElement>('input[value="today"]').element.disabled).toBe(true)
  })
})
