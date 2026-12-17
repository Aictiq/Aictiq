<script setup lang="ts">
import { ChevronDown, Layers } from '@lucide/vue'
import { computed } from 'vue'

import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { boardGroupings, parseBoardGrouping, type BoardGrouping } from '@/lib/board'

/**
 * What the board groups its cards by, for this viewer only. It shows the grouping in effect,
 * whether the viewer chose it or the team's default applies; every choice is reported, `none`
 * included, because that is how a viewer turns a team default off.
 */
const props = defineProps<{ modelValue: BoardGrouping }>()
const emit = defineEmits<{ 'update:modelValue': [value: BoardGrouping] }>()

const active = computed(() =>
  props.modelValue === 'none'
    ? null
    : boardGroupings.find((option) => option.value === props.modelValue)?.label,
)

function choose(value: unknown) {
  const next = typeof value === 'string' ? parseBoardGrouping(value) : null
  if (next) emit('update:modelValue', next)
}
</script>

<template>
  <DropdownMenu>
    <DropdownMenuTrigger as-child>
      <Button
        variant="outline"
        class="font-normal"
        :class="active && 'border-primary bg-primary/10 hover:bg-primary/15'"
        data-testid="board-group"
      >
        <Layers class="size-4" aria-hidden="true" />
        {{ active ? `Group: ${active}` : 'Group' }}
        <ChevronDown class="size-3.5 opacity-60" aria-hidden="true" />
      </Button>
    </DropdownMenuTrigger>
    <DropdownMenuContent align="start" class="w-44" aria-label="Group cards by">
      <DropdownMenuRadioGroup :model-value="modelValue" @update:model-value="choose">
        <DropdownMenuRadioItem
          v-for="option in boardGroupings"
          :key="option.value"
          :value="option.value"
        >
          {{ option.label }}
        </DropdownMenuRadioItem>
      </DropdownMenuRadioGroup>
    </DropdownMenuContent>
  </DropdownMenu>
</template>
