import { apiFetch } from '@/utils/api'
import type { RetroPerson, RetroPhase } from '@/api/retros'

/**
 * One comment on a discussion entry. In an anonymous retro `author` and `createdAt` are null
 * for everyone, the author included; `mine` is the only trace of who wrote it, and only ever
 * about the viewer. Comments are never edited, only deleted by their author.
 */
export interface RetroComment {
  id: string
  text: string
  author: RetroPerson | null
  mine: boolean
  canDelete: boolean
  createdAt: string | null
}

/** One emoji on a discussion entry; `users` is null in an anonymous retro, where only counts show. */
export interface RetroReaction {
  emoji: string
  count: number
  reactedByMe: boolean
  users: RetroPerson[] | null
}

/** What was said about one entry: a group or an ungrouped card, exactly one of them. */
export interface RetroThread {
  cardId: string | null
  groupId: string | null
  comments: RetroComment[]
  reactions: RetroReaction[]
}

/** A retro's discussion for this viewer; only entries with a comment or a reaction are listed. */
export interface RetroDiscussion {
  retroId: string
  phase: RetroPhase
  isAnonymous: boolean
  /** Someone who can take part, while discussing. */
  canWrite: boolean
  threads: RetroThread[]
}

/** What a comment or a reaction is about: an ungrouped card or a group. */
export type RetroDiscussionTarget = { cardId: string } | { groupId: string }

export const getRetroDiscussion = (slug: string, retroId: string) =>
  apiFetch<RetroDiscussion>(`/orgs/${slug}/retros/${retroId}/discussion`)

/** Adds the caller's comment, plain text, while discussing; the answer is the whole discussion. */
export const addRetroComment = (
  slug: string,
  retroId: string,
  target: RetroDiscussionTarget,
  text: string,
) =>
  apiFetch<RetroDiscussion>(`/orgs/${slug}/retros/${retroId}/comments`, {
    method: 'POST',
    body: { ...target, text },
  })

/** Deletes one of the caller's own comments, while discussing. */
export const deleteRetroComment = (slug: string, retroId: string, commentId: string) =>
  apiFetch<RetroDiscussion>(`/orgs/${slug}/retros/${retroId}/comments/${commentId}`, {
    method: 'DELETE',
  })

/** Puts the caller's reaction on the entry, or takes it back with `reacted` false. */
export const setRetroReaction = (
  slug: string,
  retroId: string,
  target: RetroDiscussionTarget,
  emoji: string,
  reacted: boolean,
) =>
  apiFetch<RetroDiscussion>(`/orgs/${slug}/retros/${retroId}/reactions`, {
    method: 'PUT',
    body: { ...target, emoji, reacted },
  })

/** Under the retro's key, so a `retro.changed` push refreshes it. */
export const retroDiscussionKey = (slug: string, retroId: string) => [
  'retro',
  slug,
  retroId,
  'discussion',
]

export const RETRO_COMMENT_TEXT_MAX = 1000
