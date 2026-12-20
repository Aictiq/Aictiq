import { apiFetch } from '@/utils/api'

/** Where a template comes from: built into Aictiq, kept for the whole project, or for one team. */
export type RetroTemplateScope = 'builtIn' | 'project' | 'team'

/**
 * A set of columns and vote limits a retro starts from; the retro keeps its own copy. A built-in
 * one has a `key`; a saved one an `id` and a `version` to echo back when it changes.
 */
export interface RetroTemplate {
  id: string | null
  key: string | null
  scope: RetroTemplateScope
  /** The team a team template belongs to; null for the others. */
  teamId: string | null
  name: string
  columns: string[]
  votesPerPerson: number
  maxVotesPerTarget: number
  /** Whether the viewer may change or delete it; never for a built-in one. */
  canManage: boolean
  version: number | null
}

/** Built-in first, then the team's, then the project's, each by name. */
export interface RetroTemplates {
  templates: RetroTemplate[]
  /** A project admin or the team's lead. */
  canCreateTeamTemplate: boolean
  /** A project admin. */
  canCreateProjectTemplate: boolean
}

/** Which template a retro starts from: a built-in one by key, or a saved one by id. */
export type RetroTemplateChoice = { template: string } | { templateId: string }

export interface RetroTemplateFields {
  name: string
  columns: string[]
  votesPerPerson: number
  maxVotesPerTarget: number
}

/** The templates a team's retro can start from, with what the viewer may manage. */
export const listTeamRetroTemplates = (slug: string, teamId: string) =>
  apiFetch<RetroTemplates>(`/orgs/${slug}/teams/${teamId}/retro-templates`)

/** Saves a template for one team of the project, or for every team when `teamId` is null. */
export const createRetroTemplate = (
  slug: string,
  projectKey: string,
  teamId: string | null,
  fields: RetroTemplateFields,
) =>
  apiFetch<RetroTemplate>(`/orgs/${slug}/projects/${projectKey}/retro-templates`, {
    method: 'POST',
    body: { teamId, ...fields },
  })

/** Renames or changes a saved template; retros already started from it keep their columns. */
export const updateRetroTemplate = (
  slug: string,
  templateId: string,
  fields: Partial<RetroTemplateFields>,
  version: number,
) =>
  apiFetch<RetroTemplate>(`/orgs/${slug}/retro-templates/${templateId}`, {
    method: 'PATCH',
    body: { ...fields, version },
  })

export const deleteRetroTemplate = (slug: string, templateId: string, version: number) =>
  apiFetch<void>(`/orgs/${slug}/retro-templates/${templateId}?version=${version}`, {
    method: 'DELETE',
  })

/** A team's templates; every template change invalidates the organization's whole prefix. */
export const retroTemplatesKey = (slug: string, teamId?: string) =>
  teamId ? ['retro-templates', slug, teamId] : ['retro-templates', slug]
