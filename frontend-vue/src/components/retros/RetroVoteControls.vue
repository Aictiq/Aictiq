<script setup lang="ts">
import { computed } from 'vue'
import { Minus, Plus } from '@lucide/vue'

import type { RetroBoard } from '@/api/retros'
import { canAddRetroVote } from '@/lib/retro'

/**
 * The viewer's own votes on one ungrouped card or one group, while voting: a dot per vote the
 * target can take, and buttons to add or take back one. It asks for the new count; the board
 * sends it, one request at a time. Nobody's total shows here.
 */
const props = defineProps<{
  retro: RetroBoard
  /** What the votes are for, for screen readers: "the card “…”", "the group Deploys". */
  label: string
  myVotes: number
  /** While any vote is saving. */
  disabled: boolean
}>()
const emit = defineEmits<{ vote: [count: number] }>()
const canAdd = computed(() => canAddRetroVote(props.retro, props.myVotes))
</script>

<template>
  <div
    class="inline-flex items-center gap-1"
    role="group"
    :aria-label="`Your votes on ${label}`"
    data-testid="retro-vote-controls"
  >
    <button
      type="button"
      class="hover:text-foreground rounded p-0.5 disabled:opacity-40"
      :aria-label="`Take a vote back from ${label}`"
      :disabled="disabled || myVotes === 0"
      @click="emit('vote', myVotes - 1)"
    >
      <Minus class="size-3.5" />
    </button>
    <span class="inline-flex gap-0.5" :title="`${myVotes} of ${retro.voting.maxPerTarget}`">
      <span
        v-for="dot in retro.voting.maxPerTarget"
        :key="dot"
        class="inline-block size-2 rounded-full border"
        :class="dot <= myVotes ? 'bg-primary border-primary' : 'border-muted-foreground/50'"
        data-testid="retro-vote-dot"
        :data-filled="dot <= myVotes"
      />
    </span>
    <span class="sr-only">{{ myVotes }} of your votes</span>
    <button
      type="button"
      class="hover:text-foreground rounded p-0.5 disabled:opacity-40"
      :aria-label="`Vote for ${label}`"
      :disabled="disabled || !canAdd"
      @click="emit('vote', myVotes + 1)"
    >
      <Plus class="size-3.5" />
    </button>
  </div>
</template>
