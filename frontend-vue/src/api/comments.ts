import { apiFetch } from '@/utils/api'

export interface CommentAuthor {
  id: string
  displayName: string
  avatarKey: string | null
  isAgent: boolean
}

export interface CommentReaction {
  emoji: string
  count: number
  reactedByMe: boolean
  users: CommentAuthor[]
}

export const commentReactionOptions = [
  { emoji: '👍', label: 'Thumbs up' },
  { emoji: '👎', label: 'Thumbs down' },
  { emoji: '❤️', label: 'Heart' },
  { emoji: '🎉', label: 'Celebrate' },
  { emoji: '👀', label: 'Eyes' },
  { emoji: '✅', label: 'Check mark' },
] as const

export interface CommentRevision {
  id: string
  bodyMarkdown: string
  bodyHtml: string
  editedBy: string
  editedAt: string
}

export interface WorkItemComment {
  id: string
  author: CommentAuthor
  bodyMarkdown: string
  bodyHtml: string
  createdAt: string
  editedAt: string | null
  deletedAt: string | null
  mentions: string[]
  canReact: boolean
  reactions: CommentReaction[]
  revisions: CommentRevision[]
  /** The first comment of the thread this one answers; null when it starts a thread. */
  parentCommentId: string | null
  /**
   * Only on a create or edit: tags that fit more than one person, so nobody was told. The
   * author has to pick the person from the list, which writes a tag naming only them.
   */
  ambiguousMentions?: string[] | null
}

export interface CommentPage {
  items: WorkItemComment[]
  page: number
  pageSize: number
  totalCount: number
}

const base = (slug: string, itemKey: string) => `/orgs/${slug}/items/${itemKey}/comments`

export const listComments = (
  slug: string,
  itemKey: string,
  { page = 1, order = 'asc' }: { page?: number; order?: 'asc' | 'desc' } = {},
) => apiFetch<CommentPage>(`${base(slug, itemKey)}?page=${page}&order=${order}`)

export const createComment = (
  slug: string,
  itemKey: string,
  bodyMarkdown: string,
  parentCommentId: string | null = null,
) =>
  apiFetch<WorkItemComment>(base(slug, itemKey), {
    method: 'POST',
    body: { bodyMarkdown, parentCommentId },
  })

export const updateComment = (
  slug: string,
  itemKey: string,
  commentId: string,
  bodyMarkdown: string,
) =>
  apiFetch<WorkItemComment>(`${base(slug, itemKey)}/${commentId}`, {
    method: 'PATCH',
    body: { bodyMarkdown },
  })

export const deleteComment = (slug: string, itemKey: string, commentId: string) =>
  apiFetch<void>(`${base(slug, itemKey)}/${commentId}`, { method: 'DELETE' })

export const reactToComment = (slug: string, itemKey: string, commentId: string, emoji: string) =>
  apiFetch<void>(`${base(slug, itemKey)}/${commentId}/reactions`, {
    method: 'PUT',
    body: { emoji },
  })

export const unreactFromComment = (
  slug: string,
  itemKey: string,
  commentId: string,
  emoji: string,
) =>
  apiFetch<void>(`${base(slug, itemKey)}/${commentId}/reactions/${encodeURIComponent(emoji)}`, {
    method: 'DELETE',
  })
