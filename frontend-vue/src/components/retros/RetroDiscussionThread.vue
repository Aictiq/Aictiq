<script setup lang="ts">
import { computed, ref } from 'vue'
import { MessageSquare, Trash2 } from '@lucide/vue'

import {
  addRetroComment,
  deleteRetroComment,
  RETRO_COMMENT_TEXT_MAX,
  setRetroReaction,
  type RetroComment,
  type RetroDiscussion,
  type RetroDiscussionTarget,
  type RetroThread,
} from '@/api/retroDiscussion'
import ReactionBar from '@/components/common/ReactionBar.vue'
import RetroTextComposer from '@/components/retros/RetroTextComposer.vue'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'
import { relativeTime } from '@/utils/notifications'

/**
 * The comments and reactions on one line of the Discuss list, as the server sent them to this
 * viewer. In an anonymous retro nothing names who wrote or reacted: the server sends no author,
 * no time and no names, and this shows none even if one arrived. A person's own comment is
 * marked only by its Delete button, which is invisible unless pointed at or focused, in every
 * state (it is never disabled, since a disabled style would show it), so a shared screen does
 * not give its author away.
 */
const props = defineProps<{
  slug: string
  retroId: string
  target: RetroDiscussionTarget
  thread: RetroThread | null
  canWrite: boolean
  isAnonymous: boolean
  /** What the line is, for screen readers: "the card “…”" or "the group “…”". */
  subject: string
}>()
const emit = defineEmits<{ changed: [discussion: RetroDiscussion]; stale: [] }>()
const toast = useToast()
const composing = ref(false)
const busy = ref(false)
const comments = computed(() => props.thread?.comments ?? [])
const reactions = computed(() => props.thread?.reactions ?? [])
const authorOf = (entry: RetroComment) => (props.isAnonymous ? null : entry.author)
const timeOf = (entry: RetroComment) => (props.isAnonymous ? null : entry.createdAt)

function failed(error: unknown, message: string) {
  // A 409 is the retro moving on (or being done): the page refetches and shows why.
  if (error instanceof ConflictError) emit('stale')
  toast.error(error, message)
}

async function comment(text: string) {
  try {
    emit('changed', await addRetroComment(props.slug, props.retroId, props.target, text))
    composing.value = false
  } catch (error) {
    failed(error, 'The comment could not be added.')
    throw error
  }
}

async function remove(entry: RetroComment) {
  if (busy.value) return
  busy.value = true
  try {
    emit('changed', await deleteRetroComment(props.slug, props.retroId, entry.id))
  } catch (error) {
    failed(error, 'The comment could not be deleted.')
  } finally {
    busy.value = false
  }
}

async function toggle(emoji: string) {
  if (busy.value) return
  busy.value = true
  try {
    const reacted = reactions.value.some((x) => x.emoji === emoji && x.reactedByMe)
    emit(
      'changed',
      await setRetroReaction(props.slug, props.retroId, props.target, emoji, !reacted),
    )
  } catch (error) {
    failed(error, 'Your reaction could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div class="mt-2" data-testid="retro-thread">
    <ul
      v-if="comments.length"
      class="space-y-1.5 border-l-2 pl-3"
      :aria-label="`Comments on ${subject}`"
    >
      <li
        v-for="entry in comments"
        :key="entry.id"
        class="group/comment flex items-start gap-2"
        data-testid="retro-comment"
      >
        <div class="min-w-0 flex-1">
          <p class="break-words whitespace-pre-wrap">{{ entry.text }}</p>
          <p
            v-if="authorOf(entry) || timeOf(entry)"
            class="text-muted-foreground text-xs"
            data-testid="retro-comment-meta"
          >
            <span v-if="authorOf(entry)">{{ authorOf(entry)!.displayName }}</span>
            <template v-if="authorOf(entry) && timeOf(entry)"> · </template>
            <time
              v-if="timeOf(entry)"
              :datetime="timeOf(entry)!"
              :title="new Date(timeOf(entry)!).toLocaleString()"
              >{{ relativeTime(timeOf(entry)!) }}</time
            >
          </p>
        </div>
        <button
          v-if="entry.canDelete"
          type="button"
          class="text-muted-foreground hover:text-destructive shrink-0 opacity-0 group-hover/comment:opacity-100 focus-visible:opacity-100"
          aria-label="Delete your comment"
          data-testid="retro-comment-delete"
          @click="remove(entry)"
        >
          <Trash2 class="size-3.5" aria-hidden="true" />
        </button>
      </li>
    </ul>
    <ReactionBar
      :reactions="reactions"
      :can-react="canWrite"
      :show-names="!isAnonymous"
      :busy="busy"
      :label="`Reactions to ${subject}`"
      @toggle="toggle"
    >
      <button
        v-if="canWrite"
        type="button"
        class="text-muted-foreground hover:text-foreground inline-flex items-center gap-1 text-xs"
        :aria-expanded="composing"
        :aria-label="`Comment on ${subject}`"
        data-testid="retro-comment-open"
        @click="composing = !composing"
      >
        <MessageSquare class="size-3.5" aria-hidden="true" /> Comment
      </button>
    </ReactionBar>
    <RetroTextComposer
      v-if="canWrite && composing"
      class="mt-2"
      data-testid="retro-comment-composer"
      :label="`Your comment on ${subject}`"
      :placeholder="isAnonymous ? 'Add a comment (shown without your name)' : 'Add a comment'"
      :max-length="RETRO_COMMENT_TEXT_MAX"
      submit-label="Comment"
      busy-label="Sending…"
      :save="comment"
    />
  </div>
</template>
