<script setup lang="ts">
import { computed, ref } from 'vue'

import { addRetroCard, type RetroBoard } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { RETRO_CARD_TEXT_MAX } from '@/lib/retro'

/** Writes a new card into one column. Enter adds it; Shift+Enter starts a new line. */
const props = defineProps<{ slug: string; retroId: string; columnId: string; columnName: string }>()
const emit = defineEmits<{ changed: [retro: RetroBoard] }>()
const toast = useToast()
const text = ref('')
const busy = ref(false)
const ready = computed(() => text.value.trim().length > 0 && !busy.value)

async function add() {
  if (!ready.value) return
  busy.value = true
  try {
    emit(
      'changed',
      await addRetroCard(props.slug, props.retroId, props.columnId, text.value.trim()),
    )
    text.value = ''
  } catch (error) {
    toast.error(error, 'The card could not be added.')
  } finally {
    busy.value = false
  }
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
    event.preventDefault()
    void add()
  }
}
</script>

<template>
  <form class="mt-3" data-testid="retro-card-composer" @submit.prevent="add">
    <textarea
      v-model="text"
      rows="2"
      class="border-input bg-background w-full resize-y rounded border px-2.5 py-1.5 text-sm"
      :aria-label="`New card in ${columnName}`"
      :maxlength="RETRO_CARD_TEXT_MAX"
      placeholder="Add a card"
      @keydown="onKeydown"
    />
    <button
      class="border-input mt-1 rounded border px-2.5 py-1 text-xs disabled:opacity-60"
      :disabled="!ready"
    >
      {{ busy ? 'Adding…' : 'Add card' }}
    </button>
  </form>
</template>
