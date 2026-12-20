<script setup lang="ts">
import { ref } from 'vue'

import { updateRetroSettings, type RetroBoard, type RetroSettings } from '@/api/retros'
import { useToast } from '@/composables/useToast'
import { ConflictError } from '@/utils/api'

/**
 * The facilitator's two privacy choices, made in Prepare and fixed once writing starts, so
 * nobody writes a card under one rule and has it shown under another.
 */
const props = defineProps<{ slug: string; retro: RetroBoard }>()
const emit = defineEmits<{ changed: [retro: RetroBoard]; stale: [] }>()
const toast = useToast()
const busy = ref(false)
type PrivacySetting = keyof Pick<RetroSettings, 'isAnonymous' | 'hideCardsWhileWriting'>

const options: { key: PrivacySetting; label: string; description: string }[] = [
  {
    key: 'hideCardsWhileWriting',
    label: 'Hide cards while writing',
    description:
      'Each person sees only their own cards until you reveal them; everyone else sees how many there are.',
  },
  {
    key: 'isAnonymous',
    label: 'Anonymous cards',
    description: 'Cards never show who wrote them, to anyone, their authors included.',
  },
]

async function toggle(key: PrivacySetting) {
  busy.value = true
  try {
    emit(
      'changed',
      await updateRetroSettings(
        props.slug,
        props.retro.id,
        { [key]: !props.retro[key] },
        props.retro.version,
      ),
    )
  } catch (error) {
    if (error instanceof ConflictError) emit('stale')
    toast.error(error, 'The setting could not be changed.')
  } finally {
    busy.value = false
  }
}
</script>

<template>
  <section class="px-4 pt-4" aria-label="Card privacy" data-testid="retro-privacy-settings">
    <ul class="max-w-xl space-y-3">
      <li v-for="option in options" :key="option.key" class="flex items-start gap-3">
        <button
          type="button"
          role="switch"
          :aria-checked="retro[option.key]"
          :aria-label="option.label"
          :disabled="busy"
          class="mt-0.5 inline-flex h-5 w-9 shrink-0 items-center rounded-full border px-0.5 transition-colors disabled:opacity-50"
          :class="retro[option.key] ? 'bg-primary border-primary' : 'bg-muted border-border'"
          @click="toggle(option.key)"
        >
          <span
            class="bg-background inline-block size-4 rounded-full shadow transition-transform"
            :class="retro[option.key] ? 'translate-x-4' : 'translate-x-0'"
          />
        </button>
        <div class="text-sm">
          <p class="font-medium">{{ option.label }}</p>
          <p class="text-muted-foreground">{{ option.description }}</p>
        </div>
      </li>
    </ul>
  </section>
</template>
