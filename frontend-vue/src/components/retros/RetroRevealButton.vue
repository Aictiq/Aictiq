<script setup lang="ts">
import { ref } from 'vue'

import { moveRetroPhase, type RetroBoard } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'

/**
 * The facilitator ends writing: the retro moves on to Group, where every card shows and
 * cards can no longer be edited. Shown only to the facilitator while writing.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const busy = ref(false)

async function reveal() {
  busy.value = true
  try {
    emit('changed', await moveRetroPhase(props.slug, props.retro.id, 'group', props.retro.version))
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'Writing could not be ended.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <button
    type="button"
    class="bg-primary text-primary-foreground rounded px-3 py-1.5 text-sm disabled:opacity-60"
    :disabled="busy"
    data-testid="retro-reveal"
    @click="reveal"
  >
    {{ busy ? 'Moving on…' : retro.hideCardsWhileWriting ? 'Reveal cards' : 'Finish writing' }}
  </button>
</template>
