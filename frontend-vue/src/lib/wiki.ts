import type { WikiTreePage } from '@/api/wiki'

export interface WikiOutlineRow {
  page: WikiTreePage
  depth: number
  /** Whether the page has subpages, shown or not. */
  hasChildren: boolean
}

/**
 * Flatten a page hierarchy into stable reading order while retaining its display depth.
 * Pages below a collapsed page are left out; without `collapsed` every page is listed.
 */
export function wikiOutline(
  source: readonly WikiTreePage[],
  collapsed?: ReadonlySet<string> | null,
): WikiOutlineRow[] {
  const pages = [...source].sort((left, right) => left.position - right.position)
  const byParent = new Map<string | null, WikiTreePage[]>()
  for (const page of pages) {
    const siblings = byParent.get(page.parentId) ?? []
    siblings.push(page)
    byParent.set(page.parentId, siblings)
  }

  const rows: WikiOutlineRow[] = []
  const visit = (parentId: string | null, depth: number) => {
    for (const page of byParent.get(parentId) ?? []) {
      rows.push({ page, depth, hasChildren: byParent.has(page.id) })
      if (!collapsed?.has(page.id)) visit(page.id, depth + 1)
    }
  }
  visit(null, 0)
  return rows
}

/** Ids of the pages above a page, nearest first. */
export function wikiAncestorIds(source: readonly WikiTreePage[], pageId: string): string[] {
  const byId = new Map(source.map((page) => [page.id, page]))
  const ancestors: string[] = []
  let parentId = byId.get(pageId)?.parentId ?? null
  while (parentId && !ancestors.includes(parentId)) {
    ancestors.push(parentId)
    parentId = byId.get(parentId)?.parentId ?? null
  }
  return ancestors
}

// Which branches of a project's wiki tree are collapsed is a per-browser reading preference:
// never sent to the server, never shared between users.
const collapsedKey = (slug: string, projectKey: string) =>
  `aictiq:wiki-collapsed:${slug}:${projectKey}`

export function loadCollapsedWikiPages(slug: string, projectKey: string): Set<string> {
  try {
    const raw: unknown = JSON.parse(localStorage.getItem(collapsedKey(slug, projectKey)) ?? '[]')
    return new Set(Array.isArray(raw) ? raw.filter((id) => typeof id === 'string') : [])
  } catch {
    return new Set()
  }
}

export function saveCollapsedWikiPages(
  slug: string,
  projectKey: string,
  collapsed: ReadonlySet<string>,
) {
  try {
    if (collapsed.size === 0) localStorage.removeItem(collapsedKey(slug, projectKey))
    else localStorage.setItem(collapsedKey(slug, projectKey), JSON.stringify([...collapsed]))
  } catch {
    // Storage unavailable or full - everything simply shows expanded next time.
  }
}
