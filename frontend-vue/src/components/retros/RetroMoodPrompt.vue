<script setup lang="ts">
import { computed, ref } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'

import {
  getRetroMood,
  retroMoodKey,
  retroMoodLabels,
  retroMoodVotersText,
  setRetroMood,
} from '@/api/retroMood'
import { retroKey, type RetroBoard } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'

/**
 * The mood check while it is open (Prepare and Write): anyone taking part scores the sprint
 * 1 to 5, or skips it. The server never says what someone scored, not even to them, so after
 * scoring this shows only that they did, and changing means picking again.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const client = useQueryClient()
const toast = useToast()

const query = useQuery({
  queryKey: computed(() => retroMoodKey(props.slug, props.retro.id)),
  queryFn: () => getRetroMood(props.slug, props.retro.id),
})
const mood = computed(() => query.data.value ?? null)
const changing = ref(false)
const skipped = ref(false)
const busy = ref(false)
const canScore = computed(() => props.retro.viewer.canParticipate)
const asking = computed(
  () => canScore.value && !skipped.value && (!mood.value?.myVoteCast || changing.value),
)

async function score(value: number) {
  if (busy.value) return
  busy.value = true
  try {
    client.setQueryData(
      retroMoodKey(props.slug, props.retro.id),
      await setRetroMood(props.slug, props.retro.id, value),
    )
    changing.value = false
  } catch (error) {
    // Closed meanwhile (the phase moved on, or the check was turned off): show what is.
    if (error instanceof ConflictError)
      void client.invalidateQueries({ queryKey: retroKey(props.slug, props.retro.id) })
    toast.error(error, 'Your score could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section
    v-if="mood?.open"
    class="border-border mt-5 rounded-lg border px-4 py-3 text-sm"
    aria-label="Mood check"
    data-testid="retro-mood-prompt"
  >
    <template v-if="asking">
      <p class="font-medium">How did this sprint feel?</p>
      <p class="text-muted-foreground">
        Your score is anonymous: nobody sees it, you included. Once grouping starts and at least
        {{ mood.minVoters }} people have scored, everyone sees the team’s average and how many gave
        each score; never who gave which.
      </p>
      <div class="mt-2 flex flex-wrap items-center gap-2" role="group" aria-label="Your score">
        <button
          v-for="(label, index) in retroMoodLabels"
          :key="label"
          type="button"
          class="border-input hover:bg-muted inline-flex items-center gap-1.5 rounded border px-2.5 py-1.5 disabled:opacity-50"
          :aria-label="`${index + 1} of 5: ${label}`"
          :disabled="busy"
          @click="score(index + 1)"
        >
          <span class="font-semibold tabular-nums">{{ index + 1 }}</span>
          <span class="text-muted-foreground">{{ label }}</span>
        </button>
        <button
          v-if="changing"
          type="button"
          class="text-muted-foreground px-2 py-1.5 hover:underline"
          @click="changing = false"
        >
          Keep my score
        </button>
        <button
          v-else
          type="button"
          class="text-muted-foreground px-2 py-1.5 hover:underline"
          @click="skipped = true"
        >
          Skip
        </button>
      </div>
      <p class="text-muted-foreground mt-2" data-testid="retro-mood-voters">
        {{ retroMoodVotersText(mood.voters) }} scored so far.
      </p>
    </template>
    <p v-else class="flex flex-wrap items-baseline gap-x-2 gap-y-1" role="status">
      <span v-if="canScore && mood.myVoteCast">Your mood score is in, anonymously.</span>
      <span class="text-muted-foreground" data-testid="retro-mood-voters"
        >Mood check: {{ retroMoodVotersText(mood.voters) }} scored so far.</span
      >
      <button
        v-if="canScore && mood.myVoteCast"
        type="button"
        class="text-primary hover:underline"
        @click="changing = true"
      >
        Change
      </button>
      <button
        v-else-if="canScore"
        type="button"
        class="text-primary hover:underline"
        @click="skipped = false"
      >
        Score the sprint
      </button>
    </p>
  </section>
</template>
