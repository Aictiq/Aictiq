<script setup lang="ts">
import { computed, ref } from 'vue'
import { Minus, Plus } from '@lucide/vue'

import { setRetroVote, type RetroBoard, type RetroVoteTarget } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { canAddRetroVote } from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * The votes on one ungrouped card or one group. While voting, the viewer's own dots and the
 * buttons to add or take back one; nobody's total shows yet. From Discuss on, the total.
 */
const props = defineProps<{
  slug: string
  retro: RetroBoard
  target: RetroVoteTarget
  /** What the votes are for, for screen readers: "this card", "the group Deploys". */
  label: string
  myVotes: number
  votes: number | null
}>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const busy = ref(false)

const voting = computed(() => props.retro.phase === 'vote' && props.retro.viewer.canParticipate)
const canAdd = computed(() => canAddRetroVote(props.retro, props.myVotes))

async function vote(count: number) {
  busy.value = true
  try {
    emit('changed', await setRetroVote(props.slug, props.retro.id, props.target, count))
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'The vote could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <div
    v-if="voting"
    class="inline-flex items-center gap-1"
    role="group"
    :aria-label="`Your votes on ${label}`"
    data-testid="retro-vote-controls"
  >
    <button
      type="button"
      class="hover:text-foreground rounded p-0.5 disabled:opacity-40"
      :aria-label="`Take a vote back from ${label}`"
      :disabled="busy || myVotes === 0"
      @click="vote(myVotes - 1)"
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
      :disabled="busy || !canAdd"
      @click="vote(myVotes + 1)"
    >
      <Plus class="size-3.5" />
    </button>
  </div>
  <span
    v-else-if="votes !== null"
    class="bg-muted text-foreground inline-flex items-center rounded px-1.5 py-0.5 text-xs font-medium"
    data-testid="retro-vote-total"
    >{{ votes === 1 ? '1 vote' : `${votes} votes` }}</span
  >
</template>
