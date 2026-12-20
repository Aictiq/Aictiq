<script setup lang="ts">
import { computed, ref, watch } from 'vue'

import { updateRetroSettings, type RetroBoard } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { RETRO_MAX_VOTES_PER_PERSON, retroVoteLimitsProblem } from '@/lib/retro'
import { ConflictError } from '@/utils/api'

/**
 * The facilitator's vote limits, set while preparing: how many votes each person has, and how
 * many of them can go on one card or group. Every vote is cast under the same limits.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const busy = ref(false)
const perPerson = ref(props.retro.voting.votesPerPerson)
const perTarget = ref(props.retro.voting.maxPerTarget)

const dirty = computed(
  () =>
    perPerson.value !== props.retro.voting.votesPerPerson ||
    perTarget.value !== props.retro.voting.maxPerTarget,
)
const problem = computed(() => retroVoteLimitsProblem(perPerson.value, perTarget.value))
// A newer board (another setting saved) shows its limits, unless there are unsaved edits here.
watch(
  () => props.retro.voting,
  (voting) => {
    if (dirty.value) return
    perPerson.value = voting.votesPerPerson
    perTarget.value = voting.maxPerTarget
  },
)

async function save() {
  if (!dirty.value || problem.value || busy.value) return
  busy.value = true
  try {
    emit(
      'changed',
      await updateRetroSettings(
        props.slug,
        props.retro.id,
        { votesPerPerson: perPerson.value, maxVotesPerTarget: perTarget.value },
        props.retro.version,
      ),
    )
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'The vote limits could not be saved.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section class="px-4 pt-4" aria-label="Voting" data-testid="retro-vote-limits">
    <form class="max-w-xl text-sm" @submit.prevent="save">
      <p class="font-medium">Voting</p>
      <p class="text-muted-foreground">
        Everyone gets the same votes to spend on the cards and groups they most want to discuss.
      </p>
      <div class="mt-2 flex flex-wrap items-end gap-4">
        <label class="flex flex-col gap-1">
          <span class="text-muted-foreground text-xs">Votes per person</span>
          <input
            v-model.number="perPerson"
            type="number"
            min="1"
            :max="RETRO_MAX_VOTES_PER_PERSON"
            class="border-input w-24 rounded border px-2 py-1 text-sm"
          />
        </label>
        <label class="flex flex-col gap-1">
          <span class="text-muted-foreground text-xs">Most on one card or group</span>
          <input
            v-model.number="perTarget"
            type="number"
            min="1"
            :max="perPerson"
            class="border-input w-24 rounded border px-2 py-1 text-sm"
          />
        </label>
        <button
          class="border-input rounded border px-3 py-1.5 text-sm disabled:opacity-60"
          :disabled="!dirty || problem !== null || busy"
        >
          {{ busy ? 'Saving…' : 'Save limits' }}
        </button>
      </div>
      <p v-if="dirty && problem" class="text-destructive mt-2" role="alert">{{ problem }}</p>
    </form>
  </section>
</template>
