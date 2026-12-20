import { vi } from 'vitest'

import type * as SprintsApi from '@/api/sprints'
import type * as TeamsApi from '@/api/teams'

/**
 * The retro page's sprint facts read the sprint report, the team's velocity and the team. A
 * spec that mounts the page and does not test those facts mocks the three with these quiet
 * defaults (a running sprint, no velocity yet, a team estimating in points):
 *
 * ```ts
 * vi.mock('@/api/sprints', async (original) =>
 *   (await import('./retroFactsMocks')).sprintsApi(await original()))
 * ```
 */
export const sprintsApi = (original: typeof SprintsApi): typeof SprintsApi => ({
  ...original,
  getSprintReport: vi.fn(async () => ({
    sprintId: 's1',
    state: 'active' as const,
    outcome: {
      committedItems: 3,
      committedPoints: 8,
      completedItems: null,
      completedPoints: null,
      carriedOverItems: null,
      carriedOverPoints: null,
    },
    addedAfterStartItems: 0,
    addedAfterStartPoints: 0,
    removedAfterStartItems: 0,
    removedAfterStartPoints: 0,
    cancelledItems: 0,
    items: [],
  })),
  getTeamVelocity: vi.fn(async () => ({
    sprints: [],
    averageVelocity: 0,
    rollingAverageVelocity: 0,
    forecast: null,
  })),
})

export const teamsApi = (original: typeof TeamsApi): typeof TeamsApi => ({
  ...original,
  getTeam: vi.fn(
    async () => ({ estimationUnit: 'points' }) as Awaited<ReturnType<typeof TeamsApi.getTeam>>,
  ),
})
