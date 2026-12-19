<script setup lang="ts">
import { computed, ref, watch } from 'vue'

import { createSprint, updateSprint, type Sprint } from '@/api/sprints'
import { useToast } from '@/composables/useToast'
import { endsOnFromLastDay, lastDayOf, newSprintDefaults } from '@/lib/sprints'

/**
 * Create or edit a sprint. The form edits the sprint's last day; the API's endsOn is the
 * day after it. A started sprint keeps its start; a completed one keeps both dates.
 */
const props = defineProps<{
  slug: string
  teamId: string
  /** The sprint to edit; null creates one. */
  sprint: Sprint | null
  /** The team's sprints, to place a new one after the latest. */
  sprints: Sprint[]
  sprintLengthDays: number
}>()
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ saved: [sprint: Sprint] }>()
const toast = useToast()
const saving = ref(false)
const form = ref({ name: '', goal: '', startsOn: '', lastDay: '', autoCreateNext: true })
const editing = computed(() => props.sprint)
const startLocked = computed(() => Boolean(editing.value && editing.value.state !== 'planned'))
const endLocked = computed(() => editing.value?.state === 'completed')

watch(
  open,
  (isOpen) => {
    if (!isOpen) return
    const sprint = props.sprint
    form.value = sprint
      ? {
          name: sprint.name,
          goal: sprint.goal,
          startsOn: sprint.startsOn,
          lastDay: lastDayOf(sprint.endsOn),
          autoCreateNext: sprint.autoCreateNext,
        }
      : {
          goal: '',
          autoCreateNext: true,
          ...newSprintDefaults(props.sprints, props.sprintLengthDays),
        }
  },
  { immediate: true },
)

async function save() {
  if (!form.value.name.trim()) return
  saving.value = true
  try {
    const { lastDay, ...rest } = form.value
    const body = { ...rest, endsOn: endsOnFromLastDay(lastDay) }
    const saved = editing.value
      ? await updateSprint(props.slug, editing.value.id, {
          name: body.name,
          goal: body.goal,
          autoCreateNext: body.autoCreateNext,
          ...(startLocked.value ? {} : { startsOn: body.startsOn }),
          ...(endLocked.value ? {} : { endsOn: body.endsOn }),
          version: editing.value.version,
        })
      : await createSprint(props.slug, props.teamId, body)
    toast.success(editing.value ? 'Sprint updated.' : 'Sprint created.')
    open.value = false
    emit('saved', saved)
  } catch (error) {
    toast.error(error, 'The sprint could not be saved.')
  } finally {
    saving.value = false
  }
}
</script>

<template>
  <div
    v-if="open"
    class="bg-background/80 fixed inset-0 z-50 grid place-items-center p-4"
    @keydown.esc="open = false"
  >
    <form
      class="bg-background border-border w-full max-w-lg rounded-lg border p-5 shadow-xl"
      @submit.prevent="save"
    >
      <div class="flex items-start justify-between gap-3">
        <div>
          <h2 class="font-semibold">{{ editing ? 'Edit sprint' : 'New sprint' }}</h2>
          <p class="text-muted-foreground text-sm">
            {{
              startLocked
                ? endLocked
                  ? 'A completed sprint keeps its dates.'
                  : 'A running sprint keeps its start; you can move its last day.'
                : 'Dates follow the previous sprint and the team’s sprint length.'
            }}
          </p>
        </div>
        <button
          type="button"
          class="text-muted-foreground"
          aria-label="Close"
          @click="open = false"
        >
          ×
        </button>
      </div>
      <label class="mt-5 block text-sm font-medium"
        >Name<input
          v-model="form.name"
          required
          maxlength="100"
          class="border-input mt-1 w-full rounded border px-3 py-2 font-normal" /></label
      ><label class="mt-3 block text-sm font-medium"
        >Goal<textarea
          v-model="form.goal"
          class="border-input mt-1 min-h-20 w-full rounded border px-3 py-2 font-normal"
        />
      </label>
      <div class="mt-3 grid grid-cols-2 gap-3">
        <label class="text-sm font-medium"
          >First day<input
            v-model="form.startsOn"
            type="date"
            required
            :disabled="startLocked"
            class="border-input mt-1 w-full rounded border px-3 py-2 font-normal disabled:opacity-60" /></label
        ><label class="text-sm font-medium"
          >Last day<input
            v-model="form.lastDay"
            type="date"
            required
            :min="form.startsOn"
            :disabled="endLocked"
            class="border-input mt-1 w-full rounded border px-3 py-2 font-normal disabled:opacity-60"
        /></label>
      </div>
      <label v-if="!endLocked" class="mt-3 flex items-center gap-2 text-sm"
        ><input v-model="form.autoCreateNext" type="checkbox" /> When completed, carry unfinished
        work to the next sprint (created if needed)</label
      >
      <div class="mt-5 flex justify-end gap-2">
        <button
          type="button"
          class="border-input rounded border px-3 py-2 text-sm"
          @click="open = false"
        >
          Cancel</button
        ><button
          class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm"
          :disabled="saving"
        >
          {{ saving ? 'Saving…' : 'Save sprint' }}
        </button>
      </div>
    </form>
  </div>
</template>
