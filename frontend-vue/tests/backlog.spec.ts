import { describe, expect, it } from 'vitest'

import {
  backlogSections, flattenBacklog, loadCollapsedSections, rankMoveForDrop, saveCollapsedSections, sectionEstimate, sectionExpand,
} from '@/lib/backlog'
import type { BacklogSprintSection, TeamBacklog, WorkItem } from '@/api/items'
import { allowsParent, childTypes, opensOnCreate, requiresParent } from '@/lib/hierarchy'

function item(id: string, parentId: string | null = null): WorkItem {
  return {
    id, key: id, type: id === 'E' ? 'epic' : 'feature', title: id, stateId: 'state', descriptionMarkdown: '', descriptionHtml: '', stateCategory: 'proposed', priority: 'none', assigneeId: null, teamId: null, sprintId: null, parentId, points: null, estimateHours: null, remainingHours: null, completedHours: null, dueDate: null, claimedBy: null, claimedAt: null, claimHeartbeatAt: null, version: 1, labels: [], updatedAt: '', isWatching: false, watcherCount: 0,
    rollup: { totalCount: 0, completedCount: 0, pointsTotal: 0, pointsCompleted: 0, remainingHours: 0 },
  }
}

describe('backlog tree and ranks', () => {
  it('flattens expanded hierarchy and retains an orphan at root', () => {
    const rows = flattenBacklog([item('E'), item('F', 'E'), item('O', 'missing')], new Set())
    expect(rows.map((row) => [row.item.key, row.depth])).toEqual([['E', 0], ['F', 1], ['O', 0]])
  })

  it('hides the children of a collapsed row', () => {
    const rows = flattenBacklog([item('E'), item('F', 'E')], new Set(['E']))
    expect(rows.map((row) => [row.item.key, row.hasChildren])).toEqual([['E', true]])
  })

  it('keeps the server rank order instead of sorting by key', () => {
    const rows = flattenBacklog([item('B10'), item('B2'), item('B1')], new Set())
    expect(rows.map((row) => row.item.key)).toEqual(['B10', 'B2', 'B1'])
  })

  it('computes neighbours after removing every selected row', () => {
    const move = rankMoveForDrop([item('A'), item('B'), item('C'), item('D')], new Set(['B', 'C']), 'D')
    expect(move).toEqual({ afterKey: 'A', beforeKey: 'D' })
  })
})

function sprint(id: string, state: 'active' | 'planned', startsOn: string, endsOn: string, items: WorkItem[] = []): BacklogSprintSection {
  return { id, name: `Sprint ${id}`, state, startsOn, endsOn, items, count: items.length, points: 0, remainingHours: 0 }
}

function memoryStorage(): Storage {
  const data = new Map<string, string>()
  return {
    get length() { return data.size },
    clear: () => data.clear(),
    getItem: (key) => data.get(key) ?? null,
    key: (index) => [...data.keys()][index] ?? null,
    removeItem: (key) => { data.delete(key) },
    setItem: (key, value) => { data.set(key, value) },
  }
}

describe('backlog sections', () => {
  const page: TeamBacklog = {
    sprints: [
      sprint('1', 'active', '2026-12-07', '2026-12-21', [item('A')]),
      sprint('2', 'planned', '2026-12-21', '2027-01-04'),
      sprint('3', 'planned', '2027-01-04', '2027-01-18', [item('B')]),
      sprint('4', 'planned', '2027-01-18', '2027-02-01'),
    ],
    backlog: [item('C')], backlogCount: 7, backlogPoints: 13, backlogRemainingHours: 4.25,
  }

  it('shows every open sprint in the server order, then the backlog', () => {
    const sections = backlogSections(page)
    expect(sections.map((section) => [section.id, section.hint])).toEqual([
      ['1', 'Current sprint'], ['2', 'Next sprint'], ['3', 'Planned'], ['4', 'Planned'], ['backlog', 'Not planned into a sprint'],
    ])
    expect(sections[2]!.items.map((entry) => entry.key)).toEqual(['B'])
    expect(sections[4]).toMatchObject({ sprint: null, count: 7, points: 13, dates: null })
    expect(backlogSections(undefined)).toEqual([])
  })

  it('shows a sprint by its inclusive last day', () => {
    expect(backlogSections(page)[0]!.dates).toBe('2026-12-07 – 2026-12-20')
  })

  it('calls the earliest planned sprint next when no sprint is running', () => {
    const sections = backlogSections({ ...page, sprints: page.sprints.slice(1) })
    expect(sections.map((section) => section.hint)).toEqual(['Next sprint', 'Planned', 'Planned', 'Not planned into a sprint'])
  })

  it('sizes a section in the team estimation unit', () => {
    const section = { points: 12.5, remainingHours: 4.25 }
    expect(sectionEstimate(section, 'points')).toBe('12.5 pts')
    expect(sectionEstimate(section, 'hours')).toBe('4.3 h')
    expect(sectionEstimate(section, undefined)).toBe('12.5 pts')
  })

  it('asks for no rows of a collapsed section and keeps the others paged', () => {
    expect(sectionExpand({ backlog: 150, '2': 100 }, new Set(['3', '2']))).toEqual({ backlog: 150, '2': 0, '3': 0 })
    expect(sectionExpand({}, new Set())).toEqual({})
  })

  it('remembers collapsed sections per team and forgets closed sprints', () => {
    const storage = memoryStorage()
    const sections = backlogSections(page)
    saveCollapsedSections('team-a', new Set(['3', 'backlog', 'gone']), sections, storage)
    expect([...loadCollapsedSections('team-a', storage)]).toEqual(['3', 'backlog'])
    expect(loadCollapsedSections('team-b', storage).size).toBe(0)
    saveCollapsedSections('team-a', new Set(), sections, storage)
    expect(storage.length).toBe(0)
    storage.setItem('aictiq.backlog.collapsed.team-c', '{not json')
    expect(loadCollapsedSections('team-c', storage).size).toBe(0)
  })
})

describe('item hierarchy', () => {
  it('lets stories and bugs stand alone or sit under an epic', () => {
    expect(requiresParent('story')).toBe(false)
    expect(requiresParent('bug')).toBe(false)
    expect(allowsParent('epic', 'story')).toBe(true)
    expect(allowsParent('epic', 'bug')).toBe(true)
  })

  it('offers only the children the server accepts', () => {
    expect(childTypes('epic')).toEqual(['story', 'bug', 'feature'])
    expect(childTypes('story')).toEqual(['bug', 'task'])
    expect(childTypes('bug')).toEqual(['task'])
    expect(childTypes('task')).toEqual([])
    expect(requiresParent('feature')).toBe(true)
  })

  it('opens only new stories and bugs for their details', () => {
    expect(opensOnCreate('story')).toBe(true)
    expect(opensOnCreate('bug')).toBe(true)
    expect(opensOnCreate('epic')).toBe(false)
    expect(opensOnCreate('feature')).toBe(false)
    expect(opensOnCreate('task')).toBe(false)
  })
})
