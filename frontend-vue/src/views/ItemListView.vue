<script setup lang="ts">
import { computed, h, onBeforeUnmount, ref } from 'vue'
import { useQuery, useQueryClient } from '@tanstack/vue-query'
import { useRoute, useRouter } from 'vue-router'
import { CircleAlert, Plus } from '@lucide/vue'
import type { SortingState } from '@tanstack/vue-table'
import { listProjectItems, type WorkItem } from '@/api/items'
import { createSavedView, listSavedViews } from '@/api/views'
import BulkActionBar from '@/components/common/BulkActionBar.vue'
import DataTable from '@/components/common/DataTable.vue'
import ClaimGlyph from '@/components/common/ClaimGlyph.vue'
import KeyChip from '@/components/common/KeyChip.vue'
import AssigneeSelect from '@/components/items/AssigneeSelect.vue'
import ItemFilterBar from '@/components/items/ItemFilterBar.vue'
import ItemRowActions from '@/components/items/ItemRowActions.vue'
import PrioritySelect from '@/components/items/PrioritySelect.vue'
import StateSelect from '@/components/items/StateSelect.vue'
import AppShell from '@/components/shell/AppShell.vue'
import { useBulkEdit } from '@/composables/useBulkEdit'
import { useCommands } from '@/composables/useCommands'
import { useCreateTicket } from '@/composables/useCreateTicket'
import { useInlineItemEdits } from '@/composables/useInlineItemEdits'
import { useItemModal } from '@/composables/useItemModal'
import { itemQueryError, useItemQueryParams } from '@/composables/useItemQueryParams'
import { reduceListKeyboard } from '@/lib/item-list-keyboard'
import { useProjectRealtime } from '@/composables/useProjectRealtime'

const props = defineProps<{ slug: string; projectKey: string }>()
const route = useRoute()
const router = useRouter()
const client = useQueryClient()
const { filter, search, sort, update } = useItemQueryParams()
const page = computed(() => Math.max(1, Number(route.query.page ?? 1) || 1))
const queryKey = computed(() => [
  props.slug,
  props.projectKey,
  'items',
  filter.value,
  search.value,
  sort.value,
  page.value,
])
const items = useQuery({
  queryKey,
  queryFn: () =>
    listProjectItems(props.slug, props.projectKey, {
      filter: filter.value,
      q: search.value,
      sort: sort.value,
      page: page.value,
    }),
})
const queryError = computed(() => itemQueryError(items.error.value))

// Header clicks become the server's `sort`, so the order spans every page rather than
// the 50 rows on screen. Column ids are the accessor keys below.
const sortFields: Record<string, string> = {
  key: 'number',
  title: 'title',
  stateCategory: 'state',
  priority: 'priority',
  remainingHours: 'remaining',
}
const sorting = computed<SortingState>(() => {
  const [field, direction] = sort.value.split(':')
  const id = Object.keys(sortFields).find((column) => sortFields[column] === field)
  return id ? [{ id, desc: direction === 'desc' }] : []
})
function setSorting(next: SortingState) {
  const first = next[0]
  const field = first && sortFields[first.id]
  update({ s: field ? `${field}:${first.desc ? 'desc' : 'asc'}` : '' })
}
const views = useQuery({
  queryKey: computed(() => [props.slug, props.projectKey, 'views']),
  queryFn: () => listSavedViews(props.slug, props.projectKey),
})
const itemPage = computed(() => items.data.value ?? null)
const savedViews = computed(() => views.data.value ?? [])
const createTicket = useCreateTicket()
const create = () => createTicket.open(props.projectKey)
const current = ref(0)
useProjectRealtime(() => props.slug, () => props.projectKey)
const edits = useInlineItemEdits({
  slug: () => props.slug,
  projectKey: () => props.projectKey,
  listKey: () => [props.slug, props.projectKey, 'items'],
})
const itemModal = useItemModal()
const bulk = useBulkEdit({
  slug: () => props.slug,
  projectKey: () => props.projectKey,
  items: () => items.data.value?.items ?? [],
  blocked: () => Boolean(itemModal.openKey.value) || createTicket.state.open,
})
// The checkbox swallows its own click: the row underneath opens the item on click.
function selectBox(item: WorkItem) {
  return h('span', { class: 'inline-flex', onClick: (event: Event) => event.stopPropagation() }, [
    h('input', {
      type: 'checkbox',
      class: 'accent-primary size-4 cursor-pointer',
      checked: bulk.selected.value.has(item.key),
      'aria-label': `Select ${item.key}`,
      'aria-describedby': bulk.failures.value.has(item.key) ? `bulk-failure-${item.key}` : undefined,
      'data-testid': `select-${item.key}`,
      // Shift held while clicking would otherwise also select the page's text.
      onMousedown: (event: MouseEvent) => event.shiftKey && event.preventDefault(),
      onClick: (event: MouseEvent) => bulk.toggle(item.key, event.shiftKey),
    }),
  ])
}
const columns = [
  {
    id: 'select',
    enableSorting: false,
    header: () =>
      h('input', {
        type: 'checkbox',
        class: 'accent-primary size-4 cursor-pointer align-middle',
        checked: bulk.allSelected.value,
        indeterminate: bulk.selected.value.size > 0 && !bulk.allSelected.value,
        disabled: !itemPage.value?.items.length,
        'aria-label': 'Select every item on this page',
        onClick: () => bulk.toggleAll(),
      }),
    cell: ({ row }: { row: { original: WorkItem } }) => selectBox(row.original),
  },
  // The claim glyph rides with the key rather than taking a column of its own: most items
  // are not claimed, and an almost-always-empty column costs every row its width.
  {
    accessorKey: 'key',
    header: 'Key',
    cell: ({ row }: { row: { original: WorkItem } }) =>
      h('span', { class: 'inline-flex items-center gap-1.5' }, [
        h(KeyChip, { label: row.original.key }),
        h(ClaimGlyph, {
          claimedBy: row.original.claimedBy,
          claimHeartbeatAt: row.original.claimHeartbeatAt,
        }),
      ]),
  },
  {
    accessorKey: 'title',
    header: 'Title',
    // A row the last bulk edit could not change says why, right under its title.
    cell: ({ row }: { row: { original: WorkItem } }) => {
      const failure = bulk.failures.value.get(row.original.key)
      if (!failure) return row.original.title
      return h('span', { class: 'flex flex-col' }, [
        h('span', row.original.title),
        h(
          'span',
          {
            id: `bulk-failure-${row.original.key}`,
            class: 'text-destructive inline-flex items-center gap-1 text-xs',
            'data-testid': `bulk-failure-${row.original.key}`,
          },
          [h(CircleAlert, { class: 'size-3.5 flex-none', 'aria-hidden': 'true' }), failure],
        ),
      ])
    },
  },
  {
    accessorKey: 'stateCategory',
    header: 'State',
    cell: ({ row }: { row: { original: WorkItem } }) =>
      h(StateSelect, {
        modelValue: row.original.stateId,
        states: edits.statesFor(row.original),
        fallbackName: row.original.stateCategory,
        label: `State of ${row.original.key}`,
        disabled: !edits.canEdit.value || edits.isBusy(row.original),
        collapse: true,
        onChange: (stateId: string) => edits.changeState(row.original, stateId),
      }),
  },
  {
    accessorKey: 'priority',
    header: 'Priority',
    // Most urgent first on the first click, like every tracker people already know.
    sortDescFirst: true,
    cell: ({ row }: { row: { original: WorkItem } }) =>
      h(PrioritySelect, {
        modelValue: row.original.priority,
        label: `Priority of ${row.original.key}`,
        disabled: !edits.canEdit.value || edits.isBusy(row.original),
        collapse: true,
        onChange: (priority: WorkItem['priority']) =>
          edits.changePriority(row.original, priority),
      }),
  },
  {
    id: 'assignee',
    header: 'Assignee',
    enableSorting: false,
    cell: ({ row }: { row: { original: WorkItem } }) =>
      h(AssigneeSelect, {
        modelValue: row.original.assigneeId,
        members: edits.members.value,
        label: `Assignee for ${row.original.key}`,
        disabled:
          !edits.canEdit.value || edits.isBusy(row.original) || edits.membersLoading.value,
        collapse: true,
        onChange: (assigneeId: string | null) => edits.changeAssignee(row.original, assigneeId),
      }),
  },
  {
    accessorKey: 'remainingHours',
    header: 'Remaining',
    cell: ({ row }: { row: { original: WorkItem } }) =>
      row.original.remainingHours == null ? '-' : `${row.original.remainingHours}h`,
  },
  {
    id: 'actions',
    header: () => h('span', { class: 'sr-only' }, 'Actions'),
    enableSorting: false,
    cell: ({ row }: { row: { original: WorkItem } }) =>
      h(ItemRowActions, {
        itemKey: row.original.key,
        busy: edits.isBusy(row.original),
        canDuplicate: edits.canEdit.value,
        onCopyLink: () => edits.copyLink(row.original),
        onDuplicate: () => edits.duplicate(row.original),
      }),
  },
]
function replaceQuery(next: Record<string, string | number | undefined>) {
  void router.replace({
    query: Object.fromEntries(
      Object.entries(next).filter(([, value]) => value !== undefined && value !== ''),
    ),
  })
}
function open(item: WorkItem) {
  itemModal.open(item.key)
}
async function saveView() {
  const name = window.prompt('Name this view')
  if (!name?.trim()) return
  await createSavedView(props.slug, props.projectKey, {
    name: name.trim(),
    filter: filter.value,
    sort: sort.value,
    columns: ['key', 'title', 'state', 'priority', 'remaining'],
    isShared: false,
  })
  await client.invalidateQueries({ queryKey: [props.slug, props.projectKey, 'views'] })
}
function applyView(id: string) {
  const view = views.data.value?.find((entry) => entry.id === id)
  if (view) update({ f: view.filter, s: view.sort, q: '' })
}
function onKeydown(event: KeyboardEvent) {
  if (
    event.target instanceof HTMLInputElement ||
    event.target instanceof HTMLTextAreaElement ||
    (event.target instanceof HTMLElement && event.target.isContentEditable) ||
    itemModal.openKey.value ||
    createTicket.state.open
  )
    return
  const listed = items.data.value?.items ?? []
  const keys = listed.map((item) => item.key)
  if (event.key === 'j' || event.key === 'k' || event.key === 'x') {
    event.preventDefault()
    const action = event.key === 'j' ? 'down' : event.key === 'k' ? 'up' : 'toggle'
    const next = reduceListKeyboard(
      { index: current.value, selected: bulk.selected.value },
      action,
      keys,
    )
    current.value = next.index
    if (action === 'toggle') bulk.select(next.selected, keys[next.index] ?? null)
  } else if (event.key === 'Enter' && listed[current.value]) open(listed[current.value]!)
  else if (event.key === ' ') {
    event.preventDefault()
    const focused = listed[current.value]
    if (focused) open(focused)
  } else if (event.key === 'c') {
    event.preventDefault()
    create()
  }
}
window.addEventListener('keydown', onKeydown)
onBeforeUnmount(() => window.removeEventListener('keydown', onKeydown))
useCommands(() => [
  {
    id: 'items.quick-create',
    label: 'Create item',
    group: 'Items',
    shortcut: 'c',
    run: create,
  },
])
</script>

<template>
  <AppShell>
    <section class="w-full px-4 py-6 sm:px-5 sm:py-8">
      <div class="flex items-center justify-between gap-3">
        <div>
          <h1 class="text-xl font-semibold">Items</h1>
          <p class="text-muted-foreground text-sm">{{ itemPage?.totalCount ?? 0 }} work items</p>
        </div>
        <button
          class="bg-primary text-primary-foreground inline-flex items-center gap-2 rounded-md px-3 py-2 text-sm"
          data-testid="items-create-ticket"
          @click="create"
        >
          <Plus class="size-4" /> Create ticket
        </button>
      </div>

      <ItemFilterBar
        class="mt-5"
        :filter="filter"
        :search="search"
        :error="queryError"
        @update:filter="update({ f: $event })"
        @update:search="update({ q: $event })"
      >
        <select
          aria-label="Saved views"
          class="border-input bg-background h-9 min-w-0 rounded-md border px-2 text-sm"
          @change="applyView(($event.target as HTMLSelectElement).value)"
        >
          <option value="">Saved views</option>
          <option v-for="view in savedViews" :key="view.id" :value="view.id">
            {{ view.name }}
          </option>
        </select>
        <button
          type="button"
          class="border-input h-9 rounded-md border px-3 text-sm whitespace-nowrap"
          @click="saveView"
        >
          Save view
        </button>
      </ItemFilterBar>

      <p class="text-muted-foreground mt-2 hidden text-xs sm:block">
        j/k move · x or shift-click select · Esc clear selection · Enter or Space open · c create
      </p>
      <BulkActionBar
        v-if="bulk.selectedItems.value.length"
        class="mt-3"
        :slug="slug"
        :project-key="projectKey"
        :items="bulk.selectedItems.value"
        :apply="bulk.apply"
        :disabled="!edits.canEdit.value"
        @clear="bulk.clear"
      />
      <p v-if="items.isError.value && !queryError" class="text-destructive py-10">
        Items could not be loaded.
      </p>
      <DataTable
        v-else
        :data="itemPage?.items ?? []"
        :columns="columns"
        :sorting="sorting"
        :row-class="(item: WorkItem) => (bulk.selected.value.has(item.key) ? 'bg-accent/70' : undefined)"
        class="mt-4 [&_tbody_tr]:cursor-pointer"
        empty-title="No items match this view"
        @update:sorting="setSorting"
        @row-activate="open"
      />
      <div class="mt-4 flex justify-end gap-2">
        <button
          class="border-input rounded border px-3 py-1 text-sm disabled:opacity-50"
          :disabled="page <= 1"
          @click="replaceQuery({ ...route.query, page: page - 1 })"
        >
          Previous</button
        ><button
          class="border-input rounded border px-3 py-1 text-sm disabled:opacity-50"
          :disabled="!itemPage || page * 50 >= itemPage.totalCount"
          @click="replaceQuery({ ...route.query, page: page + 1 })"
        >
          Next
        </button>
      </div>
    </section>
  </AppShell>
</template>
