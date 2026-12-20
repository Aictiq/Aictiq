<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { listRetroTemplates, retroTemplatesKey } from '@/api/retros'

/**
 * Starts a sprint's retro from a built-in template. The retro copies the template's columns,
 * and the facilitator can still rename, add or remove them before writing starts.
 */
const props = defineProps<{ slug: string; sprintName: string; starting: boolean }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ start: [template: string] }>()
const chosen = ref<string | null>(null)

const templates = useQuery({
  queryKey: computed(() => retroTemplatesKey(props.slug)),
  enabled: open,
  staleTime: Infinity,
  queryFn: () => listRetroTemplates(props.slug),
})
const list = computed(() => templates.data.value ?? [])

// The first template is the default; a fresh opening starts from it again.
watch(
  [open, list],
  ([isOpen, available]) => {
    if (isOpen && (!chosen.value || !available.some((t) => t.key === chosen.value)))
      chosen.value = available[0]?.key ?? null
  },
  { immediate: true },
)
watch(open, (isOpen) => {
  if (!isOpen) chosen.value = null
})

function submit() {
  if (chosen.value && !props.starting) emit('start', chosen.value)
}
</script>

<template>
  <div
    v-if="open"
    class="bg-background/80 fixed inset-0 z-50 grid place-items-center p-4"
    @keydown.esc="open = false"
  >
    <form
      class="bg-background border-border w-full max-w-md rounded-lg border p-5 shadow-xl"
      aria-labelledby="retro-start-title"
      data-testid="retro-start-dialog"
      @submit.prevent="submit"
    >
      <h2 id="retro-start-title" class="font-semibold">Start retro: {{ sprintName }}</h2>
      <p class="text-muted-foreground mt-1 text-sm">
        Choose the columns to start with. You can rename, add or remove them before writing starts.
      </p>
      <p v-if="templates.isPending.value" class="text-muted-foreground mt-4 text-sm">
        Loading templates…
      </p>
      <p v-else-if="templates.isError.value" class="text-destructive mt-4 text-sm">
        The templates could not be loaded.
      </p>
      <fieldset v-else class="mt-4 space-y-2">
        <legend class="sr-only">Template</legend>
        <label
          v-for="template in list"
          :key="template.key"
          class="border-input has-[:checked]:border-primary flex cursor-pointer items-start gap-3 rounded-md border px-3 py-2"
        >
          <input
            v-model="chosen"
            type="radio"
            name="retro-template"
            class="mt-1"
            :value="template.key"
          />
          <span>
            <span class="block text-sm font-medium">{{ template.name }}</span>
            <span class="text-muted-foreground block text-xs">{{
              template.columns.join(' · ')
            }}</span>
          </span>
        </label>
      </fieldset>
      <div class="mt-5 flex justify-end gap-2">
        <button
          type="button"
          class="border-input rounded border px-3 py-2 text-sm"
          @click="open = false"
        >
          Cancel</button
        ><button
          class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm disabled:opacity-60"
          :disabled="starting || !chosen"
        >
          {{ starting ? 'Starting…' : 'Start retro' }}
        </button>
      </div>
    </form>
  </div>
</template>
