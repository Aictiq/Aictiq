<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { useQuery } from '@tanstack/vue-query'

import { getSprintCapacity, startSprint, type Sprint } from '@/api/sprints'
import type { EstimationUnit } from '@/api/teams'
import { useToast } from '@/composables/useToast'
import {
  alignedToToday,
  daysBetween,
  lastDayOf,
  localToday,
  overlappingSprint,
} from '@/lib/sprints'

/**
 * Confirms a sprint start: what it commits to, what the team can do, and when it runs.
 * Started before or after its first day, it can move to start today with the same length,
 * unless that would run into another of the team's sprints.
 */
const props = withDefaults(
  defineProps<{
    slug: string
    sprint: Sprint
    /** The team's sprints, to spot an overlap before the API refuses it. */
    sprints: Sprint[]
    estimationUnit: EstimationUnit
    /** Today in the browser; the server checks the dates it is sent, not this. */
    today?: string
  }>(),
  { today: () => localToday() },
)
const open = defineModel<boolean>('open', { required: true })
const emit = defineEmits<{ started: [sprint: Sprint] }>()
const toast = useToast()
const starting = ref(false)
const choice = ref<'planned' | 'today'>('planned')

// The same key the sprint page uses, so an open taskboard shares the answer.
const capacity = useQuery({
  queryKey: computed(() => ['capacity', props.slug, props.sprint.id, 'sprint']),
  enabled: open,
  queryFn: () => getSprintCapacity(props.slug, props.sprint.id),
})
const length = computed(() => daysBetween(props.sprint.startsOn, props.sprint.endsOn))
const offset = computed(() => daysBetween(props.sprint.startsOn, props.today))
const aligned = computed(() => alignedToToday(props.sprint, props.today))
const blocker = computed(() =>
  offset.value ? overlappingSprint(props.sprints, props.sprint.id, aligned.value) : undefined,
)
const scope = computed(() => {
  const progress = props.sprint.progress
  const items = `${progress.totalItems} item${progress.totalItems === 1 ? '' : 's'}`
  return props.estimationUnit === 'hours'
    ? `${items} · ${progress.remainingHours}h remaining`
    : `${items} · ${progress.pointsTotal} points`
})
const offsetText = computed(() => {
  const days = Math.abs(offset.value)
  const unit = days === 1 ? 'day' : 'days'
  return offset.value < 0
    ? `Its first day is ${days} ${unit} away.`
    : `Its first day was ${days} ${unit} ago.`
})

watch(open, (isOpen) => {
  if (isOpen) choice.value = 'planned'
})

async function start() {
  starting.value = true
  try {
    const started = await startSprint(
      props.slug,
      props.sprint.id,
      choice.value === 'today' && !blocker.value ? aligned.value : undefined,
    )
    toast.success(`${started.name} started.`)
    open.value = false
    emit('started', started)
  } catch (error) {
    toast.error(error, 'The sprint could not be started.')
  } finally {
    starting.value = false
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
      aria-labelledby="sprint-start-title"
      @submit.prevent="start"
    >
      <h2 id="sprint-start-title" class="font-semibold">Start {{ sprint.name }}</h2>
      <p class="text-muted-foreground mt-1 text-sm">
        The sprint commits to the work planned in it now; anything added later shows as added after
        the start.
      </p>
      <dl class="mt-4 grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
        <dt class="text-muted-foreground">Scope</dt>
        <dd data-testid="start-scope">{{ scope }}</dd>
        <dt class="text-muted-foreground">Capacity</dt>
        <dd data-testid="start-capacity">
          <template v-if="capacity.data.value"
            >{{ capacity.data.value.capacityHours }}h over
            {{ capacity.data.value.workingDays }} working days ·
            {{ capacity.data.value.assignedRemainingHours }}h assigned ({{
              capacity.data.value.utilizationPercent
            }}%)</template
          ><template v-else-if="capacity.isError.value">Not available</template
          ><template v-else>Loading…</template>
        </dd>
        <dt class="text-muted-foreground">Dates</dt>
        <dd data-testid="start-dates">
          {{ sprint.startsOn }} – {{ lastDayOf(sprint.endsOn) }} ({{ length }} days)
        </dd>
      </dl>
      <fieldset v-if="offset" class="mt-4 space-y-2 text-sm">
        <legend class="font-medium">{{ offsetText }}</legend>
        <label class="flex items-start gap-2"
          ><input v-model="choice" type="radio" value="planned" class="mt-1" />
          <span
            >Keep the planned dates
            <span class="text-muted-foreground block"
              >{{ sprint.startsOn }} – {{ lastDayOf(sprint.endsOn) }}</span
            ></span
          ></label
        >
        <label class="flex items-start gap-2" :class="{ 'opacity-60': blocker }"
          ><input
            v-model="choice"
            type="radio"
            value="today"
            class="mt-1"
            :disabled="Boolean(blocker)"
          />
          <span
            >Start today and keep the length
            <span class="text-muted-foreground block"
              >{{ aligned.startsOn }} – {{ lastDayOf(aligned.endsOn) }}</span
            ></span
          ></label
        >
        <p v-if="blocker" role="alert" class="text-destructive" data-testid="start-overlap">
          Starting today would overlap {{ blocker.name }} ({{ blocker.startsOn }} –
          {{ lastDayOf(blocker.endsOn) }}). Move that sprint first, or keep the planned dates.
        </p>
      </fieldset>
      <div class="mt-5 flex justify-end gap-2">
        <button
          type="button"
          class="border-input rounded border px-3 py-2 text-sm"
          @click="open = false"
        >
          Cancel</button
        ><button
          class="bg-primary text-primary-foreground rounded px-3 py-2 text-sm"
          :disabled="starting"
        >
          {{ starting ? 'Starting…' : 'Start sprint' }}
        </button>
      </div>
    </form>
  </div>
</template>
