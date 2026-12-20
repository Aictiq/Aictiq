import type { RouteLocationNormalized, RouteLocationRaw } from 'vue-router'

import type { ProjectRole } from '@/api/projects'
import { projectItemsPath } from '@/router/paths'

/** The screens that work in one team: its backlog, board, sprints and retros. */
export function projectSwitchNeedsTeam(route: Pick<RouteLocationNormalized, 'name'>) {
  return [
    'team-backlog',
    'backlog',
    'team-board',
    'team-sprints',
    'sprint-detail',
    'team-retros',
    'retro-detail',
  ].includes(String(route.name))
}

/** Carry the view across projects, without carrying resource ids from the old project. */
export function projectSwitchLocation(
  route: RouteLocationNormalized,
  slug: string,
  projectKey: string,
  role: ProjectRole | undefined,
  teamId: string | null,
): RouteLocationRaw {
  const isAdmin = role === 'admin'
  const items = projectItemsPath(slug, projectKey)
  const params = { slug, projectKey }
  const name = String(route.name)

  if (name === 'board') return { name }
  if (projectSwitchNeedsTeam(route)) {
    if (!teamId) return items
    return {
      name:
        name === 'team-backlog' || name === 'backlog'
          ? 'team-backlog'
          : name === 'team-board'
            ? 'team-board'
            : name === 'team-retros' || name === 'retro-detail'
              ? 'team-retros'
              : 'team-sprints',
      params: { ...params, teamId },
    }
  }
  if (name === 'item-detail' || name === 'items') return items
  if (name === 'project-wiki') return { name, params }
  if (name === 'team-settings') {
    return isAdmin ? { name: 'project-settings-teams', params } : items
  }
  // The Jira import is the one settings tab a member has, so it carries across for them too.
  if (name === 'project-settings-import') {
    return role === 'admin' || role === 'member' ? { name, params } : items
  }
  if (name.startsWith('project-settings')) return isAdmin ? { name, params } : items
  if (
    [
      'project-dashboard',
      'project-items',
      'project-board',
      'project-analytics',
      'project-portfolio',
    ].includes(name)
  ) {
    return { name, params }
  }
  // Personal and organization views do not belong to a project. Keep their full URL.
  return route.fullPath
}
