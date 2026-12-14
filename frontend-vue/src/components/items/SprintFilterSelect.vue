<script setup lang="ts">
import { computed } from 'vue'

import {
  sprintFilterChoice,
  sprintFilterOptions,
  withSprintFilter,
  type SprintFilterOption,
} from '@/lib/item-filters'

/**
 * The `sprint:` term of an item filter as a dropdown. It holds no state of its own: the
 * selection is read from the filter and a choice is written back into it, so the filter bar,
 * the URL and this control cannot disagree. A sprint named by id in the bar has no option
 * here; it shows as "Custom sprint" and stays untouched until another option is chosen.
 */
const props = defineProps<{ filter: string }>()
const emit = defineEmits<{ 'update:filter': [value: string] }>()

const choice = computed(() => sprintFilterChoice(props.filter))

function choose(event: Event) {
  const value = (event.target as HTMLSelectElement).value as SprintFilterOption
  const next = withSprintFilter(props.filter, value)
  if (next !== props.filter) emit('update:filter', next)
}
</script>

<template>
  <select
    :value="choice"
    aria-label="Filter by sprint"
    data-testid="board-sprint-filter"
    class="border-input bg-background h-8 rounded-lg border px-2 text-sm"
    @change="choose"
  >
    <option v-for="option in sprintFilterOptions" :key="option.value" :value="option.value">
      {{ option.label }}
    </option>
    <option v-if="choice === 'custom'" value="custom" disabled>Custom sprint</option>
  </select>
</template>
