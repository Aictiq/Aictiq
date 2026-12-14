<script setup lang="ts">
import { ChevronDown, ChevronRight } from '@lucide/vue'
import { computed } from 'vue'

import type { WikiTreePage } from '@/api/wiki'
import { wikiOutline } from '@/lib/wiki'

const props = withDefaults(
  defineProps<{
    pages: WikiTreePage[]
    selectedId?: string | null
    disabled?: boolean
    /**
     * Ids of the pages whose subpages are hidden. Passing a set makes the tree collapsible;
     * without it (a page picker) there are no toggles and every page is listed.
     */
    collapsedIds?: ReadonlySet<string> | null
  }>(),
  { selectedId: null, disabled: false, collapsedIds: null },
)

const emit = defineEmits<{ select: [page: WikiTreePage]; toggle: [page: WikiTreePage] }>()

/** One shared tree ordering for the wiki sidebar and every page picker. */
const outline = computed(() => {
  return wikiOutline(props.pages, props.collapsedIds)
})
</script>

<template>
  <div
    v-for="{ page, depth, hasChildren } in outline"
    :key="page.id"
    class="group flex items-center rounded hover:bg-muted"
    :class="{ 'bg-muted': selectedId === page.id }"
    :style="{ paddingLeft: `${(collapsedIds ? 0.125 : 0.5) + depth * 0.875}rem` }"
    :data-wiki-page="page.id"
  >
    <template v-if="collapsedIds">
      <button
        v-if="hasChildren"
        type="button"
        class="text-muted-foreground hover:text-foreground focus-visible:ring-ring flex size-5 flex-none items-center justify-center rounded outline-none focus-visible:ring-2"
        :aria-expanded="!collapsedIds.has(page.id)"
        :aria-label="`${collapsedIds.has(page.id) ? 'Expand' : 'Collapse'} ${page.title}`"
        @click="emit('toggle', page)"
      >
        <ChevronRight v-if="collapsedIds.has(page.id)" class="size-3.5" aria-hidden="true" />
        <ChevronDown v-else class="size-3.5" aria-hidden="true" />
      </button>
      <!-- Keeps a page without subpages aligned with its siblings that have a toggle. -->
      <span v-else class="size-5 flex-none" aria-hidden="true" />
    </template>
    <button
      type="button"
      class="min-w-0 flex-1 truncate py-1 pr-1 text-left text-sm disabled:cursor-not-allowed disabled:opacity-50"
      :class="[{ 'text-muted-foreground': depth > 1 }, collapsedIds ? 'pl-0.5' : '']"
      :title="page.title"
      :disabled="disabled"
      @click="emit('select', page)"
    >
      {{ page.title }}
    </button>
    <slot name="actions" :page="page" :depth="depth" />
  </div>
</template>
