<script setup lang="ts">
import { ref } from 'vue'
import { onClickOutside } from '@vueuse/core'
import { SmilePlus } from '@lucide/vue'

import { commentReactionOptions } from '@/api/comments'

/** A reaction as the server counts it; `users` may be absent or null where names are not shown. */
export interface ReactionBarReaction {
  emoji: string
  count: number
  reactedByMe: boolean
  users?: { displayName: string }[] | null
}

/**
 * The reaction picker and the chips under a comment, without saving anything: a click asks
 * for a toggle and the owner saves it. The default slot sits in the row beside "React", for
 * the owner's own controls. `showNames` puts who reacted in each chip's tooltip; without it
 * a chip shows only its count and whether the viewer is among them.
 */
const props = withDefaults(
  defineProps<{
    reactions: ReactionBarReaction[]
    canReact: boolean
    showNames?: boolean
    /** A toggle is being saved: every control waits for it. */
    busy?: boolean
    /** What the chips are, for screen readers. */
    label?: string
  }>(),
  { showNames: true, busy: false, label: 'Comment reactions' },
)
const emit = defineEmits<{ toggle: [emoji: string] }>()
const picker = ref<HTMLElement | null>(null)
const open = ref(false)
onClickOutside(picker, () => {
  open.value = false
})

function optionLabel(emoji: string) {
  return commentReactionOptions.find((option) => option.emoji === emoji)?.label ?? emoji
}

const reactedByMe = (emoji: string) =>
  props.reactions.some((reaction) => reaction.emoji === emoji && reaction.reactedByMe)

const names = (reaction: ReactionBarReaction) =>
  props.showNames ? (reaction.users ?? []).map((user) => user.displayName).join(', ') : undefined

function toggle(emoji: string) {
  if (!props.canReact || props.busy) return
  open.value = false
  emit('toggle', emoji)
}
</script>

<template>
  <div class="mt-1 flex items-center gap-3">
    <slot />
    <div
      v-if="canReact"
      ref="picker"
      class="relative flex items-center"
      @keydown.esc="open = false"
    >
      <button
        type="button"
        class="text-muted-foreground hover:text-foreground inline-flex items-center gap-1 text-xs disabled:opacity-50"
        aria-label="Add reaction"
        :aria-expanded="open"
        :disabled="busy"
        @click="open = !open"
      >
        <SmilePlus class="size-3.5" aria-hidden="true" /> React
      </button>
      <div
        v-if="open"
        class="bg-popover text-popover-foreground absolute left-0 z-10 mt-1 flex gap-1 rounded-md border p-1 shadow-md"
        role="group"
        aria-label="Choose a reaction"
      >
        <button
          v-for="option in commentReactionOptions"
          :key="option.emoji"
          type="button"
          class="hover:bg-accent rounded px-2 py-1 text-lg focus-visible:outline-2 focus-visible:outline-offset-2"
          :aria-label="option.label"
          :aria-pressed="reactedByMe(option.emoji)"
          @click="toggle(option.emoji)"
        >
          {{ option.emoji }}
        </button>
      </div>
    </div>
  </div>
  <div v-if="reactions.length" class="mt-2 flex flex-wrap gap-1" :aria-label="label">
    <button
      v-for="reaction in reactions"
      :key="reaction.emoji"
      type="button"
      class="inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs"
      :class="
        reaction.reactedByMe
          ? 'border-primary/40 bg-primary/10 text-primary'
          : 'border-border text-muted-foreground'
      "
      :title="names(reaction)"
      :aria-label="`${optionLabel(reaction.emoji)}: ${reaction.count}${reaction.reactedByMe ? ', you reacted' : ''}`"
      :aria-pressed="reaction.reactedByMe"
      :disabled="!canReact || busy"
      @click="toggle(reaction.emoji)"
    >
      <span aria-hidden="true">{{ reaction.emoji }}</span> {{ reaction.count }}
    </button>
  </div>
</template>
