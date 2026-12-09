import { apiFetch } from '@/utils/api'

/**
 * Aictiq archives: a ZIP of one project's or the whole organization's data, built by a
 * background job and downloadable for 7 days, and the import that turns such an archive
 * back into new projects.
 *
 * Exports are listed per caller: everyone sees only the exports they started.
 */

export type ArchiveScope = 'project' | 'organization'
export type ArchiveExportStatus = 'pending' | 'running' | 'completed' | 'failed' | 'expired'

export interface ArchiveExportView {
  id: string
  scope: ArchiveScope
  projectKey: string | null
  status: ArchiveExportStatus
  totalSteps: number
  processedSteps: number
  items: number
  attachments: number
  /** Attachments the store no longer had; the archive's manifest.json lists them. */
  missingAttachments: number
  fileName: string | null
  sizeBytes: number | null
  error: string | null
  createdAt: string
  startedAt: string | null
  completedAt: string | null
  expiresAt: string | null
  /** A relative API url, set only while the archive is completed and not expired. */
  downloadUrl: string | null
}

export type ArchiveImportStatus = 'uploaded' | 'pending' | 'running' | 'completed' | 'failed'

export interface ArchiveImportProject {
  sourceKey: string
  name: string
  items: number
  attachments: number
  wikiPages: number
  /** The source key is already used in this organization; a different key is needed. */
  keyTaken: boolean
  suggestedKey: string
  /** Set once the import has started. */
  targetKey: string | null
  /** True once the project exists after a completed import. */
  created: boolean
}

export interface ArchiveImportFailure {
  project: string | null
  kind: string
  reason: string
}

export interface ArchiveImportView {
  id: string
  fileName: string
  sizeBytes: number
  scope: ArchiveScope
  status: ArchiveImportStatus
  sourceOrganization: string | null
  exportedAt: string | null
  projects: ArchiveImportProject[]
  totalSteps: number
  processedSteps: number
  failures: ArchiveImportFailure[]
  error: string | null
  createdAt: string
  startedAt: string | null
  completedAt: string | null
}

/** Where a scope's exports live: the project's when a key is given, else the organization's. */
const exportsBase = (slug: string, projectKey?: string | null) =>
  projectKey
    ? `/orgs/${slug}/projects/${projectKey}/archive-exports`
    : `/orgs/${slug}/archive-exports`

export const startArchiveExport = (slug: string, projectKey?: string | null) =>
  apiFetch<ArchiveExportView>(exportsBase(slug, projectKey), { method: 'POST' })

export const listArchiveExports = (slug: string, projectKey?: string | null) =>
  apiFetch<ArchiveExportView[]>(exportsBase(slug, projectKey))

export const getArchiveExport = (slug: string, id: string, projectKey?: string | null) =>
  apiFetch<ArchiveExportView>(`${exportsBase(slug, projectKey)}/${id}`)

export const isArchiveExportActive = (entry: ArchiveExportView) =>
  entry.status === 'pending' || entry.status === 'running'

const importsBase = (slug: string) => `/orgs/${slug}/archive-imports`

export async function uploadArchive(slug: string, file: File): Promise<ArchiveImportView> {
  const form = new FormData()
  form.append('file', file, file.name)
  return apiFetch<ArchiveImportView>(importsBase(slug), { method: 'POST', body: form })
}

export const startArchiveImport = (slug: string, id: string, keys: Record<string, string>) =>
  apiFetch<ArchiveImportView>(`${importsBase(slug)}/${id}/start`, {
    method: 'POST',
    body: { keys },
  })

export const listArchiveImports = (slug: string) => apiFetch<ArchiveImportView[]>(importsBase(slug))

export const getArchiveImport = (slug: string, id: string) =>
  apiFetch<ArchiveImportView>(`${importsBase(slug)}/${id}`)

/** Discards an uploaded archive that was never started. */
export const deleteArchiveImport = (slug: string, id: string) =>
  apiFetch<void>(`${importsBase(slug)}/${id}`, { method: 'DELETE' })

export const isArchiveImportActive = (entry: ArchiveImportView) =>
  entry.status === 'pending' || entry.status === 'running'

/** Completed share of a job, 0 to 100. */
export function stepPercent(entry: {
  status: string
  totalSteps: number
  processedSteps: number
}): number {
  if (entry.totalSteps <= 0) return entry.status === 'completed' ? 100 : 0
  return Math.min(100, Math.round((entry.processedSteps / entry.totalSteps) * 100))
}

/** A byte count for people: `512 B`, `3.4 MB`. */
export function formatBytes(bytes: number | null): string {
  if (bytes === null) return ''
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  return unit === 0 ? `${value} B` : `${value.toFixed(1)} ${units[unit]}`
}

/**
 * The href for an export's download. The API may answer with a path under `/api/v1` or one
 * relative to it; either way the browser gets a same-origin URL that sends the cookies.
 */
export function archiveDownloadHref(downloadUrl: string): string {
  if (/^https?:\/\//.test(downloadUrl) || downloadUrl.startsWith('/api/')) return downloadUrl
  return `/api/v1${downloadUrl.startsWith('/') ? '' : '/'}${downloadUrl}`
}
