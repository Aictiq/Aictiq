import { describe, expect, it } from 'vitest'
import {
  burndownOption,
  cfdOption,
  cycleOption,
  rollingVelocity,
  throughputOption,
  velocityOption,
} from '@/lib/analytics'

describe('analytics chart adapters', () => {
  it('keeps dates and values aligned for a burndown exportable chart', () => {
    const option = burndownOption([
      {
        day: '2026-09-01',
        scope: 8,
        remaining: 5,
        completed: 3,
        idealRemaining: 6,
        scopeChanges: [],
      },
    ])
    expect(option.xAxis).toMatchObject({ data: ['09-01'] })
    expect(option.series).toMatchObject([{ data: [5] }, { data: [6] }, { data: [8] }])
  })
  it('has a legend, draws scope only over measured days and labels the closing point', () => {
    const day = (date: string, remaining: number | null, idealRemaining: number) => ({
      day: date,
      scope: 8,
      remaining,
      completed: null,
      idealRemaining,
      scopeChanges: [],
    })
    const option = burndownOption([
      day('2026-09-01', null, 8),
      day('2026-09-02', 8, 6),
      day('2026-09-03', 5, 4),
      day('2026-09-04', null, 0),
    ])
    expect(option.legend).toMatchObject({ bottom: 0 })
    expect(option.xAxis).toMatchObject({ data: ['09-01', '09-02', '09-03', 'End'] })
    expect(option.series).toMatchObject([
      { name: 'Remaining', data: [null, 8, 5, null] },
      { name: 'Ideal', data: [8, 6, 4, 0] },
      { name: 'Scope', data: [null, 8, 8, null] },
    ])
  })
  it('produces empty-safe options and exposes all CFD categories', () => {
    expect(cfdOption([]).series).toEqual([])
    expect(
      cfdOption([{ day: '2026-09-01', counts: { active: 2, completed: 1 } }]).series,
    ).toHaveLength(2)
    expect(cycleOption([]).series).toMatchObject([{ data: [] }])
    expect(throughputOption([]).series).toHaveLength(2)
    expect(velocityOption([]).series).toHaveLength(2)
  })

  it('averages completed points over a trailing window, oldest sprint first', () => {
    expect(rollingVelocity([], 3)).toEqual([])
    expect(rollingVelocity([10, 20, 0, 5], 3)).toEqual([10, 15, 10, 8.3])
    expect(rollingVelocity([4, 8], 1)).toEqual([4, 8])
  })
  it('draws the rolling average over the committed and completed bars on request', () => {
    const sprints = [
      { sprintName: 'S1', committedPoints: 12, completedPoints: 10 },
      { sprintName: 'S2', committedPoints: 20, completedPoints: 14 },
      { sprintName: 'S3', committedPoints: 15, completedPoints: 18 },
      { sprintName: 'S4', committedPoints: 8, completedPoints: 8 },
    ]
    expect(velocityOption(sprints).series).toHaveLength(2)
    const option = velocityOption(sprints, { rollingWindow: 3 })
    expect(option.xAxis).toMatchObject({ data: ['S1', 'S2', 'S3', 'S4'] })
    expect(option.series).toMatchObject([
      { name: 'Committed', type: 'bar', data: [12, 20, 15, 8] },
      { name: 'Completed', type: 'bar', data: [10, 14, 18, 8] },
      { name: 'Average of last 3', type: 'line', data: [10, 12, 14, 13.3] },
    ])
  })
})
