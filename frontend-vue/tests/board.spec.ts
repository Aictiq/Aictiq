import { afterEach, describe, expect, it, vi } from 'vitest'

import {
  columnForState,
  destinationIsAtWipLimit,
  effectiveBoardGrouping,
  groupBoardCards,
  moveBoardCard,
  parseBoardGrouping,
  replaceBoardCard,
  unmappedStates,
  type BoardGroup,
} from '@/lib/board'
import { boardStateLabels, type Board } from '@/api/boards'
import type { WorkItem } from '@/api/items'

const card = (id: string, stateId: string): WorkItem => ({ id, key: `WEB-${id}`, type: 'bug', title: id, stateId, boardColumnId: stateId === 'todo' ? 'todo-column' : 'doing-column', descriptionMarkdown: '', descriptionHtml: '', stateCategory: 'active', priority: 'none', assigneeId: null, teamId: null, sprintId: null, parentId: null, points: null, estimateHours: null, remainingHours: null, completedHours: null, dueDate: null, claimedBy: null, claimedAt: null, claimHeartbeatAt: null, version: 1, labels: [], updatedAt: '', isWatching: false, watcherCount: 0, rollup: { totalCount: 0, completedCount: 0, pointsTotal: 0, pointsCompleted: 0, remainingHours: 0 } })
const board = (): Board => ({ id: 'board', teamId: 'team', kind: 'kanban', swimlane: 'none', cardFields: [], types: ['bug'], version: 1, columns: [{ id: 'todo-column', name: 'Todo', stateIds: ['todo'], generalState: 'new', wipLimit: null, count: 1, wipExceeded: false, cards: [card('1', 'todo')] }, { id: 'doing-column', name: 'Doing', stateIds: ['doing'], generalState: 'doing', wipLimit: 1, count: 0, wipExceeded: false, cards: [] }] })

describe('board column mapping', () => {
  it('maps a state to its configured board column', () => expect(columnForState(board(), 'doing')?.name).toBe('Doing'))
  it('optimistically moves a card without mutating the rollback source', () => {
    const source = board(); const next = moveBoardCard(source, source.columns[0]!.cards[0]!, 'doing', 'doing-column')
    expect(source.columns[0]!.cards).toHaveLength(1); expect(next.columns[0]!.cards).toHaveLength(0)
    expect(next.columns[1]!.cards[0]!.stateId).toBe('doing')
  })
  it('recognizes a destination WIP limit before the write', () => {
    const source = board(); const full = { ...source.columns[1]!, count: 1 }
    expect(destinationIsAtWipLimit(full, source.columns[0]!.cards[0]!)).toBe(true)
  })
  it('reorders a card within its column', () => {
    const source = board()
    source.columns[0]!.cards.push(card('2', 'todo'))
    source.columns[0]!.count = 2
    const next = moveBoardCard(source, source.columns[0]!.cards[1]!, 'todo', 'todo-column', null)
    expect(next.columns[0]!.cards.map((entry) => entry.id)).toEqual(['2', '1'])
  })
})

describe('board settings', () => {
  it('lists workflow states no column shows yet', () => {
    const states = [{ id: 'todo', name: 'Todo' }, { id: 'doing', name: 'Doing' }, { id: 'review', name: 'Review' }]
    expect(unmappedStates(board().columns, states).map((state) => state.name)).toEqual(['Review'])
  })
})

describe('board state labels', () => {
  afterEach(() => vi.unstubAllGlobals())
  const states = [{ id: 'new', name: 'New' }, { id: 'active', name: 'Active' }, { id: 'review', name: 'In Review' }, { id: 'removed', name: 'Removed' }]
  const respond = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'content-type': 'application/json' } })

  it('names states by the board columns that show them', async () => {
    const columns = (name: string) => [{ id: 'c1', name, stateIds: ['new'] }, { id: 'c2', name: 'Doing', stateIds: ['active', 'review'] }]
    vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      if (url.endsWith('/projects/WEB/teams')) return respond([{ id: 't1' }, { id: 't2' }])
      expect(url).toContain('take=0')
      return respond({ columns: columns(url.includes('/teams/t1/') ? 'Backlog' : 'Todo') })
    }))
    const labels = await boardStateLabels('acme', 'WEB', states)
    expect(labels.get('new')).toBe('Backlog / Todo')
    expect(labels.get('active')).toBe('Doing (Active)')
    expect(labels.get('review')).toBe('Doing (In Review)')
    expect(labels.get('removed')).toBe('Removed')
  })

  it('falls back to workflow state names when boards cannot be read', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{}', { status: 500 })))
    expect((await boardStateLabels('acme', 'WEB', states)).get('review')).toBe('In Review')
  })
})

describe('board grouping choice', () => {
  it('prefers the viewer, then the team default, then none', () => {
    expect(effectiveBoardGrouping('', 'epic')).toBe('epic')
    expect(effectiveBoardGrouping('label', 'epic')).toBe('label')
    expect(effectiveBoardGrouping('none', 'epic')).toBe('none')
    expect(effectiveBoardGrouping('', undefined)).toBe('none')
  })
  it('ignores a grouping it does not know and reads known ones without regard to case', () => {
    expect(effectiveBoardGrouping('components', 'Priority')).toBe('priority')
    expect(parseBoardGrouping('toString')).toBeNull()
  })
})

describe('board groups', () => {
  const make = (id: string, fields: Partial<WorkItem> = {}): WorkItem => ({ ...card(id, 'todo'), ...fields })
  const label = (id: string, name: string, group: string | null = null) => ({ id, name, color: null, group })
  const read = (groups: BoardGroup[]) =>
    groups.map((group) => [group.label, group.entries.map((entry) => entry.card.id)])

  it('keeps one unnamed group when the board is not grouped', () => {
    expect(read(groupBoardCards([make('2'), make('1')], 'none'))).toEqual([[null, ['2', '1']]])
    expect(groupBoardCards([], 'epic')).toEqual([])
  })

  it('names assignees, also ones who left, and never shows an id', () => {
    const cards = [
      make('1'),
      make('2', { assigneeId: 'u-marko', assigneeName: 'Old name' }),
      make('3', { assigneeId: 'u-left', assigneeName: 'Lena Leaver' }),
      make('4', { assigneeId: 'u-ana' }),
      make('5', { assigneeId: 'u-gone' }),
      make('6', { assigneeId: 'u-marko' }),
    ]
    const members = [{ userId: 'u-marko', displayName: 'Marko' }, { userId: 'u-ana', displayName: 'ana' }]
    expect(read(groupBoardCards(cards, 'assignee', { members }))).toEqual([
      ['ana', ['4']],
      ['Lena Leaver', ['3']],
      ['Marko', ['2', '6']],
      ['Unknown person', ['5']],
      ['Unassigned', ['1']],
    ])
  })

  it('keeps two people with the same name apart', () => {
    const cards = [make('1', { assigneeId: 'b', assigneeName: 'Ana' }), make('2', { assigneeId: 'a', assigneeName: 'Ana' })]
    expect(read(groupBoardCards(cards, 'assignee'))).toEqual([['Ana', ['2']], ['Ana', ['1']]])
  })

  it('shows epics and features as key and title, sorted by title', () => {
    const cards = [
      make('1', { epic: { key: 'WEB-9', title: 'Search' }, feature: null }),
      make('2', { epic: null, feature: null }),
      make('3', { epic: { key: 'WEB-20', title: 'Checkout' }, feature: { key: 'WEB-21', title: 'Payments' } }),
    ]
    expect(read(groupBoardCards(cards, 'epic'))).toEqual([
      ['WEB-20 Checkout', ['3']],
      ['WEB-9 Search', ['1']],
      ['No epic', ['2']],
    ])
    expect(read(groupBoardCards(cards, 'feature'))).toEqual([
      ['WEB-21 Payments', ['3']],
      ['No feature', ['1', '2']],
    ])
  })

  it('repeats a card under each of its labels with a slot of its own', () => {
    const groups = groupBoardCards(
      [make('1', { labels: [label('l-ui', 'ui'), label('l-api', 'api', 'area')] }), make('2'), make('3', { labels: [label('l-ui', 'ui')] })],
      'label',
    )
    expect(read(groups)).toEqual([['area: api', ['1']], ['ui', ['1', '3']], ['No label', ['2']]])
    expect(groups.flatMap((group) => group.entries.map((entry) => entry.slot))).toEqual(['1', '1:l-ui', '3', '2'])
  })

  it('orders priority from highest to lowest', () => {
    const cards = (['none', 'low', 'urgent', 'medium', 'high'] as const).map((priority) => make(priority, { priority }))
    expect(groupBoardCards(cards, 'priority').map((group) => group.label)).toEqual(['Urgent', 'High', 'Medium', 'Low', 'No priority'])
  })

  it('orders sprints by date, with cards outside any sprint last', () => {
    const sprints = [{ id: 's-b', name: 'Alpha', startsOn: '2026-12-28' }, { id: 's-a', name: 'Zulu', startsOn: '2026-12-14' }]
    const cards = [make('1'), make('2', { sprintId: 's-b' }), make('3', { sprintId: 's-x' }), make('4', { sprintId: 's-a' })]
    expect(read(groupBoardCards(cards, 'sprint', { sprints }))).toEqual([
      ['Zulu', ['4']],
      ['Alpha', ['2']],
      ['Unknown sprint', ['3']],
      ['No sprint', ['1']],
    ])
    expect(groupBoardCards([make('2', { sprintId: 's-b' })], 'sprint')[0]?.label).toBe('Loading sprint…')
  })

  it('gives every column the same group order, whatever its cards', () => {
    const epics = ['Delta', 'alpha', 'Charlie', 'bravo'].map((title, index) => ({ key: `WEB-${index}`, title }))
    const order = (titles: string[]) =>
      groupBoardCards(titles.map((title) => make(title, { epic: epics.find((epic) => epic.title === title) })), 'epic')
        .map((group) => group.entries[0]!.card.id)
    expect(order(['Delta', 'bravo', 'alpha'])).toEqual(['alpha', 'bravo', 'Delta'])
    expect(order(['Charlie', 'Delta', 'bravo'])).toEqual(['bravo', 'Charlie', 'Delta'])
  })

  it('keeps what only the board knows when an edited card is put back', () => {
    const source = board()
    const epic = { key: 'WEB-9', title: 'Search' }
    source.columns[0]!.cards[0] = { ...source.columns[0]!.cards[0]!, epic, scheduledRunAt: '2026-12-18T08:00:00Z' }
    const next = replaceBoardCard(source, { ...card('1', 'todo'), assigneeId: 'u1', epic: null, scheduledRunAt: null })
    expect(next.columns[0]!.cards[0]).toMatchObject({ assigneeId: 'u1', epic, scheduledRunAt: '2026-12-18T08:00:00Z' })
  })
})
