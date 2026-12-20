/**
 * The settings URLs, built in one place.
 *
 * They name the organization and the project rather than acting on whatever happens to be
 * selected, because settings are the pages people link each other to - "look at the role
 * you gave me" is useless if it opens in the reader's own organization. Every one of these
 * paths is safe to paste: the API answers 404 to a slug or key the caller cannot see, so a
 * link that crosses a boundary fails closed rather than leaking a name.
 */

export type OrgSettingsTab =
  | 'general'
  | 'members'
  | 'agents'
  | 'invitations'
  | 'fleet'
  | 'billing'
  | 'integrations'
  | 'notifications'
  | 'audit'
  | 'import'

export type ProjectSettingsTab =
  | 'general'
  | 'factory'
  | 'members'
  | 'teams'
  | 'workflow'
  | 'labels'
  | 'templates'
  | 'integrations'
  | 'import'

export const orgSettingsPath = (slug: string, tab: OrgSettingsTab = 'general') =>
  `/o/${slug}/settings/${tab}`

export const projectSettingsPath = (
  slug: string,
  projectKey: string,
  tab: ProjectSettingsTab = 'general',
) => `/o/${slug}/p/${projectKey}/settings/${tab}`

export const teamSettingsPath = (slug: string, projectKey: string, teamId: string) =>
  `/o/${slug}/p/${projectKey}/settings/teams/${teamId}`

/** The AI software factory's tabs (phase 10). */
export type FactoryTab = 'setup' | 'runs' | 'runners' | 'playbooks' | 'rules'

/**
 * The Factory area: an organization's runners, runs and playbooks. Named by slug like the
 * settings hubs, because "look at this run" has to open in the organization it happened in.
 */
export const factoryPath = (slug: string, tab: FactoryTab = 'runners') => `/o/${slug}/factory/${tab}`

export function factoryLinks(slug: string): SettingsLink[] {
  return [
    { to: factoryPath(slug, 'setup'), label: 'Setup' },
    { to: factoryPath(slug, 'runs'), label: 'Runs' },
    { to: factoryPath(slug, 'rules'), label: 'Rules' },
    { to: factoryPath(slug, 'runners'), label: 'Runners', tour: 'factory-runners' },
    { to: factoryPath(slug, 'playbooks'), label: 'Playbooks' },
  ]
}

/**
 * The setup guide, following one runner and one project when they are named - where a new
 * runner's registration and a new project's creation both lead.
 */
export function factorySetupPath(slug: string, focus: { runner?: string; project?: string } = {}) {
  const query = new URLSearchParams()
  if (focus.runner) query.set('runner', focus.runner)
  if (focus.project) query.set('project', focus.project)
  const search = query.toString()
  return `${factoryPath(slug, 'setup')}${search ? `?${search}` : ''}`
}

/** One run's page - where "open log" goes and what a run's link pasted in chat opens. */
export const factoryRunPath = (slug: string, runId: string) => `/o/${slug}/factory/runs/${runId}`

/** One rule's page - its own record and its last 50 firings. */
export const factoryRulePath = (slug: string, ruleId: string) => `/o/${slug}/factory/rules/${ruleId}`

/** The normal working destinations for the project currently named by the rail. */
export const projectDashboardPath = (slug: string, projectKey: string) =>
  `/o/${slug}/p/${projectKey}/dashboard`

export const projectItemsPath = (slug: string, projectKey: string) =>
  `/o/${slug}/p/${projectKey}/items`

/**
 * A team's backlog, board, sprints and retros. They name the team in the URL, so a reload or a
 * pasted link opens the same team the rail had selected.
 */
export const teamPath = (
  slug: string,
  projectKey: string,
  teamId: string,
  view: 'backlog' | 'board' | 'sprints' | 'retros',
) => `/o/${slug}/p/${projectKey}/teams/${teamId}/${view}`

/** One retrospective, under the team whose sprint it looks back on. */
export const retroPath = (slug: string, projectKey: string, teamId: string, retroId: string) =>
  `${teamPath(slug, projectKey, teamId, 'retros')}/${retroId}`

export const wikiPath = (slug: string, projectKey: string, pageId?: string, pageSlug?: string) =>
  `/o/${slug}/p/${projectKey}/wiki${pageId ? `/${pageId}/${pageSlug ?? ''}` : ''}`

/** One tab of a settings hub. `to` is absolute, so a link never depends on where it is rendered. */
export interface SettingsLink {
  to: string
  label: string
  /** Optional product-tour anchor (`data-tour`) carried by exactly this tab's link. */
  tour?: string
}

/**
 * `fleet` adds the Fleet tab: it is an Admin's page, and only where fleet mode is offered at
 * all - a self-hosted instance never shows it. `archiveImport` adds the archive import, which
 * is for Owners and Admins only.
 */
export function orgSettingsLinks(
  slug: string,
  options: { fleet?: boolean; archiveImport?: boolean } = {},
): SettingsLink[] {
  return [
    { to: orgSettingsPath(slug, 'general'), label: 'General' },
    { to: orgSettingsPath(slug, 'members'), label: 'Members' },
    { to: orgSettingsPath(slug, 'invitations'), label: 'Invitations' },
    { to: orgSettingsPath(slug, 'agents'), label: 'Agents' },
    ...(options.fleet ? [{ to: orgSettingsPath(slug, 'fleet'), label: 'Fleet' }] : []),
    { to: orgSettingsPath(slug, 'billing'), label: 'Billing' },
    { to: orgSettingsPath(slug, 'integrations'), label: 'Integrations' },
    { to: orgSettingsPath(slug, 'notifications'), label: 'Notifications' },
    { to: orgSettingsPath(slug, 'audit'), label: 'Audit log' },
    ...(options.archiveImport
      ? [{ to: orgSettingsPath(slug, 'import'), label: 'Import archive' }]
      : []),
  ]
}

/**
 * A project's settings tabs for the caller's role. Admins configure the project; a member
 * may read General (where the data export is) and bring work in through the Jira import,
 * and a guest gets no tabs.
 */
export function projectSettingsLinks(
  slug: string,
  projectKey: string,
  role: 'admin' | 'member' | 'guest' | undefined = 'admin',
): SettingsLink[] {
  const importLink = {
    to: projectSettingsPath(slug, projectKey, 'import'),
    label: 'Import from Jira',
  }
  if (role === 'member')
    return [{ to: projectSettingsPath(slug, projectKey, 'general'), label: 'General' }, importLink]
  if (role !== 'admin') return []
  return [
    { to: projectSettingsPath(slug, projectKey, 'general'), label: 'General' },
    { to: projectSettingsPath(slug, projectKey, 'factory'), label: 'Factory' },
    { to: projectSettingsPath(slug, projectKey, 'members'), label: 'Members' },
    { to: projectSettingsPath(slug, projectKey, 'teams'), label: 'Teams' },
    { to: projectSettingsPath(slug, projectKey, 'workflow'), label: 'Workflow' },
    { to: projectSettingsPath(slug, projectKey, 'labels'), label: 'Labels' },
    { to: projectSettingsPath(slug, projectKey, 'templates'), label: 'Templates' },
    {
      to: projectSettingsPath(slug, projectKey, 'integrations'),
      label: 'Integrations',
    },
    importLink,
  ]
}

/** Personal settings are not organization-scoped: they follow the account, not the tenant. */
export const personalSettingsLinks: SettingsLink[] = [
  { to: '/settings/profile', label: 'Profile' },
  { to: '/settings/security', label: 'Security' },
  { to: '/settings/tokens', label: 'Access tokens' },
  { to: '/settings/notifications', label: 'Notifications' },
]
