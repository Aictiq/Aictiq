import { describe, expect, it } from 'vitest'

import type { Sprint } from '@/api/sprints'
import {
  addDays,
  alignedToToday,
  daysBetween,
  endsOnFromLastDay,
  lastDayOf,
  localToday,
  newSprintDefaults,
  nextSprintName,
  overlappingSprint,
  sprintPercent,
} from '@/lib/sprints'

const sprint = (overrides: Partial<Sprint>): Sprint => ({
  id: 's',
  teamId: 't',
  name: 'Sprint 1',
  goal: '',
  startsOn: '2030-03-04',
  endsOn: '2030-03-18',
  state: 'planned',
  autoCreateNext: false,
  daysLeft: 0,
  progress: { totalItems: 0, completedItems: 0, pointsTotal: 0, pointsDone: 0, remainingHours: 0 },
  version: 1,
  outcome: null,
  ...overrides,
})

describe('sprint dates', () => {
  it('shows the exclusive end as the last day and converts back', () => {
    expect(lastDayOf('2030-03-18')).toBe('2030-03-17')
    expect(endsOnFromLastDay('2030-03-15')).toBe('2030-03-16')
    expect(addDays('2030-12-31', 1)).toBe('2031-01-01')
  })

  it('reads today in local time', () => {
    expect(localToday(new Date(2030, 0, 5, 0, 30))).toBe('2030-01-05')
  })
})

describe('new sprint defaults', () => {
  it('continues back to back after the latest sprint and counts on', () => {
    const defaults = newSprintDefaults(
      [sprint({ name: 'Sprint 7', endsOn: '2030-03-18' })],
      14,
      '2030-03-10',
    )
    expect(defaults).toEqual({ name: 'Sprint 8', startsOn: '2030-03-18', lastDay: '2030-03-31' })
  })

  it('starts today when the latest sprint is over, and names the first sprint', () => {
    expect(newSprintDefaults([], 7, '2030-05-01')).toEqual({
      name: 'Sprint 1',
      startsOn: '2030-05-01',
      lastDay: '2030-05-07',
    })
    expect(nextSprintName('Sprint 09')).toBe('Sprint 10')
    expect(nextSprintName('Kickoff')).toBe('')
  })
})

describe('sprint progress', () => {
  it('uses the recorded outcome of a completed sprint, not its remaining contents', () => {
    const completed = sprint({
      state: 'completed',
      progress: {
        totalItems: 2,
        completedItems: 2,
        pointsTotal: 3,
        pointsDone: 3,
        remainingHours: 0,
      },
      outcome: {
        committedItems: 6,
        committedPoints: 11,
        completedItems: 2,
        completedPoints: 3,
        carriedOverItems: 4,
        carriedOverPoints: 8,
      },
    })
    expect(sprintPercent(completed)).toBe(33)
  })
})

describe('starting on another day', () => {
  it('moves both dates by the same number of days', () => {
    expect(daysBetween('2030-03-04', '2030-03-18')).toBe(14)
    expect(alignedToToday(sprint({}), '2030-02-27')).toEqual({
      startsOn: '2030-02-27',
      endsOn: '2030-03-13',
    })
    expect(alignedToToday(sprint({}), '2030-03-06')).toEqual({
      startsOn: '2030-03-06',
      endsOn: '2030-03-20',
    })
  })

  it('finds the other sprint new dates would run into, back to back is fine', () => {
    const next = sprint({
      id: 'next',
      name: 'Sprint 2',
      startsOn: '2030-03-18',
      endsOn: '2030-04-01',
    })
    const sprints = [sprint({}), next]
    expect(overlappingSprint(sprints, 's', { startsOn: '2030-03-06', endsOn: '2030-03-20' })).toBe(
      next,
    )
    expect(
      overlappingSprint(sprints, 's', { startsOn: '2030-03-02', endsOn: '2030-03-18' }),
    ).toBeUndefined()
  })
})
