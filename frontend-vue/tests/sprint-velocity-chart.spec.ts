import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { flushPromises, mount } from '@vue/test-utils'
import { beforeEach, describe, expect, it, vi } from 'vitest'

import { getTeamVelocity, type TeamVelocity } from '@/api/sprints'
import SprintVelocityChart from '@/components/sprints/SprintVelocityChart.vue'

vi.mock('vue-echarts', () => ({
  default: { name: 'VChart', props: ['option'], template: '<div class="chart-stub" />' },
}))
vi.mock('@/api/sprints', () => ({ getTeamVelocity: vi.fn() }))

const sprint = (name: string, committedPoints: number, completedPoints: number) => ({
  sprintId: name,
  sprintName: name,
  startsOn: '2026-09-01',
  endsOn: '2026-09-15',
  committedPoints,
  completedPoints,
})
const velocity = (sprints: TeamVelocity['sprints'], average = 0, rolling = 0): TeamVelocity => ({
  sprints,
  averageVelocity: average,
  rollingAverageVelocity: rolling,
  forecast: null,
})

async function render(estimationUnit: 'points' | 'hours' = 'points') {
  const wrapper = mount(SprintVelocityChart, {
    props: { slug: 'acme', teamId: 'team-1', estimationUnit },
    global: {
      plugins: [
        [
          VueQueryPlugin,
          { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) },
        ],
      ],
    },
  })
  await flushPromises()
  return wrapper
}

describe('SprintVelocityChart', () => {
  beforeEach(() => vi.mocked(getTeamVelocity).mockReset())

  it('charts the last six completed sprints oldest first, with the averages', async () => {
    // The API answers newest first.
    vi.mocked(getTeamVelocity).mockResolvedValue(
      velocity([sprint('S3', 15, 18), sprint('S2', 20, 14), sprint('S1', 12, 10)], 14, 14),
    )
    const wrapper = await render()
    expect(getTeamVelocity).toHaveBeenCalledWith('acme', 'team-1', 6)
    const option = wrapper.getComponent({ name: 'VChart' }).props('option')
    expect(option.xAxis).toMatchObject({ data: ['S1', 'S2', 'S3'] })
    expect(option.series).toMatchObject([
      { name: 'Committed' },
      { name: 'Completed', data: [10, 14, 18] },
      { name: 'Average of last 3', data: [10, 12, 14] },
    ])
    expect(wrapper.text()).toContain('14 points per sprint on average')
  })

  it('asks for a completed sprint when there is none', async () => {
    vi.mocked(getTeamVelocity).mockResolvedValue(velocity([]))
    const wrapper = await render()
    expect(wrapper.find('.chart-stub').exists()).toBe(false)
    expect(wrapper.text()).toContain('Complete a sprint to see')
  })

  it('says velocity is in points to a team that estimates in hours and has none', async () => {
    vi.mocked(getTeamVelocity).mockResolvedValue(velocity([sprint('S1', 0, 0)]))
    const wrapper = await render('hours')
    expect(wrapper.find('.chart-stub').exists()).toBe(false)
    expect(wrapper.text()).toContain('Velocity counts story points')
  })

  it('still charts points for an hours team that also sets them', async () => {
    vi.mocked(getTeamVelocity).mockResolvedValue(velocity([sprint('S1', 5, 3)], 3, 3))
    expect((await render('hours')).find('.chart-stub').exists()).toBe(true)
  })
})
