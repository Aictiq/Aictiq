<script setup lang="ts">
import { addRetroCard, type RetroBoard } from '@/api/retros'
import RetroTextComposer from '@/components/retros/RetroTextComposer.vue'
import { useToast } from '@/composables/useToast'
import { RETRO_CARD_TEXT_MAX } from '@/lib/retro'

/** Writes a new card into one column. Enter adds it; Shift+Enter starts a new line. */
const props = defineProps<{ slug: string; retroId: string; columnId: string; columnName: string }>()
const emit = defineEmits<{ changed: [retro: RetroBoard] }>()
const toast = useToast()

async function add(text: string) {
  try {
    emit('changed', await addRetroCard(props.slug, props.retroId, props.columnId, text))
  } catch (error) {
    toast.error(error, 'The card could not be added.')
    throw error
  }
}
</script>

<template>
  <RetroTextComposer
    class="mt-3"
    data-testid="retro-card-composer"
    :label="`New card in ${columnName}`"
    placeholder="Add a card"
    :max-length="RETRO_CARD_TEXT_MAX"
    submit-label="Add card"
    busy-label="Adding…"
    :save="add"
  />
</template>
