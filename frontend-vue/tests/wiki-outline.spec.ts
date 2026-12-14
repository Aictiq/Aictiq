import { beforeEach, describe, expect, it } from 'vitest'

import type { WikiTreePage } from '@/api/wiki'
import {
  loadCollapsedWikiPages,
  saveCollapsedWikiPages,
  wikiAncestorIds,
  wikiOutline,
} from '@/lib/wiki'

const page = (id: string, parentId: string | null, position: number): WikiTreePage => ({
  id,
  slug: id,
  title: id,
  parentId,
  position,
  updatedAt: '2026-12-14T00:00:00Z',
})

// home / docs > (system > (arch), user) / process
const pages = [
  page('process', null, 2),
  page('home', null, 0),
  page('docs', null, 1),
  page('user', 'docs', 1),
  page('system', 'docs', 0),
  page('arch', 'system', 0),
]
const ids = (collapsed?: Set<string>) => wikiOutline(pages, collapsed).map((row) => row.page.id)

describe('wiki outline', () => {
  it('lists every page in reading order and marks the ones with subpages', () => {
    const rows = wikiOutline(pages)
    expect(rows.map((row) => [row.page.id, row.depth, row.hasChildren])).toEqual([
      ['home', 0, false],
      ['docs', 0, true],
      ['system', 1, true],
      ['arch', 2, false],
      ['user', 1, false],
      ['process', 0, false],
    ])
  })

  it('hides every descendant of a collapsed page but keeps the page itself', () => {
    expect(ids(new Set(['docs']))).toEqual(['home', 'docs', 'process'])
    expect(ids(new Set(['system']))).toEqual(['home', 'docs', 'system', 'user', 'process'])
    expect(wikiOutline(pages, new Set(['docs']))[1]!.hasChildren).toBe(true)
  })

  it('ignores collapsed ids that no longer exist or have no subpages', () => {
    expect(ids(new Set(['gone', 'home']))).toEqual(ids())
  })

  it('finds the pages above a page, nearest first', () => {
    expect(wikiAncestorIds(pages, 'arch')).toEqual(['system', 'docs'])
    expect(wikiAncestorIds(pages, 'home')).toEqual([])
    expect(wikiAncestorIds(pages, 'missing')).toEqual([])
  })

  it('stops on a parent cycle instead of looping', () => {
    const cycle = [page('a', 'b', 0), page('b', 'a', 0)]
    expect(wikiAncestorIds(cycle, 'a')).toEqual(['b', 'a'])
  })
})

describe('collapsed wiki pages', () => {
  beforeEach(() => localStorage.clear())

  it('is remembered per project', () => {
    saveCollapsedWikiPages('acme', 'DEMO', new Set(['docs']))
    expect([...loadCollapsedWikiPages('acme', 'DEMO')]).toEqual(['docs'])
    expect(loadCollapsedWikiPages('acme', 'OTHER').size).toBe(0)
    saveCollapsedWikiPages('acme', 'DEMO', new Set())
    expect(localStorage.length).toBe(0)
  })

  it('falls back to everything expanded on unreadable storage', () => {
    localStorage.setItem('aictiq:wiki-collapsed:acme:DEMO', '{broken')
    expect(loadCollapsedWikiPages('acme', 'DEMO').size).toBe(0)
    localStorage.setItem('aictiq:wiki-collapsed:acme:DEMO', '{"a":1}')
    expect(loadCollapsedWikiPages('acme', 'DEMO').size).toBe(0)
  })
})
