import { flushPromises, mount } from '@vue/test-utils'
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import {
  addRetroComment,
  deleteRetroComment,
  getRetroDiscussion,
  retroDiscussionKey,
  setRetroReaction,
  type RetroDiscussion,
} from '@/api/retroDiscussion'
import type { RetroBoard, RetroCard } from '@/api/retros'
import ReactionBar from '@/components/common/ReactionBar.vue'
import RetroDiscussList from '@/components/retros/RetroDiscussList.vue'
import { ConflictError } from '@/utils/api'

vi.mock('@/api/retroDiscussion', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/retroDiscussion')>()),
  getRetroDiscussion: vi.fn(),
  addRetroComment: vi.fn(),
  deleteRetroComment: vi.fn(),
  setRetroReaction: vi.fn(),
}))
const toast = vi.hoisted(() => ({ error: vi.fn() }))
vi.mock('@/composables/useToast', () => ({ useToast: () => toast }))

const ana = { id: 'u-ana', displayName: 'Ana Kovač', avatarKey: null, isAgent: false }
const bob = { id: 'u-bob', displayName: 'Bob Builder', avatarKey: null, isAgent: false }
const card = (id: string, overrides: Partial<RetroCard> = {}): RetroCard => ({
  id,
  columnId: 'c1',
  groupId: null,
  text: `Card ${id}`,
  author: null,
  mine: false,
  canEdit: false,
  votes: 1,
  myVotes: 0,
  version: 0,
  ...overrides,
})
/** Discuss: the lone card k3, then the group g1 of k1 and k2. */
const board = (isAnonymous: boolean): RetroBoard => ({
  id: 'r1',
  projectKey: 'WEB',
  teamId: 't1',
  sprintId: 's1',
  sprintName: 'Sprint 7',
  sprintState: 'active',
  phase: 'discuss',
  facilitator: bob,
  isAnonymous,
  hideCardsWhileWriting: true,
  moodCheck: false,
  voting: { votesPerPerson: 5, maxPerTarget: 3, remaining: 5, totalsVisible: true },
  timer: null,
  serverNow: '2030-01-01T00:00:00Z',
  viewer: { canParticipate: true, isFacilitator: false, canHandOff: false, readOnlyReason: 'none' },
  columns: [
    {
      id: 'c1',
      name: 'Went well',
      position: 0,
      cardCount: 3,
      cards: [card('k1', { groupId: 'g1' }), card('k2', { groupId: 'g1' }), card('k3')],
    },
  ],
  groups: [{ id: 'g1', columnId: 'c1', title: 'Deploys', votes: 2, myVotes: 0, version: 1 }],
  ranking: [
    { groupId: null, cardId: 'k3', votes: 3 },
    { groupId: 'g1', cardId: null, votes: 2 },
  ],
  version: 3,
  createdAt: '2030-01-01T00:00:00Z',
})
const anonymousDiscussion = (canWrite = true): RetroDiscussion => ({
  retroId: 'r1',
  phase: canWrite ? 'discuss' : 'done',
  isAnonymous: true,
  canWrite,
  threads: [
    {
      cardId: 'k3',
      groupId: null,
      comments: [
        {
          id: 'm1',
          text: 'Someone else said this',
          author: null,
          mine: false,
          canDelete: false,
          createdAt: null,
        },
        {
          id: 'm2',
          text: 'I said this',
          author: null,
          mine: true,
          canDelete: canWrite,
          createdAt: null,
        },
      ],
      reactions: [{ emoji: '👍', count: 2, reactedByMe: true, users: null }],
    },
  ],
})
const namedDiscussion: RetroDiscussion = {
  retroId: 'r1',
  phase: 'discuss',
  isAnonymous: false,
  canWrite: true,
  threads: [
    {
      cardId: null,
      groupId: 'g1',
      comments: [
        {
          id: 'm3',
          text: 'Named',
          author: ana,
          mine: false,
          canDelete: false,
          createdAt: '2029-12-31T23:00:00Z',
        },
      ],
      reactions: [{ emoji: '🎉', count: 2, reactedByMe: false, users: [ana, bob] }],
    },
  ],
}

let client: QueryClient
let wrapper: ReturnType<typeof mount>
async function render(retro: RetroBoard, discussion: RetroDiscussion) {
  vi.mocked(getRetroDiscussion).mockResolvedValue(discussion)
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  wrapper = mount(RetroDiscussList, {
    props: { slug: 'org', retro },
    global: { plugins: [[VueQueryPlugin, { queryClient: client }]] },
  })
  await flushPromises()
  return wrapper
}
const threads = () => wrapper.findAll('[data-testid="retro-thread"]')

beforeEach(() => vi.resetAllMocks())
afterEach(() => {
  wrapper?.unmount()
  client?.clear()
})

describe('retro discussion', () => {
  it('shows no name, time or reactor in an anonymous retro, and marks your comment only by its Delete', async () => {
    // The server never sends names in an anonymous retro; even if a payload carried them (a
    // stale cache, a bug), none may show.
    const leaky = anonymousDiscussion()
    leaky.threads[0]!.comments[0] = {
      ...leaky.threads[0]!.comments[0]!,
      author: ana,
      createdAt: '2029-12-31T23:00:00Z',
    }
    leaky.threads[0]!.reactions[0] = { ...leaky.threads[0]!.reactions[0]!, users: [ana] }
    const retro = board(true)
    retro.columns[0]!.cards[2] = card('k3', { author: ana })
    await render(retro, leaky)
    const [onCard, onGroup] = threads()
    const comments = onCard!.findAll('[data-testid="retro-comment"]')
    expect(comments.map((x) => x.text())).toEqual(['Someone else said this', 'I said this'])
    expect(onCard!.find('[data-testid="retro-comment-meta"]').exists()).toBe(false)
    expect(comments[0]!.find('[data-testid="retro-comment-delete"]').exists()).toBe(false)
    expect(comments[1]!.find('[data-testid="retro-comment-delete"]').classes()).toContain(
      'opacity-0',
    )
    const chip = onCard!.get('[aria-label="Thumbs up: 2, you reacted"]')
    expect(chip.attributes('title')).toBeUndefined()
    expect(wrapper.html()).not.toContain('Ana')
    expect(wrapper.find('time').exists()).toBe(false)
    // The group has nothing yet, and can be commented on and reacted to.
    expect(onGroup!.findAll('[data-testid="retro-comment"]')).toHaveLength(0)
    expect(onGroup!.find('[data-testid="retro-comment-open"]').exists()).toBe(true)
  })

  it('names authors and who reacted in a named retro', async () => {
    await render(board(false), namedDiscussion)
    const onGroup = threads()[1]!
    expect(onGroup.get('[data-testid="retro-comment-meta"]').text()).toContain('Ana Kovač')
    expect(onGroup.get('time').attributes('datetime')).toBe('2029-12-31T23:00:00Z')
    expect(onGroup.get('[aria-label="Celebrate: 2"]').attributes('title')).toBe(
      'Ana Kovač, Bob Builder',
    )
  })

  it('adds a comment to the line it is under and shows the answer', async () => {
    await render(board(true), anonymousDiscussion())
    const answer: RetroDiscussion = {
      ...anonymousDiscussion(),
      threads: [
        ...anonymousDiscussion().threads,
        {
          cardId: null,
          groupId: 'g1',
          comments: [
            {
              id: 'm9',
              text: 'New point',
              author: null,
              mine: true,
              canDelete: true,
              createdAt: null,
            },
          ],
          reactions: [],
        },
      ],
    }
    vi.mocked(addRetroComment).mockResolvedValue(answer)
    const onGroup = threads()[1]!
    await onGroup.get('[data-testid="retro-comment-open"]').trigger('click')
    await onGroup.get('textarea').setValue('  New point ')
    await onGroup.get('[data-testid="retro-comment-composer"]').trigger('submit')
    await flushPromises()
    expect(addRetroComment).toHaveBeenCalledWith('org', 'r1', { groupId: 'g1' }, 'New point')
    expect(client.getQueryData(retroDiscussionKey('org', 'r1'))).toEqual(answer)
    expect(threads()[1]!.text()).toContain('New point')
    expect(threads()[1]!.find('[data-testid="retro-comment-composer"]').exists()).toBe(false)
  })

  it('toggles your reaction and deletes your comment', async () => {
    await render(board(true), anonymousDiscussion())
    vi.mocked(setRetroReaction).mockResolvedValue(anonymousDiscussion())
    vi.mocked(deleteRetroComment).mockResolvedValue(anonymousDiscussion())
    const onCard = threads()[0]!
    await onCard.get('[aria-label="Thumbs up: 2, you reacted"]').trigger('click')
    await flushPromises()
    expect(setRetroReaction).toHaveBeenCalledWith('org', 'r1', { cardId: 'k3' }, '👍', false)
    await onCard.get('[aria-label="Add reaction"]').trigger('click')
    await onCard.get('[aria-label="Heart"]').trigger('click')
    await flushPromises()
    expect(setRetroReaction).toHaveBeenLastCalledWith('org', 'r1', { cardId: 'k3' }, '❤️', true)
    await onCard.get('[data-testid="retro-comment-delete"]').trigger('click')
    await flushPromises()
    expect(deleteRetroComment).toHaveBeenCalledWith('org', 'r1', 'm2')
  })

  it('keeps your Delete invisible while a reaction is being saved', async () => {
    await render(board(true), anonymousDiscussion())
    vi.mocked(setRetroReaction).mockReturnValue(new Promise(() => {}))
    const onCard = threads()[0]!
    await onCard.get('[aria-label="Thumbs up: 2, you reacted"]').trigger('click')
    await flushPromises()
    // The reaction is in flight: the bar waits for it.
    expect(onCard.get('[aria-label="Add reaction"]').attributes('disabled')).toBeDefined()
    // A disabled style would win over opacity-0 and show whose comment this is on a shared screen.
    const remove = onCard.get('[data-testid="retro-comment-delete"]')
    expect(remove.attributes('disabled')).toBeUndefined()
    expect(remove.classes()).toContain('opacity-0')
    expect(remove.classes().filter((x) => x.startsWith('disabled:'))).toEqual([])
    // Clicking it meanwhile does nothing rather than racing the reaction.
    await remove.trigger('click')
    expect(deleteRetroComment).not.toHaveBeenCalled()
  })

  it('refetches the retro when a write is refused because it moved on', async () => {
    await render(board(true), anonymousDiscussion())
    vi.mocked(setRetroReaction).mockRejectedValue(
      new ConflictError(409, 'The retrospective is done.'),
    )
    const invalidate = vi.spyOn(client, 'invalidateQueries')
    await threads()[0]!.get('[aria-label="Thumbs up: 2, you reacted"]').trigger('click')
    await flushPromises()
    expect(invalidate).toHaveBeenCalledWith({ queryKey: ['retro', 'org', 'r1'] })
    expect(toast.error).toHaveBeenCalled()
  })

  it('is read-only once the retro is done', async () => {
    await render(board(true), anonymousDiscussion(false))
    expect(wrapper.find('[data-testid="retro-comment-open"]').exists()).toBe(false)
    expect(wrapper.find('[aria-label="Add reaction"]').exists()).toBe(false)
    expect(wrapper.find('[data-testid="retro-comment-delete"]').exists()).toBe(false)
    expect(
      wrapper.get('[aria-label="Thumbs up: 2, you reacted"]').attributes('disabled'),
    ).toBeDefined()
    expect(threads()[0]!.findAll('[data-testid="retro-comment"]')).toHaveLength(2)
  })
})

describe('reaction bar', () => {
  it('asks its owner to toggle and leaves names out when told to', async () => {
    const bar = mount(ReactionBar, {
      props: {
        reactions: [{ emoji: '👀', count: 1, reactedByMe: false, users: [ana] }],
        canReact: true,
        showNames: false,
      },
    })
    const chip = bar.get('[aria-label="Eyes: 1"]')
    expect(chip.attributes('title')).toBeUndefined()
    await chip.trigger('click')
    expect(bar.emitted('toggle')).toEqual([['👀']])
    await bar.setProps({ busy: true })
    await chip.trigger('click')
    expect(bar.emitted('toggle')).toHaveLength(1)
    bar.unmount()
  })
})
