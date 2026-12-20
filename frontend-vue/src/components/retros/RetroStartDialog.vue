<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import {
  listTeamRetroTemplates,
  retroTemplatesKey,
  type RetroTemplate,
  type RetroTemplateChoice,
  type RetroTemplateScope,
} from '@/api/retroTemplates'

/**
 * Starts a sprint's retro from a template: a built-in one, or one the team or the whole project
 * saved. The retro copies the template's columns (and a saved one's vote limits), and the
 * facilitator can still change them before writing starts.
 */
const props = defineProps<{ slug: string; teamId: string; sprintName: string; starting: boolean }>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ start: [choice: RetroTemplateChoice] }>()
const chosen = ref<string | null>(null)

const templates = useQuery({
  queryKey: computed(() => retroTemplatesKey(props.slug, props.teamId)),
  enabled: open,
  queryFn: () => listTeamRetroTemplates(props.slug, props.teamId),
})
const list = computed(() => templates.data.value?.templates ?? [])

/** One radio value per template: built-in keys and saved ids never collide. */
const valueOf = (template: RetroTemplate) =>
  template.key ? `key:${template.key}` : `id:${template.id}`

const sections: { scope: RetroTemplateScope; title: string }[] = [
  { scope: 'builtIn', title: 'Built-in' },
  { scope: 'team', title: 'This team' },
  { scope: 'project', title: 'This project' },
]
const groups = computed(() =>
  sections
    .map((section) => ({
      ...section,
      templates: list.value.filter((t) => t.scope === section.scope),
    }))
    .filter((section) => section.templates.length > 0),
)

// The first template is the default; a fresh opening starts from it again.
watch(
  [open, list],
  ([isOpen, available]) => {
    if (isOpen && (!chosen.value || !available.some((t) => valueOf(t) === chosen.value)))
      chosen.value = available[0] ? valueOf(available[0]) : null
  },
  { immediate: true },
)
watch(open, (isOpen) => {
  if (!isOpen) chosen.value = null
})

function submit() {
  const template = list.value.find((t) => valueOf(t) === chosen.value)
  if (!template || props.starting) return
  emit('start', template.key ? { template: template.key } : { templateId: template.id! })
}

/** A saved template's own vote limits; a built-in one starts with the defaults. */
const limits = (template: RetroTemplate) =>
  template.scope === 'builtIn'
    ? ''
    : ` · ${template.votesPerPerson} votes, at most ${template.maxVotesPerTarget} on one card`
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
      <div v-else class="mt-4 max-h-[60vh] space-y-4 overflow-y-auto">
        <fieldset v-for="group in groups" :key="group.scope" class="space-y-2">
          <legend class="text-muted-foreground mb-1 text-xs font-medium">{{ group.title }}</legend>
          <label
            v-for="template in group.templates"
            :key="valueOf(template)"
            class="border-input has-[:checked]:border-primary flex cursor-pointer items-start gap-3 rounded-md border px-3 py-2"
          >
            <input
              v-model="chosen"
              type="radio"
              name="retro-template"
              class="mt-1"
              :value="valueOf(template)"
            />
            <span>
              <span class="block text-sm font-medium">{{ template.name }}</span>
              <span class="text-muted-foreground block text-xs"
                >{{ template.columns.join(' · ') }}{{ limits(template) }}</span
              >
            </span>
          </label>
        </fieldset>
      </div>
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
