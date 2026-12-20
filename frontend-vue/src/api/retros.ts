import { apiFetch } from '@/utils/api'
import type { WorkItemType } from '@/api/items'
import type { SprintState } from '@/api/sprints'
import type { StateCategory } from '@/components/common/StateBadge.vue'

/** Forward only. Setup comes before anyone writes; Done is final. */
export type RetroPhase = 'setup' | 'write' | 'group' | 'vote' | 'discuss' | 'done'

export type RetroReadOnlyReason = 'none' | 'archived' | 'orgReadOnly' | 'done'

export interface RetroPerson {
  id: string
  displayName: string
  avatarKey: string | null
  isAgent: boolean
}

export interface RetroCard {
  id: string
  columnId: string
  groupId: string | null
  text: string
  /** Null in an anonymous retro, for everyone, the author included. */
  author: RetroPerson | null
  mine: boolean
  canEdit: boolean
  /** Totals show from Discuss on; null before. */
  votes: number | null
  myVotes: number
  version: number
}

export interface RetroColumn {
  id: string
  name: string
  position: number
  /** While writing, the only sign of other people's cards. */
  cardCount: number
  cards: RetroCard[]
}

export interface RetroGroup {
  id: string
  columnId: string
  title: string
  votes: number | null
  myVotes: number
  version: number
}

/** One line of the Discuss ranking: a group or an ungrouped card, exactly one of them. */
export interface RetroRank {
  groupId: string | null
  cardId: string | null
  votes: number
}

/** What the viewer may do; every control on the retro page follows it. */
export interface RetroViewer {
  canParticipate: boolean
  isFacilitator: boolean
  canHandOff: boolean
  readOnlyReason: RetroReadOnlyReason
}

export interface RetroBoard {
  id: string
  projectKey: string
  teamId: string
  sprintId: string
  sprintName: string
  sprintState: SprintState
  phase: RetroPhase
  facilitator: RetroPerson
  /** Cards are shown without their author, to everyone; chosen in Prepare only. */
  isAnonymous: boolean
  /** While writing, each person sees only their own cards (and counts); on by default. */
  hideCardsWhileWriting: boolean
  /** Whether the retro opens with an anonymous mood check; chosen in Prepare only. */
  moodCheck: boolean
  voting: {
    votesPerPerson: number
    maxPerTarget: number
    /** The viewer's votes not yet cast; null for someone who cannot take part. */
    remaining: number | null
    /** From Discuss on: cards and groups carry totals, and `ranking` is filled. */
    totalsVisible: boolean
  }
  timer: { endsAt: string; seconds: number } | null
  serverNow: string
  viewer: RetroViewer
  columns: RetroColumn[]
  groups: RetroGroup[]
  /** Groups and ungrouped cards, most votes first; null until Discuss. */
  ranking: RetroRank[] | null
  version: number
  createdAt: string
}

export interface RetroSummary {
  id: string
  sprintId: string
  sprintName: string
  sprintStartsOn: string
  sprintEndsOn: string
  phase: RetroPhase
  facilitator: RetroPerson
  cardCount: number
  actionCount: number
  /** Actions whose item is not completed or removed, counted when the list is read. */
  openActionCount: number
  createdAt: string
  /** When it moved to Done; null while it runs. */
  completedAt: string | null
}

export const retroPhaseLabels: Record<RetroPhase, string> = {
  setup: 'Prepare',
  write: 'Write',
  group: 'Group',
  vote: 'Vote',
  discuss: 'Discuss',
  done: 'Done',
}

/** The team's retros, newest sprint first. */
export const listRetros = (slug: string, teamId: string) =>
  apiFetch<RetroSummary[]>(`/orgs/${slug}/teams/${teamId}/retros`)

export const getRetro = (slug: string, retroId: string) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}`)

export type RetroExportFormat = 'md' | 'csv'

/**
 * Where the browser downloads the retro as a file: the caller's own board, so it never holds
 * more than their screen. A plain same-origin link, which sends the session cookie.
 */
export const retroExportHref = (slug: string, retroId: string, format: RetroExportFormat) =>
  `/api/v1/orgs/${slug}/retros/${retroId}/export?format=${format}`

/** Starts the sprint's retro, or opens the one it already has. */
export const startRetro = (slug: string, sprintId: string, template?: string) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/sprints/${sprintId}/retro`, {
    method: 'POST',
    body: template ? { template } : {},
  })

export const handOffRetro = (slug: string, retroId: string, userId: string, version: number) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/facilitator`, {
    method: 'POST',
    body: { userId, version },
  })

/** A built-in set of columns a retro starts from; the retro keeps its own copy. */
export interface RetroTemplate {
  key: string
  name: string
  columns: string[]
}

export const listRetroTemplates = (slug: string) =>
  apiFetch<RetroTemplate[]>(`/orgs/${slug}/retro-templates`)

/**
 * Replaces the retro's columns with this list, in order, before writing starts. A column
 * with an id keeps it (and can be renamed); one without is new; one left out is removed.
 */
export const replaceRetroColumns = (
  slug: string,
  retroId: string,
  columns: { id?: string; name: string }[],
  version: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/columns`, {
    method: 'PUT',
    body: { columns, version },
  })

/** Moves the retro forward to a later phase; it never goes back, and Done is final. */
export const moveRetroPhase = (slug: string, retroId: string, phase: RetroPhase, version: number) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/phase`, {
    method: 'POST',
    body: { phase, version },
  })

/**
 * Starts the facilitator's countdown from the server's now (30 to 3600 seconds), or stops
 * it with null. Reaching zero never moves the phase on.
 */
export const setRetroTimer = (
  slug: string,
  retroId: string,
  seconds: number | null,
  version: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/timer`, {
    method: 'PUT',
    body: { seconds, version },
  })

export interface RetroSettings {
  isAnonymous?: boolean
  hideCardsWhileWriting?: boolean
  /** Turning it off clears every score. */
  moodCheck?: boolean
  votesPerPerson?: number
  maxVotesPerTarget?: number
}

/**
 * The facilitator's settings; anonymity, hiding and the mood check change only in Prepare,
 * the vote limits until voting starts.
 */
export const updateRetroSettings = (
  slug: string,
  retroId: string,
  settings: RetroSettings,
  version: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}`, {
    method: 'PATCH',
    body: { ...settings, version },
  })

/** Adds the caller's card while writing; the answer is the board as the caller sees it. */
export const addRetroCard = (slug: string, retroId: string, columnId: string, text: string) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/cards`, {
    method: 'POST',
    body: { columnId, text },
  })

/** Rewrites one of the caller's own cards, until grouping starts. */
export const editRetroCard = (
  slug: string,
  retroId: string,
  cardId: string,
  text: string,
  version: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/cards/${cardId}`, {
    method: 'PATCH',
    body: { text, version },
  })

/** Deletes one of the caller's own cards, until grouping starts. */
export const deleteRetroCard = (slug: string, retroId: string, cardId: string) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/cards/${cardId}`, { method: 'DELETE' })

/**
 * Drops a card on another of its column while grouping: it joins the target's group, or the
 * two make a new one. The groups the caller saw both cards in make it a compare-and-swap: a
 * 409 means someone regrouped them since, and the board should be refetched.
 */
export const groupRetroCard = (
  slug: string,
  retroId: string,
  card: Pick<RetroCard, 'id' | 'groupId'>,
  target: Pick<RetroCard, 'id' | 'groupId'>,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/cards/${card.id}/group`, {
    method: 'POST',
    body: {
      targetCardId: target.id,
      expectedGroupId: card.groupId,
      expectedTargetGroupId: target.groupId,
    },
  })

/** Takes a card out of the group the caller saw it in; out of a group of two, the group dissolves. */
export const ungroupRetroCard = (
  slug: string,
  retroId: string,
  card: Pick<RetroCard, 'id' | 'groupId'>,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/cards/${card.id}/ungroup`, {
    method: 'POST',
    body: { expectedGroupId: card.groupId },
  })

/** Retitles a group while grouping; a blank title clears it. */
export const renameRetroGroup = (
  slug: string,
  retroId: string,
  groupId: string,
  title: string,
  version: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/groups/${groupId}`, {
    method: 'PATCH',
    body: { title, version },
  })

/** What a vote is for: an ungrouped card or a group. */
export type RetroVoteTarget = { cardId: string } | { groupId: string }

/**
 * Sets how many of the caller's votes the target holds (0 takes them back), while voting. Over
 * the per-target limit or the votes left is a 409 `retro-vote-limit`.
 */
export const setRetroVote = (
  slug: string,
  retroId: string,
  target: RetroVoteTarget,
  count: number,
) =>
  apiFetch<RetroBoard>(`/orgs/${slug}/retros/${retroId}/votes`, {
    method: 'PUT',
    body: { ...target, count },
  })

/**
 * A retro's action: a work item made from a card or a group, shown as the item is now (its
 * state, owner and due date are read from the item, never copied).
 */
export interface RetroAction {
  id: string
  itemId: string
  itemKey: string
  type: WorkItemType
  title: string
  stateName: string
  stateCategory: StateCategory
  assignee: RetroPerson | null
  dueDate: string | null
  sprintId: string | null
  /** The card it was made from; null for a group. */
  cardId: string | null
  /** The group it was made from; null for a card. */
  groupId: string | null
  createdAt: string
}

/** The team's most recent retro whose sprint started before this retro's sprint. */
export interface RetroPreviousRetro {
  id: string
  sprintId: string
  sprintName: string
}

export interface RetroActions {
  /** Oldest first. */
  actions: RetroAction[]
  /** The previous retro; null for the team's first. */
  previousRetro: RetroPreviousRetro | null
  /** The previous retro's actions whose item is not completed or removed, as they are now. */
  previous: RetroAction[]
}

/** A new action: from exactly one card or one group. */
export interface NewRetroAction {
  cardId?: string
  groupId?: string
  title: string
  /** A story by default; a task needs `parentKey`. */
  type: 'story' | 'task'
  parentKey?: string
  assigneeId?: string
  /** yyyy-mm-dd. */
  dueDate?: string
  /** `next` plans it into the team's earliest planned sprint; absent leaves it in the backlog. */
  sprint?: 'next'
}

export const listRetroActions = (slug: string, retroId: string) =>
  apiFetch<RetroActions>(`/orgs/${slug}/retros/${retroId}/actions`)

/** Makes the action's item and links it to the retro; the facilitator's, from Discuss on. */
export const addRetroAction = (slug: string, retroId: string, action: NewRetroAction) =>
  apiFetch<RetroAction>(`/orgs/${slug}/retros/${retroId}/actions`, { method: 'POST', body: action })

/** Unlinks an action from the retro; its item stays as it is. */
export const removeRetroAction = (slug: string, retroId: string, actionId: string) =>
  apiFetch<void>(`/orgs/${slug}/retros/${retroId}/actions/${actionId}`, { method: 'DELETE' })

/**
 * Rewrites a done retro's wiki page from the retro as it is now, without a chat message; the
 * facilitator's. Accepted at once: the page follows a moment later, written by the workers.
 */
export const updateRetroSummary = (slug: string, retroId: string) =>
  apiFetch<void>(`/orgs/${slug}/retros/${retroId}/summary`, { method: 'POST' })

/**
 * A done retro's page in the project's wiki, or null while it is not written yet (or the viewer
 * may not read it). Under the retro's key, so a `retro.changed` push refreshes it.
 */
export const retroWikiPageKey = (slug: string, retroId: string) => [
  'retro',
  slug,
  retroId,
  'wiki-page',
]

/** The templates are built in and the same for every organization's retros. */
export const retroTemplatesKey = (slug: string) => ['retro-templates', slug]
/** The retro's own query key; realtime pushes invalidate it. */
export const retroKey = (slug: string, retroId: string) => ['retro', slug, retroId]
/**
 * A team's retro list, which the sprint screens also read to map a sprint to its retro.
 * 'items' marks it as work data: each retro counts its open actions, so closing an action
 * item refetches it like any other view of items.
 */
export const retrosKey = (slug: string, teamId: string) => ['retros', slug, teamId, 'items']
/**
 * A retro's actions. Under the retro's key, so a `retro.changed` push refreshes it, and carrying
 * `items`, so a change to an action's item (a move, a new owner) refreshes it too.
 */
export const retroActionsKey = (slug: string, retroId: string) => [
  'retro',
  slug,
  retroId,
  'actions',
  'items',
]
