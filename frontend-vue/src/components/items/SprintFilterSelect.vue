<script setup lang="ts">
import { computed } from 'vue'

import {
  sprintFilterChoice,
  sprintFilterGroups,
  sprintFilterOptions,
  sprintFilterValue,
  withSprintFilter,
  type NamedSprint,
} from '@/lib/item-filters'

/**
 * The `sprint:` term of an item filter as a dropdown. It holds no state of its own: the
 * selection is read from the filter and a choice is written back into it, so the filter bar,
 * the URL and this control cannot disagree. After the fixed options it lists the team's
 * planned and completed sprints by name, newest first, as `sprint:<id>`. A sprint id it does
 * not list (the active sprint, or one of another team) shows by name when known, otherwise as
 * "Custom sprint", and stays untouched until another option is chosen.
 */
const props = defineProps<{ filter: string; sprints?: readonly NamedSprint[] }>()
const emit = defineEmits<{ 'update:filter': [value: string] }>()

const groups = computed(() => sprintFilterGroups(props.sprints ?? []))
const listed = computed(
  () => new Set(groups.value.flatMap((group) => group.sprints.map((s) => s.id))),
)
const named = computed(() => {
  const value = sprintFilterValue(props.filter)
  return value === null ? undefined : props.sprints?.find((s) => s.id.toLowerCase() === value)
})
const choice = computed(() => named.value?.id ?? sprintFilterChoice(props.filter))
/** The disabled option that shows a term no listed option matches. */
const unlisted = computed(() =>
  choice.value === 'custom'
    ? 'Custom sprint'
    : named.value && !listed.value.has(named.value.id)
      ? named.value.name
      : null,
)

function choose(event: Event) {
  const next = withSprintFilter(props.filter, (event.target as HTMLSelectElement).value)
  if (next !== props.filter) emit('update:filter', next)
}
</script>

<template>
  <select
    :value="choice"
    aria-label="Filter by sprint"
    data-testid="board-sprint-filter"
    class="border-input bg-background h-8 max-w-56 rounded-lg border px-2 text-sm"
    @change="choose"
  >
    <option v-for="option in sprintFilterOptions" :key="option.value" :value="option.value">
      {{ option.label }}
    </option>
    <optgroup v-for="group in groups" :key="group.label" :label="group.label">
      <option v-for="sprint in group.sprints" :key="sprint.id" :value="sprint.id">
        {{ sprint.name }}
      </option>
    </optgroup>
    <option v-if="unlisted" :value="choice" disabled>{{ unlisted }}</option>
  </select>
</template>
