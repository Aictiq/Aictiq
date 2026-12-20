<script setup lang="ts">
import { computed, ref } from 'vue'

/**
 * A short plain-text box with its button: Enter sends, Shift+Enter starts a new line. It
 * saves nothing itself: `save` is the owner's call, and the box empties once it succeeds.
 * A card and a discussion comment are written with it.
 */
const props = withDefaults(
  defineProps<{
    /** What the box is, for screen readers. */
    label: string
    placeholder: string
    maxLength: number
    submitLabel: string
    busyLabel: string
    /** Saves the trimmed text; a rejection keeps it in the box. */
    save: (text: string) => Promise<unknown>
    rows?: number
  }>(),
  { rows: 2 },
)
const text = ref('')
const busy = ref(false)
const ready = computed(() => text.value.trim().length > 0 && !busy.value)

async function send() {
  if (!ready.value) return
  busy.value = true
  try {
    await props.save(text.value.trim())
    text.value = ''
  } catch {
    // The owner reported it; the text stays to try again.
  } finally {
    busy.value = false
  }
}

function onKeydown(event: KeyboardEvent) {
  if (event.key === 'Enter' && !event.shiftKey && !event.isComposing) {
    event.preventDefault()
    void send()
  }
}
</script>

<template>
  <form @submit.prevent="send">
    <textarea
      v-model="text"
      :rows="rows"
      class="border-input bg-background w-full resize-y rounded border px-2.5 py-1.5 text-sm"
      :aria-label="label"
      :maxlength="maxLength"
      :placeholder="placeholder"
      @keydown="onKeydown"
    />
    <button
      class="border-input mt-1 rounded border px-2.5 py-1 text-xs disabled:opacity-60"
      :disabled="!ready"
    >
      {{ busy ? busyLabel : submitLabel }}
    </button>
  </form>
</template>
